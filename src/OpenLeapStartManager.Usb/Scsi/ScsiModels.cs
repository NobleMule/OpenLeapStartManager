using System.Buffers.Binary;

namespace OpenLeapStartManager.Usb.Scsi;

/// <summary>
/// Data transfer direction for a SCSI Command Descriptor Block (matches Windows SCSI_IOCTL_DATA_*).
/// </summary>
public enum ScsiDataDirection : byte
{
    Out = 0,
    In = 1,
    None = 2
}

/// <summary>
/// Exception thrown when a SCSI command completes transport but returns a non-zero SCSI/CSW status byte.
/// </summary>
public sealed class ScsiCommandFailedException(byte opcode, byte statusCode, string message) : IOException(message)
{
    public byte Opcode { get; } = opcode;
    public byte StatusCode { get; } = statusCode;
}

/// <summary>
/// Outcome of executing a SCSI Command Descriptor Block without throwing for non-zero SCSI/CSW status bytes.
/// </summary>
public readonly record struct ScsiCommandResult(
    int BytesTransferred,
    byte ScsiStatus,
    byte SenseKey = 0,
    byte Asc = 0,
    byte Ascq = 0,
    string? FailureDetail = null)
{
    public bool IsSuccess => ScsiStatus == 0;
}

/// <summary>
/// Low-level SCSI command transport abstraction (implemented by LibUsb Bulk-Only Transport and testable fakes).
/// </summary>
public interface IScsiTransport : IAsyncDisposable
{
    bool IsOpen { get; }
    ushort VendorId { get; }
    ushort ProductId { get; }
    string DevicePath { get; }

    Task<int> ExecuteCdbAsync(
        ReadOnlyMemory<byte> cdb,
        Memory<byte> dataBuffer,
        ScsiDataDirection direction,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    async Task<ScsiCommandResult> ExecuteCdbWithStatusAsync(
        ReadOnlyMemory<byte> cdb,
        Memory<byte> dataBuffer,
        ScsiDataDirection direction,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var transferred = await ExecuteCdbAsync(cdb, dataBuffer, direction, timeout, cancellationToken)
                .ConfigureAwait(false);
            return new ScsiCommandResult(transferred, 0);
        }
        catch (ScsiCommandFailedException ex)
        {
            return new ScsiCommandResult(0, ex.StatusCode, FailureDetail: ex.Message);
        }
    }
}

/// <summary>
/// Builds verified 10-byte SCSI CDBs for LeapStart MSC-DFTP and vendor device control.
/// </summary>
public static class ScsiCdbBuilder
{
    public const int SectorSize = 512;
    public const uint ControlChannelLba = 0x20;
    public const uint DataChannelLba = 0x40;

    /// <summary>
    /// Standard 10-byte SCSI READ(10) [0x28, 0x00, LBA BE, 0x00, Sectors BE, 0x00].
    /// </summary>
    public static byte[] BuildRead10(uint lba, ushort sectorCount)
    {
        var cdb = new byte[10];
        cdb[0] = 0x28;
        BinaryPrimitives.WriteUInt32BigEndian(cdb.AsSpan(2, 4), lba);
        BinaryPrimitives.WriteUInt16BigEndian(cdb.AsSpan(7, 2), sectorCount);
        return cdb;
    }

    /// <summary>
    /// Standard 10-byte SCSI WRITE(10) with FUA=1 [0x2A, 0x08, LBA BE, 0x00, Sectors BE, 0x00].
    /// </summary>
    public static byte[] BuildWrite10Fua(uint lba, ushort sectorCount)
    {
        var cdb = new byte[10];
        cdb[0] = 0x2A;
        cdb[1] = 0x08; // Force Unit Access (verified at 0x455774 in LeapStart_Plugin.exe)
        BinaryPrimitives.WriteUInt32BigEndian(cdb.AsSpan(2, 4), lba);
        BinaryPrimitives.WriteUInt16BigEndian(cdb.AsSpan(7, 2), sectorCount);
        return cdb;
    }

    /// <summary>Vendor 0xC1 Lock command (NO_DATA).</summary>
    public static byte[] BuildVendorLock() => [0xC1, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Vendor 0xC2 Unlock command (NO_DATA).</summary>
    public static byte[] BuildVendorUnlock() => [0xC2, 0, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Vendor 0xC3 Read device property (DATA_IN).</summary>
    public static byte[] BuildVendorReadProperty(byte propertyId) => [0xC3, propertyId, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Vendor 0xC4 Write device property (DATA_OUT).</summary>
    public static byte[] BuildVendorWriteProperty(byte propertyId) => [0xC4, propertyId, 0, 0, 0, 0, 0, 0, 0, 0];

    /// <summary>Rounds a byte length up to a 512-byte sector boundary (minimum 1 sector).</summary>
    public static int AlignToSectorSize(int byteLength)
    {
        if (byteLength <= 0)
            return SectorSize;
        var rem = byteLength % SectorSize;
        return rem == 0 ? byteLength : byteLength + (SectorSize - rem);
    }
}

/// <summary>
/// USB Mass Storage Bulk-Only Transport (BOT 1.0) CBW (31 bytes) and CSW (13 bytes) framing.
/// </summary>
public static class UsbBotProtocol
{
    public const uint CbwSignature = 0x43425355; // "USBC" little-endian
    public const uint CswSignature = 0x53425355; // "USBS" little-endian
    public const int CbwLength = 31;
    public const int CswLength = 13;

    public const byte CswStatusPassed = 0x00;
    public const byte CswStatusFailed = 0x01;
    public const byte CswStatusPhaseError = 0x02;

    public static byte[] BuildCbw(
        uint tag,
        uint dataTransferLength,
        ScsiDataDirection direction,
        ReadOnlySpan<byte> cdb,
        byte lun = 0)
    {
        if (cdb.Length is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(cdb), "CDB length must be 1..16 bytes.");

        var cbw = new byte[CbwLength];
        BinaryPrimitives.WriteUInt32LittleEndian(cbw.AsSpan(0, 4), CbwSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(cbw.AsSpan(4, 4), tag);
        BinaryPrimitives.WriteUInt32LittleEndian(cbw.AsSpan(8, 4), dataTransferLength);
        cbw[12] = direction == ScsiDataDirection.In ? (byte)0x80 : (byte)0x00;
        cbw[13] = (byte)(lun & 0x0F);
        cbw[14] = (byte)cdb.Length;
        cdb.CopyTo(cbw.AsSpan(15, cdb.Length));
        return cbw;
    }

    public static (uint Tag, uint DataResidue, byte Status) ParseCsw(ReadOnlySpan<byte> csw, uint expectedTag)
    {
        if (csw.Length < CswLength)
            throw new IOException($"Invalid USB BOT CSW length: {csw.Length} (expected {CswLength}).");

        var signature = BinaryPrimitives.ReadUInt32LittleEndian(csw[..4]);
        if (signature != CswSignature)
            throw new IOException($"Invalid USB BOT CSW signature: 0x{signature:X8} (expected 0x{CswSignature:X8}).");

        var tag = BinaryPrimitives.ReadUInt32LittleEndian(csw.Slice(4, 4));
        if (tag != expectedTag)
            throw new IOException($"USB BOT CSW tag mismatch: got 0x{tag:X8}, expected 0x{expectedTag:X8}.");

        var residue = BinaryPrimitives.ReadUInt32LittleEndian(csw.Slice(8, 4));
        var status = csw[12];
        return (tag, residue, status);
    }
}
