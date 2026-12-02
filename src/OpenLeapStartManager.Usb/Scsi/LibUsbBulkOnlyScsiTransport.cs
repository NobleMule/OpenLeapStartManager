using LibUsbDotNet;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Usb.Scsi;

/// <summary>
/// Discovered LeapFrog USB Mass Storage device descriptor.
/// </summary>
public sealed record UsbDeviceDescriptorInfo(
    ushort VendorId,
    ushort ProductId,
    string SerialNumber,
    string ProductName,
    string DevicePath,
    DeviceFamily Family);

/// <summary>
/// Cross-platform direct USB Mass Storage Bulk-Only Transport (BOT 1.0) implementation over libusb-1.0
/// via LibUsbDotNet 3.x. Bypasses Windows disk mount/enumeration delays (~110s in LeapStart_Plugin.exe).
/// </summary>
public sealed class LibUsbBulkOnlyScsiTransport : IScsiTransport
{
    private readonly UsbContext _context;
    private readonly IUsbDevice _device;
    private readonly UsbEndpointReader _bulkIn;
    private readonly UsbEndpointWriter _bulkOut;
    private readonly int _interfaceNumber;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private uint _nextTag = 1;
    private bool _disposed;

    public bool IsOpen => !_disposed && _device.IsOpen;
    public ushort VendorId { get; }
    public ushort ProductId { get; }
    public string DevicePath { get; }

    private LibUsbBulkOnlyScsiTransport(
        UsbContext context,
        IUsbDevice device,
        UsbEndpointReader bulkIn,
        UsbEndpointWriter bulkOut,
        int interfaceNumber,
        ushort vendorId,
        ushort productId,
        string devicePath)
    {
        _context = context;
        _device = device;
        _bulkIn = bulkIn;
        _bulkOut = bulkOut;
        _interfaceNumber = interfaceNumber;
        VendorId = vendorId;
        ProductId = productId;
        DevicePath = devicePath;
    }

    /// <summary>
    /// Enumerates all connected LeapFrog LeapStart USB devices (VID 0x0F63).
    /// </summary>
    public static IReadOnlyList<UsbDeviceDescriptorInfo> DiscoverLeapStartDevices()
    {
        var found = new List<UsbDeviceDescriptorInfo>();

        using var context = new UsbContext();
        using var allDevices = context.List();

        foreach (var dev in allDevices)
        {
            if (dev.VendorId != DeviceFamilyExtensions.LeapFrogVendorId)
                continue;

            var pid = (ushort)dev.ProductId;
            if (!DeviceFamilyExtensions.TryFromUsbProductId(pid, out var family))
                family = DeviceFamily.Delo;

            var serial = string.Empty;
            var product = family.ToDisplayName();

            try
            {
                if (dev.TryOpen())
                {
                    try
                    {
                        serial = dev.Info.SerialNumber ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(dev.Info.Product))
                            product = dev.Info.Product;
                    }
                    finally
                    {
                        dev.Close();
                    }
                }
            }
            catch
            {
                // Device descriptor strings may not be readable without privileges; keep fallback info.
            }

            found.Add(new UsbDeviceDescriptorInfo(
                VendorId: (ushort)dev.VendorId,
                ProductId: pid,
                SerialNumber: serial,
                ProductName: product,
                DevicePath: $"usb://{dev.VendorId:X4}:{pid:X4}/{serial}",
                Family: family));
        }

        return found;
    }

    /// <summary>
    /// Opens a direct Bulk-Only Transport connection to a connected LeapStart device.
    /// </summary>
    public static LibUsbBulkOnlyScsiTransport Open(string? serialOrPath = null)
    {
        var context = new UsbContext();
        IUsbDevice? target = null;
        var ifaceNum = 0;
        var claimed = false;

        try
        {
            using (var allDevices = context.List())
            {
                foreach (var dev in allDevices)
                {
                    if (dev.VendorId != DeviceFamilyExtensions.LeapFrogVendorId)
                        continue;

                    if (string.IsNullOrWhiteSpace(serialOrPath))
                    {
                        target = dev.Clone();
                        break;
                    }

                    if (dev.TryOpen())
                    {
                        try
                        {
                            var serial = dev.Info.SerialNumber ?? string.Empty;
                            var path = $"usb://{dev.VendorId:X4}:{dev.ProductId:X4}/{serial}";
                            if (string.Equals(serial, serialOrPath, StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(path, serialOrPath, StringComparison.OrdinalIgnoreCase))
                            {
                                target = dev.Clone();
                                break;
                            }
                        }
                        finally
                        {
                            dev.Close();
                        }
                    }
                }
            }

            if (target is null)
                throw new IOException("No LeapStart USB device (VID 0x0F63) found.");

            target.Open();

            // Locate Mass Storage Bulk-Only interface (class 0x08) and its Bulk IN / Bulk OUT endpoints
            var (foundIface, bulkInId, bulkOutId) = FindMassStorageEndpoints(target);
            ifaceNum = foundIface;

            try
            {
                target.SetConfiguration(1);
            }
            catch
            {
                // Already configured on Windows/macOS.
            }

            target.ClaimInterface(ifaceNum);
            claimed = true;

            var reader = target.OpenEndpointReader(bulkInId);
            var writer = target.OpenEndpointWriter(bulkOutId);

            var serialNum = target.Info.SerialNumber ?? string.Empty;
            var devicePath = $"usb://{target.VendorId:X4}:{target.ProductId:X4}/{serialNum}";

            return new LibUsbBulkOnlyScsiTransport(
                context,
                target,
                reader,
                writer,
                ifaceNum,
                (ushort)target.VendorId,
                (ushort)target.ProductId,
                devicePath);
        }
        catch
        {
            // Release and dispose target BEFORE context.Dispose() so GC finalization
            // never runs libusb_unref_device against an already-freed libusb_context.
            if (target is not null)
            {
                if (claimed)
                {
                    try { target.ReleaseInterface(ifaceNum); } catch { }
                }
                try { target.Close(); } catch { }
                try { target.Dispose(); } catch { }
            }

            context.Dispose();
            throw;
        }
    }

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
                result.FailureDetail ?? $"SCSI command 0x{opcode:X2} failed with CSW status 0x{result.ScsiStatus:X2}.");
        }

        return result.BytesTransferred;
    }

    public async Task<ScsiCommandResult> ExecuteCdbWithStatusAsync(
        ReadOnlyMemory<byte> cdb,
        Memory<byte> dataBuffer,
        ScsiDataDirection direction,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var timeoutMs = (int)(timeout ?? TimeSpan.FromSeconds(10)).TotalMilliseconds;
        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => ExecuteCdbCore(cdb.Span, dataBuffer.Span, direction, timeoutMs), cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    private ScsiCommandResult ExecuteCdbCore(
        ReadOnlySpan<byte> cdb,
        Span<byte> dataBuffer,
        ScsiDataDirection direction,
        int timeoutMs)
    {
        var tag = _nextTag++;
        var transferLength = direction == ScsiDataDirection.None ? 0u : (uint)dataBuffer.Length;
        var cbw = UsbBotProtocol.BuildCbw(tag, transferLength, direction, cdb);

        // 1. Command phase: send 31-byte CBW on Bulk OUT
        var err = _bulkOut.Write(cbw, timeoutMs, out var cbwWritten);
        if (err != Error.Success || cbwWritten != UsbBotProtocol.CbwLength)
            throw new IOException($"USB BOT CBW write failed: {err} (wrote {cbwWritten}/{UsbBotProtocol.CbwLength} bytes).");

        // 2. Data phase (optional)
        var dataTransferred = 0;
        if (direction == ScsiDataDirection.Out && dataBuffer.Length > 0)
        {
            var outArray = dataBuffer.ToArray();
            err = _bulkOut.Write(outArray, timeoutMs, out dataTransferred);
            if (err == Error.Pipe)
            {
                ClearEndpointHalt(_bulkOut.EpNum);
            }
            else if (err != Error.Success)
            {
                throw new IOException($"USB BOT Data-OUT failed: {err} (transferred {dataTransferred}/{dataBuffer.Length}).");
            }
        }
        else if (direction == ScsiDataDirection.In && dataBuffer.Length > 0)
        {
            var inArray = new byte[dataBuffer.Length];
            err = _bulkIn.Read(inArray, timeoutMs, out dataTransferred);
            if (err == Error.Pipe)
            {
                ClearEndpointHalt(_bulkIn.EpNum);
            }
            else if (err != Error.Success)
            {
                throw new IOException($"USB BOT Data-IN failed: {err} (transferred {dataTransferred}/{dataBuffer.Length}).");
            }

            inArray.AsSpan(0, dataTransferred).CopyTo(dataBuffer);
        }

        // 3. Status phase: read 13-byte CSW on Bulk IN
        var csw = new byte[UsbBotProtocol.CswLength];
        err = _bulkIn.Read(csw, timeoutMs, out var cswRead);
        if (err == Error.Pipe)
        {
            ClearEndpointHalt(_bulkIn.EpNum);
            err = _bulkIn.Read(csw, timeoutMs, out cswRead);
        }

        if (err != Error.Success || cswRead != UsbBotProtocol.CswLength)
            throw new IOException($"USB BOT CSW read failed: {err} (read {cswRead}/{UsbBotProtocol.CswLength} bytes).");

        var (_, residue, status) = UsbBotProtocol.ParseCsw(csw, tag);
        if (status == UsbBotProtocol.CswStatusPhaseError)
        {
            ClearEndpointHalt(_bulkIn.EpNum);
            ClearEndpointHalt(_bulkOut.EpNum);
            throw new IOException("USB BOT phase error (CSW status 0x02).");
        }

        if (status != UsbBotProtocol.CswStatusPassed)
        {
            var detail = $"SCSI command 0x{cdb[0]:X2} failed with CSW status 0x{status:X2} (residue={residue}).";
            return new ScsiCommandResult(dataTransferred, status, FailureDetail: detail);
        }

        return new ScsiCommandResult(dataTransferred, 0);
    }

    private void ClearEndpointHalt(byte endpointAddress)
    {
        try
        {
            // USB 2.0 Standard Request: CLEAR_FEATURE (0x01) -> Recipient: Endpoint (0x02), Feature: ENDPOINT_HALT (0x0000)
            var setup = new UsbSetupPacket(0x02, 0x01, 0x0000, endpointAddress, 0);
            _device.ControlTransfer(setup);
        }
        catch
        {
            // Best-effort stall recovery.
        }
    }

    private static (int InterfaceNumber, ReadEndpointID BulkIn, WriteEndpointID BulkOut) FindMassStorageEndpoints(IUsbDevice device)
    {
        foreach (var config in device.Configs)
        {
            foreach (var iface in config.Interfaces)
            {
                // Class 0x08 = Mass Storage, or fallback to any interface with both Bulk IN and Bulk OUT
                ReadEndpointID? bulkIn = null;
                WriteEndpointID? bulkOut = null;

                foreach (var ep in iface.Endpoints)
                {
                    var isBulk = (ep.Attributes & 0x03) == 0x02;
                    if (!isBulk)
                        continue;

                    if ((ep.EndpointAddress & 0x80) != 0)
                        bulkIn ??= (ReadEndpointID)ep.EndpointAddress;
                    else
                        bulkOut ??= (WriteEndpointID)ep.EndpointAddress;
                }

                if (bulkIn.HasValue && bulkOut.HasValue)
                    return (iface.Number, bulkIn.Value, bulkOut.Value);
            }
        }

        // Standard Mass Storage fallback endpoints
        return (0, ReadEndpointID.Ep01, WriteEndpointID.Ep01);
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            try { _device.ReleaseInterface(_interfaceNumber); } catch { }
            try { _device.Close(); } catch { }
            _device.Dispose();
            _context.Dispose();
            _ioGate.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
