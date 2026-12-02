using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Usb.Scsi;

/// <summary>
/// Windows fallback SCSI transport using FSCTL_LOCK_VOLUME and buffered IOCTL_SCSI_PASS_THROUGH
/// over the standard Windows USB Mass Storage driver (USBSTOR), matching LeapStart_Plugin.exe.
/// </summary>
public sealed class WindowsScsiPassThroughTransport : IScsiTransport
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    private const uint IoctlScsiPassThrough = 0x0004D004;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const uint FsctlLockVolume = 0x00090018;
    private const uint FsctlUnlockVolume = 0x0009001C;
    private const byte SenseBufferLength = 32;

    private readonly SafeFileHandle _handle;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private bool _volumeLocked;
    private bool _disposed;

    public bool IsOpen => !_disposed && !_handle.IsInvalid && !_handle.IsClosed;
    public ushort VendorId { get; }
    public ushort ProductId { get; }
    public string DevicePath { get; }

    private WindowsScsiPassThroughTransport(
        SafeFileHandle handle,
        string devicePath,
        ushort vendorId,
        ushort productId,
        bool volumeLocked)
    {
        _handle = handle;
        DevicePath = devicePath;
        VendorId = vendorId;
        ProductId = productId;
        _volumeLocked = volumeLocked;
    }

    /// <summary>
    /// Scans Windows physical drives and removable drive letters for LeapFrog / LeapStart USB Mass Storage devices.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<UsbDeviceDescriptorInfo> DiscoverLeapStartDrives()
    {
        var seenSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var physicalPaths = Enumerable.Range(0, 16).Select(i => $@"\\.\PhysicalDrive{i}");
        var found = ScanPaths(physicalPaths, seenSerials);
        if (found.Count > 0)
            return found;

        var driveLetterPaths = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Removable)
            .Select(d => $@"\\.\{d.Name.TrimEnd('\\')}");

        return ScanPaths(driveLetterPaths, seenSerials);
    }

    [SupportedOSPlatform("windows")]
    private static List<UsbDeviceDescriptorInfo> ScanPaths(
        IEnumerable<string> candidatePaths,
        HashSet<string> seenSerials)
    {
        var found = new List<UsbDeviceDescriptorInfo>();

        foreach (var path in candidatePaths)
        {
            // Open with desiredAccess=0 so IOCTL_STORAGE_QUERY_PROPERTY succeeds without elevation.
            using var handle = OpenHandle(path, 0);
            if (handle.IsInvalid)
                continue;

            if (!TryQueryStorageDeviceDescriptor(handle, out var vendor, out var product, out var serial))
                continue;

            if (!IsLeapStartDevice(vendor, product))
                continue;

            var key = string.IsNullOrWhiteSpace(serial) ? path : serial;
            if (!seenSerials.Add(key))
                continue;

            var isHolo = product.Contains("Holo", StringComparison.OrdinalIgnoreCase) ||
                         product.Contains("3D", StringComparison.OrdinalIgnoreCase);

            var family = isHolo ? DeviceFamily.Holo : DeviceFamily.Delo;
            var pid = isHolo
                ? DeviceFamilyExtensions.LeapStartHoloProductId
                : product.Contains("2020", StringComparison.OrdinalIgnoreCase)
                    ? DeviceFamilyExtensions.LeapStart2020ProductId
                    : DeviceFamilyExtensions.LeapStartOriginalProductId;

            found.Add(new UsbDeviceDescriptorInfo(
                VendorId: DeviceFamilyExtensions.LeapFrogVendorId,
                ProductId: pid,
                SerialNumber: serial,
                ProductName: string.IsNullOrWhiteSpace(product) ? family.ToDisplayName() : product,
                DevicePath: path,
                Family: family));
        }

        return found;
    }

    [SupportedOSPlatform("windows")]
    public static WindowsScsiPassThroughTransport Open(string? deviceIdOrPath = null, Action<string>? log = null)
    {
        var drives = DiscoverLeapStartDrives();
        var match = string.IsNullOrWhiteSpace(deviceIdOrPath)
            ? drives.FirstOrDefault()
            : drives.FirstOrDefault(d =>
                string.Equals(d.DevicePath, deviceIdOrPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.SerialNumber, deviceIdOrPath, StringComparison.OrdinalIgnoreCase));

        if (match is null)
            throw new IOException("No LeapStart Mass Storage drive found via Windows SCSI Pass-Through.");

        log?.Invoke($"USB: WinSCSI opening '{match.ProductName}' at {match.DevicePath}...");
        var handle = OpenHandle(match.DevicePath, GenericRead | GenericWrite);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            if (err == 5)
            {
                throw new IOException(
                    $"Found '{match.ProductName}' on {match.DevicePath}, but Windows denied raw SCSI pass-through access (Win32 error 5: Access Denied). " +
                    "Either run Open LeapStart Manager as Administrator (and close LeapFrog Connect), or bind the device (VID_0F63) to WinUSB with Zadig for non-admin direct USB access.");
            }

            throw new IOException($"Failed to open '{match.DevicePath}' (Win32 error {err}).");
        }

        var locked = TryLockVolume(handle, log);
        return new WindowsScsiPassThroughTransport(handle, match.DevicePath, match.VendorId, match.ProductId, locked);
    }

    [SupportedOSPlatform("windows")]
    public async Task<int> ExecuteCdbAsync(
        ReadOnlyMemory<byte> cdb,
        Memory<byte> dataBuffer,
        ScsiDataDirection direction,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var result = await ExecuteCdbWithStatusAsync(cdb, dataBuffer, direction, timeout, cancellationToken)
            .ConfigureAwait(false);
        if (!result.IsSuccess)
        {
            var opcode = cdb.Length > 0 ? cdb.Span[0] : (byte)0;
            throw new ScsiCommandFailedException(
                opcode,
                result.ScsiStatus,
                result.FailureDetail ?? $"SCSI command 0x{opcode:X2} returned non-zero status 0x{result.ScsiStatus:X2}.");
        }

        return result.BytesTransferred;
    }

    [SupportedOSPlatform("windows")]
    public async Task<ScsiCommandResult> ExecuteCdbWithStatusAsync(
        ReadOnlyMemory<byte> cdb,
        Memory<byte> dataBuffer,
        ScsiDataDirection direction,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var timeoutSec = (uint)Math.Max(1, (int)(timeout ?? TimeSpan.FromSeconds(15)).TotalSeconds);
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ExecuteCdbCore(cdb.Span, dataBuffer.Span, direction, timeoutSec), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    [SupportedOSPlatform("windows")]
    private ScsiCommandResult ExecuteCdbCore(
        ReadOnlySpan<byte> cdb,
        Span<byte> dataBuffer,
        ScsiDataDirection direction,
        uint timeoutSeconds)
    {
        var transferLength = direction == ScsiDataDirection.None ? 0 : dataBuffer.Length;
        var dataOut = direction == ScsiDataDirection.Out ? (ReadOnlySpan<byte>)dataBuffer : ReadOnlySpan<byte>.Empty;

        var ioBuffer = BuildScsiPassThroughBuffer(
            cdb,
            dataOut,
            transferLength,
            direction,
            timeoutSeconds,
            is64Bit: nint.Size == 8,
            out var senseOffset,
            out var dataOffset);

        var pin = GCHandle.Alloc(ioBuffer, GCHandleType.Pinned);
        try
        {
            var ptr = pin.AddrOfPinnedObject();
            var ok = DeviceIoControl(
                _handle,
                IoctlScsiPassThrough,
                ptr,
                (uint)ioBuffer.Length,
                ptr,
                (uint)ioBuffer.Length,
                out _,
                nint.Zero);

            if (!ok)
            {
                var err = Marshal.GetLastWin32Error();
                if (err == 5)
                {
                    throw new IOException(
                        $"IOCTL_SCSI_PASS_THROUGH failed for CDB 0x{cdb[0]:X2} (Win32 error 5: Access Denied). " +
                        "Windows Defender Controlled Folder Access (Event ID 1127) blocks unsigned apps from raw disk access — " +
                        "allow OpenLeapStartManager.App.exe in Windows Security > Ransomware protection > Controlled folder access, " +
                        "or bind VID_0F63 to WinUSB via Zadig.");
                }

                throw new IOException($"IOCTL_SCSI_PASS_THROUGH failed for CDB 0x{cdb[0]:X2} (Win32 error {err}).");
            }

            var scsiStatus = ioBuffer[2];
            if (scsiStatus != 0)
            {
                var senseKey = (byte)(ioBuffer[senseOffset + 2] & 0x0F);
                var asc = ioBuffer[senseOffset + 12];
                var ascq = ioBuffer[senseOffset + 13];
                var detail = $"SCSI command 0x{cdb[0]:X2} returned non-zero status 0x{scsiStatus:X2} (SenseKey=0x{senseKey:X2}, ASC=0x{asc:X2}, ASCQ=0x{ascq:X2}).";
                return new ScsiCommandResult(0, scsiStatus, senseKey, asc, ascq, detail);
            }

            var returnedLength = BinaryPrimitives.ReadUInt32LittleEndian(ioBuffer.AsSpan(12, 4));
            var transferred = (int)Math.Min(returnedLength, (uint)transferLength);
            if (direction == ScsiDataDirection.In && transferred > 0)
                ioBuffer.AsSpan(dataOffset, transferred).CopyTo(dataBuffer);

            return new ScsiCommandResult(transferred, 0);
        }
        finally
        {
            pin.Free();
        }
    }

    /// <summary>
    /// Builds a buffered Windows SCSI_PASS_THROUGH + sense + data buffer matching &lt;ntddscsi.h&gt;
    /// alignment for both 64-bit (Length=56, DataBufferOffset=88) and 32-bit (Length=44, DataBufferOffset=80).
    /// </summary>
    internal static byte[] BuildScsiPassThroughBuffer(
        ReadOnlySpan<byte> cdb,
        ReadOnlySpan<byte> dataOut,
        int dataTransferLength,
        ScsiDataDirection direction,
        uint timeoutSeconds,
        bool is64Bit,
        out int senseOffset,
        out int dataOffset)
    {
        if (cdb.Length is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(cdb), "CDB length must be 1..16 bytes.");
        if (dataTransferLength < 0)
            throw new ArgumentOutOfRangeException(nameof(dataTransferLength), "Transfer length cannot be negative.");
        if (direction == ScsiDataDirection.Out && dataOut.Length < dataTransferLength)
            throw new ArgumentException("Outbound buffer is smaller than the requested transfer length.", nameof(dataOut));

        var sptLength = is64Bit ? 56 : 44;
        senseOffset = sptLength;
        dataOffset = (senseOffset + SenseBufferLength + 7) & ~7;

        var totalLength = Math.Max(dataOffset + dataTransferLength, dataOffset + 16);
        var buffer = new byte[totalLength];

        BinaryPrimitives.WriteUInt16LittleEndian(buffer.AsSpan(0, 2), (ushort)sptLength);
        buffer[6] = (byte)cdb.Length;
        buffer[7] = SenseBufferLength;
        buffer[8] = (byte)direction;
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12, 4), (uint)dataTransferLength);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(16, 4), timeoutSeconds);

        if (is64Bit)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(buffer.AsSpan(24, 8), (ulong)dataOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(32, 4), (uint)senseOffset);
            cdb.CopyTo(buffer.AsSpan(36, cdb.Length));
        }
        else
        {
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(20, 4), (uint)dataOffset);
            BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(24, 4), (uint)senseOffset);
            cdb.CopyTo(buffer.AsSpan(28, cdb.Length));
        }

        if (direction == ScsiDataDirection.Out && dataTransferLength > 0)
            dataOut[..dataTransferLength].CopyTo(buffer.AsSpan(dataOffset, dataTransferLength));

        return buffer;
    }

    [SupportedOSPlatform("windows")]
    private static bool TryLockVolume(SafeFileHandle handle, Action<string>? log)
    {
        var lastError = 0;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (DeviceIoControl(handle, FsctlLockVolume, nint.Zero, 0, nint.Zero, 0, out _, nint.Zero))
            {
                log?.Invoke("USB: WinSCSI volume lock (FSCTL_LOCK_VOLUME) acquired.");
                return true;
            }

            lastError = Marshal.GetLastWin32Error();
            if (lastError is 1 or 5 or 50)
                break;

            Thread.Sleep(100);
        }

        log?.Invoke($"USB: WinSCSI FSCTL_LOCK_VOLUME skipped/failed (Win32 error {lastError}); continuing.");
        return false;
    }

    [SupportedOSPlatform("windows")]
    private static void TryUnlockVolume(SafeFileHandle handle)
    {
        try
        {
            DeviceIoControl(handle, FsctlUnlockVolume, nint.Zero, 0, nint.Zero, 0, out _, nint.Zero);
        }
        catch
        {
            // Best-effort volume unlock.
        }
    }

    private static bool IsLeapStartDevice(string vendor, string product)
    {
        return vendor.Contains("LeapFrog", StringComparison.OrdinalIgnoreCase) ||
               product.Contains("LeapStart", StringComparison.OrdinalIgnoreCase) ||
               product.Contains("LeapFrog", StringComparison.OrdinalIgnoreCase);
    }

    [SupportedOSPlatform("windows")]
    private static bool TryQueryStorageDeviceDescriptor(
        SafeFileHandle handle,
        out string vendor,
        out string product,
        out string serial)
    {
        vendor = string.Empty;
        product = string.Empty;
        serial = string.Empty;

        var query = new StoragePropertyQuery
        {
            PropertyId = 0, // StorageDeviceProperty
            QueryType = 0   // PropertyStandardQuery
        };

        var outBuffer = new byte[1024];
        var querySize = Marshal.SizeOf<StoragePropertyQuery>();
        var queryPtr = Marshal.AllocHGlobal(querySize);
        var outPin = GCHandle.Alloc(outBuffer, GCHandleType.Pinned);
        try
        {
            Marshal.StructureToPtr(query, queryPtr, false);
            var ok = DeviceIoControl(
                handle,
                IoctlStorageQueryProperty,
                queryPtr,
                (uint)querySize,
                outPin.AddrOfPinnedObject(),
                (uint)outBuffer.Length,
                out var returned,
                nint.Zero);

            if (!ok || returned < 32)
                return false;

            var vendorOffset = BitConverter.ToInt32(outBuffer, 12);
            var productOffset = BitConverter.ToInt32(outBuffer, 16);
            var serialOffset = BitConverter.ToInt32(outBuffer, 24);

            vendor = ReadNullTerminatedAscii(outBuffer, vendorOffset, (int)returned);
            product = ReadNullTerminatedAscii(outBuffer, productOffset, (int)returned);
            serial = ReadNullTerminatedAscii(outBuffer, serialOffset, (int)returned);
            return true;
        }
        finally
        {
            outPin.Free();
            Marshal.FreeHGlobal(queryPtr);
        }
    }

    private static string ReadNullTerminatedAscii(byte[] buffer, int offset, int maxLen)
    {
        if (offset <= 0 || offset >= maxLen)
            return string.Empty;

        var end = offset;
        while (end < maxLen && buffer[end] != 0)
            end++;

        return Encoding.ASCII.GetString(buffer, offset, end - offset).Trim();
    }

    [SupportedOSPlatform("windows")]
    private static SafeFileHandle OpenHandle(string path, uint desiredAccess) =>
        CreateFileW(path, desiredAccess, FileShareRead | FileShareWrite, nint.Zero, OpenExisting, 0, nint.Zero);

    [SupportedOSPlatform("windows")]
    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            if (_volumeLocked && !_handle.IsInvalid && !_handle.IsClosed)
            {
                TryUnlockVolume(_handle);
                _volumeLocked = false;
            }
            _handle.Dispose();
            _ioGate.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nint hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        public byte AdditionalParameters;
    }
}
