using System.Runtime.InteropServices;
using System.Xml;
using System.Xml.Linq;
using OpenLeapStartManager.Core.Abstractions;

namespace OpenLeapStartManager.Catalog;

/// <summary>
/// Checks LeapFrog's official pcversiondictionary.xml / macversiondictionary.xml for external
/// LeapFrog Connect and LeapStart plugin updates.
/// </summary>
public sealed class LeapFrogUpdateChecker : IUpdateChecker
{
    private readonly HttpClient _httpClient;
    private readonly string _dictionaryUrl;

    public LeapFrogUpdateChecker(HttpClient httpClient, string? dictionaryUrl = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _dictionaryUrl = string.IsNullOrWhiteSpace(dictionaryUrl)
            ? GetPlatformDefaultUrl()
            : dictionaryUrl;
    }

    public static string GetPlatformDefaultUrl()
    {
        if (OperatingSystem.IsMacOS())
        {
            return RuntimeInformation.OSArchitecture == Architecture.Arm64
                ? LeapFrogEndpoints.MacArmVersionDictionaryUrl
                : LeapFrogEndpoints.MacIntelVersionDictionaryUrl;
        }

        return LeapFrogEndpoints.WindowsVersionDictionaryUrl;
    }

    public async Task<IReadOnlyList<ExternalSoftwareComponent>> CheckForUpdatesAsync(
        CancellationToken cancellationToken = default)
    {
        using var response = await _httpClient.GetAsync(_dictionaryUrl, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var xml = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return ParseVersionDictionaryXml(xml);
    }

    /// <summary>
    /// Parses LeapFrog's &lt;LfVersionInfo&gt;&lt;Component&gt; XML manifest safely (ignoring DTD).
    /// </summary>
    public static IReadOnlyList<ExternalSoftwareComponent> ParseVersionDictionaryXml(string xml)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(xml);

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Ignore,
            XmlResolver = null
        };

        using var stringReader = new StringReader(xml);
        using var xmlReader = XmlReader.Create(stringReader, settings);
        var doc = XDocument.Load(xmlReader);

        var components = new List<ExternalSoftwareComponent>();
        var root = doc.Root;
        if (root is null)
            return components;

        foreach (var elem in root.Elements("Component"))
        {
            var name = elem.Element("Name")?.Value.Trim() ?? string.Empty;
            var version = elem.Element("Version")?.Value.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(version))
                continue;

            long.TryParse(elem.Element("Size")?.Value.Trim(), out var sizeBytes);

            components.Add(new ExternalSoftwareComponent
            {
                Name = name,
                Pid = elem.Element("pid")?.Value.Trim() ?? string.Empty,
                Version = version,
                Date = elem.Element("Date")?.Value.Trim() ?? string.Empty,
                Url = elem.Element("Url")?.Value.Trim() ?? string.Empty,
                Checksum = elem.Element("Checksum")?.Value.Trim() ?? string.Empty,
                SizeBytes = Math.Max(0L, sizeBytes),
                Type = elem.Element("Type")?.Value.Trim() ?? string.Empty
            });
        }

        return components;
    }

    /// <summary>
    /// Selects the highest-version entry per component name (useful for showing latest LeapFrog Connect / LeapStart plugin).
    /// </summary>
    public static IReadOnlyList<ExternalSoftwareComponent> GetLatestPerComponent(
        IEnumerable<ExternalSoftwareComponent> components)
    {
        return components
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g
                .OrderByDescending(c => Version.TryParse(c.Version, out var v) ? v : new Version(0, 0))
                .ThenByDescending(c => c.Version, StringComparer.Ordinal)
                .First())
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
