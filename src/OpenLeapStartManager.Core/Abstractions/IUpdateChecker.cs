namespace OpenLeapStartManager.Core.Abstractions;

/// <summary>
/// Component entry parsed from LeapFrog's external pcversiondictionary.xml / macversiondictionary.xml.
/// </summary>
public sealed record ExternalSoftwareComponent
{
    public required string Name { get; init; }
    public string Pid { get; init; } = string.Empty;
    public required string Version { get; init; }
    public string Date { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string Checksum { get; init; } = string.Empty;
    public long SizeBytes { get; init; }
    public string Type { get; init; } = string.Empty;
}

/// <summary>
/// Checks LeapFrog's official version dictionary XML for external software/plugin updates.
/// </summary>
public interface IUpdateChecker
{
    Task<IReadOnlyList<ExternalSoftwareComponent>> CheckForUpdatesAsync(CancellationToken cancellationToken = default);
}
