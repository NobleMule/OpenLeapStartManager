using System.Text.Json;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Catalog;

/// <summary>
/// Parses LeapFrog DevManagement catalog JSON files (e.g. leapstart_en_US.json, leapstartHolo_en_US.json).
/// </summary>
public static class CatalogJsonParser
{
    public static IReadOnlyList<BookPackage> Parse(string json, DeviceFamily defaultFamily, string? locale = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        var docOptions = new JsonDocumentOptions
        {
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip
        };
        using var doc = JsonDocument.Parse(json, docOptions);
        var root = doc.RootElement;

        // Build packageId -> (seriesKey, seriesName) lookup from "series.<key>"
        var seriesByPackageId = new Dictionary<string, (string Key, string? Name)>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("series", out var seriesElement) && seriesElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var seriesProp in seriesElement.EnumerateObject())
            {
                if (seriesProp.Value.ValueKind != JsonValueKind.Object)
                    continue;

                var rawSeriesName = GetStringProperty(seriesProp.Value, "name");
                var seriesName = string.IsNullOrWhiteSpace(rawSeriesName) ? null : rawSeriesName;

                if (seriesProp.Value.TryGetProperty("packages", out var pkgArray) &&
                    pkgArray.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in pkgArray.EnumerateArray())
                    {
                        var pkgId = item.GetString();
                        if (!string.IsNullOrWhiteSpace(pkgId) && !seriesByPackageId.ContainsKey(pkgId))
                        {
                            seriesByPackageId[pkgId] = (seriesProp.Name, seriesName);
                        }
                    }
                }
            }
        }

        var normalizedLocale = CatalogMetadataHelper.NormalizeLocaleCode(locale);
        IReadOnlyList<string> locales = normalizedLocale is not null ? [normalizedLocale] : [];

        var results = new List<BookPackage>();
        if (!root.TryGetProperty("packages", out var packagesElement) ||
            packagesElement.ValueKind != JsonValueKind.Object)
        {
            return results;
        }

        foreach (var pkgProp in packagesElement.EnumerateObject())
        {
            var id = pkgProp.Name.Trim();
            if (pkgProp.Value.ValueKind != JsonValueKind.Object)
                continue;

            // Filter out placeholder entries like "dummy_pid"
            if (!DeviceFamilyExtensions.TryParseFromPrefix(id, out var parsedFamily) ||
                !LeapFrogEndpoints.TryExtractHexBookId(id, out _))
            {
                continue;
            }

            var obj = pkgProp.Value;
            var title = GetStringProperty(obj, "title");
            var skills = GetStringProperty(obj, "skills");
            var details = GetStringProperty(obj, "details");
            var version = GetStringProperty(obj, "version");
            var size = GetInt64Property(obj, "size");

            seriesByPackageId.TryGetValue(id, out var seriesInfo);

            results.Add(new BookPackage
            {
                Id = id,
                Family = parsedFamily == defaultFamily ? defaultFamily : parsedFamily,
                Title = string.IsNullOrWhiteSpace(title) ? id : title,
                Skills = skills,
                Details = details,
                Version = version,
                SeriesKey = seriesInfo.Key,
                SeriesName = seriesInfo.Name,
                Locales = locales,
                DeviceSizeBytes = Math.Max(0L, size)
            });
        }

        return results;
    }

    private static string GetStringProperty(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
            return string.Empty;

        return prop.ValueKind switch
        {
            JsonValueKind.String => prop.GetString()?.Trim() ?? string.Empty,
            JsonValueKind.Number => prop.GetRawText(),
            _ => string.Empty
        };
    }

    private static long GetInt64Property(JsonElement obj, string propertyName)
    {
        if (!obj.TryGetProperty(propertyName, out var prop))
            return 0L;

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val))
            return val;

        if (prop.ValueKind == JsonValueKind.String && long.TryParse(prop.GetString(), out var parsed))
            return parsed;

        return 0L;
    }
}
