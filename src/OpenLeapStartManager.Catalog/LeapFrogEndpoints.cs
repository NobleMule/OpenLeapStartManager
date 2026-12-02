using System.Security.Cryptography;
using System.Text;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Catalog;

/// <summary>
/// Verified LeapFrog HTTP endpoints and URL builders from Phase 0 specification.
/// </summary>
public static class LeapFrogEndpoints
{
    public const string CatalogBaseUrl = "https://lfccontent2.leapfrog.com/lfb_we/LeapStart/DevManagement/";
    public const string PackageBaseUrl = "https://digitalcontent.leapfrog.com/secure/";
    public const string RestServicesBaseUrl = "https://secservices.leapfrog.com/rest/v1";
    public const string SsoEndpointUrl = "https://secservices.leapfrog.com/rest/v1/sso";
    public const string DefaultCallerId = "88f6a91c-0168-4a8c-b750-543f6561efd6";
    public const string DefaultUserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36 OpenLeapStartManager/0.1";
    public const string WindowsVersionDictionaryUrl = "https://lfd.leapfrog.com/lfb/en/pc/pcversiondictionary.xml";
    public const string MacIntelVersionDictionaryUrl = "https://lfd.leapfrog.com/lfb/en/mac/macversiondictionary.xml";
    public const string MacArmVersionDictionaryUrl = "https://lfd.leapfrog.com/lfb_arm/en/mac/macversiondictionary.xml";

    public static readonly IReadOnlyList<string> DefaultLocales = ["en_US", "en_GB", "es_MX", "fr_CA"];

    public const string DefaultWindowsCacheDirectory =
        @"C:\ProgramData\Leapfrog\LeapFrog Connect2\LFC_Downloads\cache";

    public static string GetCatalogUrl(DeviceFamily family, string locale = "en_US")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(locale);
        return $"{CatalogBaseUrl}{family.ToCatalogFileStem()}_{locale}.json";
    }

    public static string GetCoverImageUrl(string packageId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        return $"{CatalogBaseUrl}images/{packageId}.png";
    }

    public static string GetThumbnailImageUrl(string packageId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);
        return $"{CatalogBaseUrl}images/{packageId}_sm.png";
    }

    /// <summary>
    /// Extracts the hex book ID segment (e.g. "0x0042001D") from a package ID like "DELO-0x0042001D-000000".
    /// </summary>
    public static bool TryExtractHexBookId(string packageId, out string hexBookId)
    {
        if (string.IsNullOrWhiteSpace(packageId))
        {
            hexBookId = string.Empty;
            return false;
        }

        var parts = packageId.Split('-');
        if (parts.Length >= 2 && parts[1].StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            hexBookId = parts[1];
            return true;
        }

        hexBookId = string.Empty;
        return false;
    }

    /// <summary>
    /// Builds the package download URL for a package ID, e.g.:
    /// https://digitalcontent.leapfrog.com/secure/0x0042001D/DELO-0x0042001D-000000.lf3
    /// </summary>
    public static string GetPackageDownloadUrl(
        string packageId,
        string extension = ".lf3",
        bool useHttps = true)
    {
        if (!TryExtractHexBookId(packageId, out var hexBookId))
        {
            throw new ArgumentException($"Package ID '{packageId}' does not contain a valid 0x<HEX> book segment.", nameof(packageId));
        }

        var normalizedExt = extension.StartsWith('.') ? extension : "." + extension;
        var baseUrl = useHttps ? PackageBaseUrl : PackageBaseUrl.Replace("https://", "http://", StringComparison.Ordinal);
        return $"{baseUrl}{hexBookId}/{packageId}{normalizedExt}";
    }

    /// <summary>
    /// Computes the lowercase hex MD5 of the UTF-8 download URL, matching LeapFrog Connect 2's
    /// cache filename prefix (&lt;md5&gt;_&lt;sha1&gt;.lf3).
    /// </summary>
    public static string ComputeCacheUrlMd5(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(url));
        return Convert.ToHexStringLower(hash);
    }
}
