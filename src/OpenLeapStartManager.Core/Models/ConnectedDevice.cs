namespace OpenLeapStartManager.Core.Models;

/// <summary>
/// Represents a LeapStart device currently connected over USB.
/// </summary>
public sealed record ConnectedDevice
{
    /// <summary>Unique device serial number or hardware ID reported by DFTP INFO.</summary>
    public required string Id { get; init; }

    /// <summary>Human-readable model name (e.g. "LeapStart", "LeapStart 2020", "LeapStartHolo").</summary>
    public required string ModelName { get; init; }

    /// <summary>Device family used to filter compatible books.</summary>
    public required DeviceFamily Family { get; init; }

    /// <summary>USB Vendor ID (defaults to LeapFrog 0x0F63).</summary>
    public ushort UsbVendorId { get; init; } = DeviceFamilyExtensions.LeapFrogVendorId;

    /// <summary>USB Product ID (e.g. 0x0041, 0x0043, 0x0050).</summary>
    public ushort UsbProductId { get; init; }

    /// <summary>Installed firmware version string.</summary>
    public string FirmwareVersion { get; init; } = string.Empty;

    /// <summary>Device locale (e.g. "en_US", "en_GB", "es_MX", "fr_CA").</summary>
    public string Locale { get; init; } = "en_US";

    /// <summary>Total addressable user storage on the device in bytes.</summary>
    public long MemoryTotalBytes { get; init; }

    /// <summary>Currently available free storage on the device in bytes.</summary>
    public long MemoryFreeBytes { get; init; }

    /// <summary>Currently used storage on the device in bytes.</summary>
    public long MemoryUsedBytes => Math.Max(0L, MemoryTotalBytes - MemoryFreeBytes);
}
