using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Catalog;

/// <summary>
/// Helpers for normalizing LeapFrog catalog locales, friendly series/category names,
/// cached catalog filenames, and HTML-encoded package descriptions.
/// </summary>
public static partial class CatalogMetadataHelper
{
    public const string AllCategoriesOption = "All Categories";
    public const string UncategorizedDisplayName = "Other";

    private static readonly IReadOnlyList<DeviceFamily> FamiliesByStemLengthDescending =
        Enum.GetValues<DeviceFamily>()
            .OrderByDescending(f => f.ToCatalogFileStem().Length)
            .ToArray();

    public static string? NormalizeLocaleCode(string? localeCode)
    {
        if (string.IsNullOrWhiteSpace(localeCode))
            return null;

        var normalized = localeCode.Trim().Replace('-', '_');
        if (normalized.Length == 5 &&
            normalized[2] == '_' &&
            char.IsAsciiLetter(normalized[0]) &&
            char.IsAsciiLetter(normalized[1]) &&
            char.IsAsciiLetter(normalized[3]) &&
            char.IsAsciiLetter(normalized[4]))
        {
            return $"{char.ToLowerInvariant(normalized[0])}{char.ToLowerInvariant(normalized[1])}_" +
                   $"{char.ToUpperInvariant(normalized[3])}{char.ToUpperInvariant(normalized[4])}";
        }

        return normalized;
    }

    public static string GetLocaleDisplayName(string localeCode)
    {
        var normalized = NormalizeLocaleCode(localeCode);
        return normalized switch
        {
            "en_GB" => "English (UK)",
            "en_US" => "English (US)",
            "en_CA" => "English (CA)",
            "fr_CA" => "French (CA)",
            "fr_FR" => "French (FR)",
            "es_MX" => "Spanish (MX)",
            "es_ES" => "Spanish (ES)",
            "de_DE" => "German (DE)",
            _ => normalized ?? localeCode.Trim()
        };
    }

    public static int GetLocaleSortOrder(string localeCode) => NormalizeLocaleCode(localeCode) switch
    {
        "en_GB" => 1,
        "en_US" => 2,
        "en_CA" => 3,
        "fr_CA" => 4,
        "fr_FR" => 5,
        "es_MX" => 6,
        "es_ES" => 7,
        "de_DE" => 8,
        _ => 99
    };

    public static string? ResolveDefaultLocale(IEnumerable<string> availableLocales, string? preferredLocale = null)
    {
        ArgumentNullException.ThrowIfNull(availableLocales);

        var available = availableLocales
            .Select(NormalizeLocaleCode)
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .Select(l => l!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(GetLocaleSortOrder)
            .ThenBy(l => l, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (available.Count == 0)
            return null;

        var rawCandidate = !string.IsNullOrWhiteSpace(preferredLocale)
            ? preferredLocale
            : (!string.IsNullOrWhiteSpace(CultureInfo.CurrentCulture.Name)
                ? CultureInfo.CurrentCulture.Name
                : CultureInfo.CurrentUICulture.Name);

        var normalizedCandidate = NormalizeLocaleCode(rawCandidate);

        if (!string.IsNullOrWhiteSpace(normalizedCandidate))
        {
            var exactMatch = available.FirstOrDefault(l =>
                string.Equals(l, normalizedCandidate, StringComparison.OrdinalIgnoreCase));
            if (exactMatch is not null)
                return exactMatch;

            var underscoreIdx = normalizedCandidate.IndexOf('_');
            var langPrefix = underscoreIdx > 0 ? normalizedCandidate[..underscoreIdx] : normalizedCandidate;
            if (langPrefix.Length >= 2)
            {
                var languageMatch = available.FirstOrDefault(l =>
                    string.Equals(l, langPrefix, StringComparison.OrdinalIgnoreCase) ||
                    l.StartsWith(langPrefix + "_", StringComparison.OrdinalIgnoreCase));
                if (languageMatch is not null)
                    return languageMatch;
            }
        }

        // Fall back to English if the OS locale has no catalog match, then first available locale.
        var englishUs = available.FirstOrDefault(l => string.Equals(l, "en_US", StringComparison.OrdinalIgnoreCase));
        if (englishUs is not null)
            return englishUs;

        var englishGb = available.FirstOrDefault(l => string.Equals(l, "en_GB", StringComparison.OrdinalIgnoreCase));
        if (englishGb is not null)
            return englishGb;

        var anyEnglish = available.FirstOrDefault(l =>
            l.StartsWith("en_", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(l, "en", StringComparison.OrdinalIgnoreCase));
        return anyEnglish ?? available[0];
    }

    public static string GetCategoryDisplayName(string? seriesKey, string? seriesName)
    {
        var key = seriesKey?.Trim().ToLowerInvariant();
        if (key is not null)
        {
            switch (key)
            {
                case "level1": return "Level 1";
                case "level2": return "Level 2";
                case "level3": return "Level 3";
                case "level4": return "Level 4";
                case "ltr1": return "Learn to Read Volume 1";
                case "ltr2": return "Learn to Read Volume 2";
                case "sample": return "Sample";
            }
        }

        if (!string.IsNullOrWhiteSpace(seriesName))
            return seriesName.Trim();

        if (!string.IsNullOrWhiteSpace(seriesKey))
            return seriesKey.Trim();

        return UncategorizedDisplayName;
    }

    public static int GetCategorySortOrder(string categoryDisplayName) => categoryDisplayName.Trim() switch
    {
        "Level 1" => 1,
        "Level 2" => 2,
        "Level 3" => 3,
        "Level 4" => 4,
        "Learn to Read Volume 1" => 5,
        "Learn to Read Volume 2" => 6,
        "Sample" => 7,
        UncategorizedDisplayName => 99,
        _ => 50
    };

    public static string FormatDetailsText(string? rawDetails)
    {
        if (string.IsNullOrWhiteSpace(rawDetails))
            return string.Empty;

        var withNewlines = HtmlBreakRegex().Replace(rawDetails, "\n");
        var stripped = HtmlTagRegex().Replace(withNewlines, string.Empty);
        var decoded = WebUtility.HtmlDecode(stripped)
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n');

        var lines = decoded.Split('\n').Select(l => l.TrimEnd());
        var normalized = string.Join('\n', lines);
        return ExcessNewlinesRegex().Replace(normalized, "\n\n").Trim();
    }

    public static bool TryParseCatalogFilename(string fileName, out DeviceFamily family, out string locale)
    {
        family = default;
        locale = string.Empty;

        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        var nameOnly = Path.GetFileName(fileName);
        if (!nameOnly.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;

        var stem = nameOnly[..^5];
        foreach (var candidateFamily in FamiliesByStemLengthDescending)
        {
            var prefix = candidateFamily.ToCatalogFileStem() + "_";
            if (stem.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var suffix = stem[prefix.Length..];
                var normalizedLocale = NormalizeLocaleCode(suffix);
                if (!string.IsNullOrWhiteSpace(normalizedLocale))
                {
                    family = candidateFamily;
                    locale = normalizedLocale;
                    return true;
                }
            }
        }

        return false;
    }

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExcessNewlinesRegex();
}
