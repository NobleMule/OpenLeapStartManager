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

    /// <summary>Battery reading in millivolts reported via DFTP GETS BATTERYLEVEL, if available.</summary>
    public int? BatteryMillivolts { get; init; }

    /// <summary>Optional battery status string reported via DFTP GETS BATTERYSTATUS.</summary>
    public string? BatteryStatus { get; init; }

    /// <summary>Currently used storage on the device in bytes.</summary>
    public long MemoryUsedBytes => Math.Max(0L, MemoryTotalBytes - MemoryFreeBytes);

    /// <summary>Minimum acceptable battery level (in mV) before the device warns of low battery.</summary>
    public int LowBatteryThresholdMillivolts => Family == DeviceFamily.Hlo2 ? 3020 : 2150;

    /// <summary>Nominal full battery level (in mV) used to estimate battery percentage.</summary>
    public int FullBatteryLevelMillivolts => Family == DeviceFamily.Hlo2 ? 3360 : 2510;

    /// <summary>True when a battery reading was reported and is at or below the device's low-battery threshold.</summary>
    public bool IsBatteryLow => BatteryMillivolts is { } mv && mv <= LowBatteryThresholdMillivolts;

    /// <summary>Estimated remaining battery percentage mapped between low-battery cutoff and nominal full level.</summary>
    public int? BatteryPercent
    {
        get
        {
            if (BatteryMillivolts is not { } mv)
                return null;

            var span = FullBatteryLevelMillivolts - LowBatteryThresholdMillivolts;
            if (span <= 0)
                return null;

            var pct = (int)Math.Round((mv - LowBatteryThresholdMillivolts) * 100.0 / span, MidpointRounding.AwayFromZero);
            return Math.Clamp(pct, 0, 100);
        }
    }
}
