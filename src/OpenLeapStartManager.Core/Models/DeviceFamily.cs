namespace OpenLeapStartManager.Core.Models;

/// <summary>
/// LeapStart hardware / package family.
/// Determines which catalog JSON and .lf2/.lf3 package prefix a device uses.
/// </summary>
public enum DeviceFamily
{
    /// <summary>Original LeapStart (PID 0x0041) and LeapStart 2020 (PID 0x0043) — audio-only.</summary>
    Delo,

    /// <summary>LeapStart 3D / LeapStartHolo (PID 0x0050) — includes 3D animations.</summary>
    Holo,

    /// <summary>LeapStart 3D 2019.</summary>
    Hlo2,

    /// <summary>LeapStart Pen.</summary>
    Lssb
}

public static class DeviceFamilyExtensions
{
    public const ushort LeapFrogVendorId = 0x0F63;
    public const ushort LeapStartOriginalProductId = 0x0041;
    public const ushort LeapStart2020ProductId = 0x0043;
    public const ushort LeapStartHoloProductId = 0x0050;

    /// <summary>
    /// Uppercase package filename prefix (e.g. "DELO", "HOLO", "HLO2", "LSSB").
    /// </summary>
    public static string ToPackagePrefix(this DeviceFamily family) => family switch
    {
        DeviceFamily.Delo => "DELO",
        DeviceFamily.Holo => "HOLO",
        DeviceFamily.Hlo2 => "HLO2",
        DeviceFamily.Lssb => "LSSB",
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown device family.")
    };

    /// <summary>
    /// Catalog JSON filename stem on lfccontent2.leapfrog.com (before "_&lt;locale&gt;.json").
    /// </summary>
    public static string ToCatalogFileStem(this DeviceFamily family) => family switch
    {
        DeviceFamily.Delo => "leapstart",
        DeviceFamily.Holo => "leapstartHolo",
        DeviceFamily.Hlo2 => "leapstartHolo2019",
        DeviceFamily.Lssb => "leapstartPen",
        _ => throw new ArgumentOutOfRangeException(nameof(family), family, "Unknown device family.")
    };

    /// <summary>
    /// Human-readable display name for the family.
    /// </summary>
    public static string ToDisplayName(this DeviceFamily family) => family switch
    {
        DeviceFamily.Delo => "LeapStart (Audio)",
        DeviceFamily.Holo => "LeapStart 3D",
        DeviceFamily.Hlo2 => "LeapStart 3D (2019)",
        DeviceFamily.Lssb => "LeapStart Go (Pen)",
        _ => family.ToString()
    };

    /// <summary>
    /// End-user explanation of which physical LeapStart hardware this package family targets.
    /// </summary>
    public static string ToHardwareDescription(this DeviceFamily family) => family switch
    {
        DeviceFamily.Delo => "Original LeapStart & LeapStart 2020 — audio-only books, no screen (DELO)",
        DeviceFamily.Holo => "LeapStart 3D (2018) — includes lid screen 3D animations (HOLO)",
        DeviceFamily.Hlo2 => "LeapStart 3D (2019 revision) — 2019 hardware with lid screen animations (HLO2)",
        DeviceFamily.Lssb => "LeapStart Go — standalone stylus pen with built-in screen (LSSB)",
        _ => family.ToString()
    };

    /// <summary>
    /// Resolves a <see cref="DeviceFamily"/> from a package prefix or full package ID (e.g. "DELO-0x0042001D-000000").
    /// </summary>
    public static bool TryParseFromPrefix(string? value, out DeviceFamily family)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            family = default;
            return false;
        }

        var span = value.AsSpan().Trim();
        var dashIndex = span.IndexOf('-');
        var prefix = dashIndex >= 0 ? span[..dashIndex] : span;

        if (prefix.Equals("DELO", StringComparison.OrdinalIgnoreCase))
        {
            family = DeviceFamily.Delo;
            return true;
        }

        if (prefix.Equals("HOLO", StringComparison.OrdinalIgnoreCase))
        {
            family = DeviceFamily.Holo;
            return true;
        }

        if (prefix.Equals("HLO2", StringComparison.OrdinalIgnoreCase))
        {
            family = DeviceFamily.Hlo2;
            return true;
        }

        if (prefix.Equals("LSSB", StringComparison.OrdinalIgnoreCase))
        {
            family = DeviceFamily.Lssb;
            return true;
        }

        family = default;
        return false;
    }

    /// <summary>
    /// Maps a known LeapFrog USB Product ID (VID 0x0F63) to its <see cref="DeviceFamily"/>.
    /// </summary>
    public static bool TryFromUsbProductId(ushort productId, out DeviceFamily family)
    {
        switch (productId)
        {
            case LeapStartOriginalProductId:
            case LeapStart2020ProductId:
                family = DeviceFamily.Delo;
                return true;
            case LeapStartHoloProductId:
                family = DeviceFamily.Holo;
                return true;
            default:
                family = default;
                return false;
        }
    }
}
