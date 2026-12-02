namespace OpenLeapStartManager.Core.Models;

/// <summary>
/// Represents a LeapStart book package (.lf2 / .lf3) along with catalog metadata and local file paths.
/// </summary>
public sealed record BookPackage
{
    /// <summary>
    /// Full package identifier (e.g. "DELO-0x0042001D-000000" or "HOLO-0x0042001D-000000").
    /// </summary>
    public required string Id { get; init; }

    /// <summary>Target device family for this package.</summary>
    public required DeviceFamily Family { get; init; }

    /// <summary>Display title of the book.</summary>
    public required string Title { get; init; }

    /// <summary>Skills summary from the LeapFrog catalog.</summary>
    public string Skills { get; init; } = string.Empty;

    /// <summary>Longer description / details from the LeapFrog catalog.</summary>
    public string Details { get; init; } = string.Empty;

    /// <summary>Package version string from the catalog (e.g. "1.0.0.0").</summary>
    public string Version { get; init; } = string.Empty;

    /// <summary>Optional catalog series key (e.g. "LTR1", "level1", "sample").</summary>
    public string? SeriesKey { get; init; }

    /// <summary>Friendly series/category name from the catalog (e.g. "Level 1", "Learn to Read Volume 1").</summary>
    public string? SeriesName { get; init; }

    /// <summary>Distinct LeapFrog catalog locales this package appears in (e.g. ["en_GB"], ["en_US", "en_GB"]).</summary>
    public IReadOnlyList<string> Locales { get; init; } = [];

    /// <summary>Uncompressed / on-device footprint in bytes (used for storage projection).</summary>
    public long DeviceSizeBytes { get; init; }

    /// <summary>Compressed .lf2/.lf3 archive size on disk in bytes.</summary>
    public long CompressedSizeBytes { get; init; }

    /// <summary>Expected or verified lowercase SHA-1 hex digest of the .lf2/.lf3 file.</summary>
    public string? Sha1 { get; init; }

    /// <summary>Absolute path to the locally archived .lf2/.lf3 package, if downloaded/imported.</summary>
    public string? LocalFilePath { get; init; }

    /// <summary>Absolute path to the full cover PNG image, if cached locally.</summary>
    public string? CoverImagePath { get; init; }

    /// <summary>Absolute path to the small thumbnail PNG image, if cached locally.</summary>
    public string? ThumbnailPath { get; init; }

    /// <summary>True when a local package path is recorded.</summary>
    public bool HasLocalPackage => !string.IsNullOrWhiteSpace(LocalFilePath);
}
