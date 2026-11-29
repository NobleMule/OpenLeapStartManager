using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Usb.Scsi;

/// <summary>
/// Windows fallback SCSI transport using IOCTL_SCSI_PASS_THROUGH_DIRECT over the standard
/// Windows USB Mass Storage driver (USBSTOR), so LeapStart devices work without Zadig/WinUSB.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsScsiPassThroughTransport : IScsiTransport
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;

    private const uint IoctlScsiPassThroughDirect = 0x0004D014;
    private const uint IoctlStorageQueryProperty = 0x002D1400;

    private readonly SafeFileHandle _handle;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private bool _disposed;

    public bool IsOpen => !_disposed && !_handle.IsInvalid && !_handle.IsClosed;
    public ushort VendorId { get; }
    public ushort ProductId { get; }
    public string DevicePath { get; }

    private WindowsScsiPassThroughTransport(
        SafeFileHandle handle,
        string devicePath,
        ushort vendorId,
        ushort productId)
    {
        _handle = handle;
        DevicePath = devicePath;
        VendorId = vendorId;
        ProductId = productId;
    }

    /// <summary>
    /// Scans Windows physical drives and removable drive letters for LeapFrog / LeapStart USB Mass Storage devices.
    /// </summary>
    public static IReadOnlyList<UsbDeviceDescriptorInfo> DiscoverLeapStartDrives()
    {
        var found = new List<UsbDeviceDescriptorInfo>();
        var candidatePaths = new List<string>();

        for (var i = 0; i < 16; i++)
            candidatePaths.Add($@"\\.\PhysicalDrive{i}");

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType == DriveType.Removable)
            {
                var letter = drive.Name.TrimEnd('\\');
                candidatePaths.Add($@"\\.\{letter}");
            }
        }

        var seenSerials = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in candidatePaths)
        {
            using var handle = OpenHandle(path, GenericRead | GenericWrite);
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
                : DeviceFamilyExtensions.LeapStart2020ProductId;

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

    public static WindowsScsiPassThroughTransport Open(string? deviceIdOrPath = null)
    {
        var drives = DiscoverLeapStartDrives();
        var match = string.IsNullOrWhiteSpace(deviceIdOrPath)
            ? drives.FirstOrDefault()
            : drives.FirstOrDefault(d =>
                string.Equals(d.DevicePath, deviceIdOrPath, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(d.SerialNumber, deviceIdOrPath, StringComparison.OrdinalIgnoreCase));

        if (match is null)
            throw new IOException("No LeapStart Mass Storage drive found via Windows SCSI Pass-Through.");

        var handle = OpenHandle(match.DevicePath, GenericRead | GenericWrite);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new IOException($"Failed to open '{match.DevicePath}' (Win32 error {err}). Try running as Administrator if access is denied.");
        }

        return new WindowsScsiPassThroughTransport(handle, match.DevicePath, match.VendorId, match.ProductId);
    }

    public async Task<int> ExecuteCdbAsync(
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

    private int ExecuteCdbCore(
        ReadOnlySpan<byte> cdb,
        Span<byte> dataBuffer,
        ScsiDataDirection direction,
        uint timeoutSeconds)
    {
        if (cdb.Length is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(cdb), "CDB length must be 1..16 bytes.");

        var transferArray = direction == ScsiDataDirection.None || dataBuffer.Length == 0
            ? []
            : new byte[dataBuffer.Length];

        if (direction == ScsiDataDirection.Out && transferArray.Length > 0)
            dataBuffer.CopyTo(transferArray);

        var pin = transferArray.Length > 0 ? GCHandle.Alloc(transferArray, GCHandleType.Pinned) : default;
        try
        {
            var sptd = new ScsiPassThroughDirectWithBuffer
            {
                Sptd = new ScsiPassThroughDirect
                {
                    Length = (ushort)Marshal.SizeOf<ScsiPassThroughDirect>(),
                    CdbLength = (byte)cdb.Length,
                    SenseInfoLength = 32,
                    DataIn = (byte)direction,
                    DataTransferLength = (uint)transferArray.Length,
                    TimeOutValue = timeoutSeconds,
                    DataBuffer = pin.IsAllocated ? pin.AddrOfPinnedObject() : nint.Zero,
                    SenseInfoOffset = (uint)Marshal.OffsetOf<ScsiPassThroughDirectWithBuffer>(nameof(ScsiPassThroughDirectWithBuffer.SenseBuffer)),
                    Cdb = new byte[16]
                },
                SenseBuffer = new byte[32]
            };

            cdb.CopyTo(sptd.Sptd.Cdb);

            var structSize = Marshal.SizeOf<ScsiPassThroughDirectWithBuffer>();
            var nativeBuf = Marshal.AllocHGlobal(structSize);
            try
            {
                Marshal.StructureToPtr(sptd, nativeBuf, fDeleteOld: false);

                var ok = DeviceIoControl(
                    _handle,
                    IoctlScsiPassThroughDirect,
                    nativeBuf,
                    (uint)structSize,
                    nativeBuf,
                    (uint)structSize,
                    out _,
                    nint.Zero);

                if (!ok)
                {
                    var err = Marshal.GetLastWin32Error();
                    throw new IOException($"IOCTL_SCSI_PASS_THROUGH_DIRECT failed for CDB 0x{cdb[0]:X2} (Win32 error {err}).");
                }

                var result = Marshal.PtrToStructure<ScsiPassThroughDirectWithBuffer>(nativeBuf);
                if (result.Sptd.ScsiStatus != 0)
                {
                    throw new IOException(
                        $"SCSI command 0x{cdb[0]:X2} returned non-zero status 0x{result.Sptd.ScsiStatus:X2}.");
                }

                var transferred = (int)Math.Min(result.Sptd.DataTransferLength, (uint)transferArray.Length);
                if (direction == ScsiDataDirection.In && transferred > 0)
                    transferArray.AsSpan(0, transferred).CopyTo(dataBuffer);

                return transferred;
            }
            finally
            {
                Marshal.FreeHGlobal(nativeBuf);
            }
        }
        finally
        {
            if (pin.IsAllocated)
                pin.Free();
        }
    }

    private static bool IsLeapStartDevice(string vendor, string product)
    {
        return vendor.Contains("LeapFrog", StringComparison.OrdinalIgnoreCase) ||
               product.Contains("LeapStart", StringComparison.OrdinalIgnoreCase) ||
               product.Contains("LeapFrog", StringComparison.OrdinalIgnoreCase);
    }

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

    private static SafeFileHandle OpenHandle(string path, uint desiredAccess) =>
        CreateFileW(path, desiredAccess, FileShareRead | FileShareWrite, nint.Zero, OpenExisting, 0, nint.Zero);

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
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

    [StructLayout(LayoutKind.Sequential)]
    private struct ScsiPassThroughDirect
    {
        public ushort Length;
        public byte ScsiStatus;
        public byte PathId;
        public byte TargetId;
        public byte Lun;
        public byte CdbLength;
        public byte SenseInfoLength;
        public byte DataIn;
        public uint DataTransferLength;
        public uint TimeOutValue;
        public nint DataBuffer;
        public uint SenseInfoOffset;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        public byte[] Cdb;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScsiPassThroughDirectWithBuffer
    {
        public ScsiPassThroughDirect Sptd;
        public uint Filler;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] SenseBuffer;
    }
}
