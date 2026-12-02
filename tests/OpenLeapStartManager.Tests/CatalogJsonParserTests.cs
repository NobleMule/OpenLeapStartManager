using OpenLeapStartManager.Catalog;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Tests;

public class CatalogJsonParserTests
{
    private const string SampleCatalogJson = """
        {
          "packages": {
            "dummy_pid": {
              "title": "",
              "skills": "Test(replace)",
              "size": 0,
              "version": "0",
              "details": "Default copy (replace)."
            },
            "DELO-0x0042001D-000000": {
              "title": "Alphabet Adventures",
              "skills": "Letters & Sounds",
              "size": 7456123,
              "version": "1.0.0.2",
              "details": "Explore letters with music."
            },
            "DELO-0x0042002B-000000": {
              "title": "Learn to Read Book 1",
              "skills": "Phonics",
              "size": 6897664,
              "version": "1.0.0.1",
              "details": "Short vowels."
            }
          },
          "series": {
            "LTR1": {
              "name": "Learn to Read Volume 1",
              "packages": ["DELO-0x0042002B-000000"]
            }
          }
        }
        """;

    [Fact]
    public void Parse_FiltersDummyEntriesAndMapsSeriesKeys()
    {
        var packages = CatalogJsonParser.Parse(SampleCatalogJson, DeviceFamily.Delo);

        Assert.Equal(2, packages.Count);
        Assert.DoesNotContain(packages, p => p.Id == "dummy_pid");

        var alpha = Assert.Single(packages, p => p.Id == "DELO-0x0042001D-000000");
        Assert.Equal(DeviceFamily.Delo, alpha.Family);
        Assert.Equal("Alphabet Adventures", alpha.Title);
        Assert.Equal("Letters & Sounds", alpha.Skills);
        Assert.Equal(7456123, alpha.DeviceSizeBytes);
        Assert.Equal("1.0.0.2", alpha.Version);
        Assert.Null(alpha.SeriesKey);

        var ltr = Assert.Single(packages, p => p.Id == "DELO-0x0042002B-000000");
        Assert.Equal("LTR1", ltr.SeriesKey);
        Assert.Equal("Learn to Read Volume 1", ltr.SeriesName);
    }

    [Fact]
    public void Parse_RecordsLocaleAndNormalizesCategoryNamesAcrossLanguages()
    {
        var french = CatalogJsonParser.Parse(SampleCatalogJson, DeviceFamily.Delo, "fr-ca");
        var ltr = Assert.Single(french, p => p.Id == "DELO-0x0042002B-000000");
        Assert.Equal(["fr_CA"], ltr.Locales);

        Assert.Equal("Level 1", CatalogMetadataHelper.GetCategoryDisplayName("level1", "Niveau 1"));
        Assert.Equal("Learn to Read Volume 2", CatalogMetadataHelper.GetCategoryDisplayName("LTR2", null));
        Assert.Equal("Other", CatalogMetadataHelper.GetCategoryDisplayName(null, null));
    }

    [Fact]
    public void ResolveDefaultLocale_MatchesOsLocaleOrFallsBackToEnglish()
    {
        var available = new[] { "fr_CA", "en_US", "en_GB", "es_MX" };

        Assert.Equal("en_GB", CatalogMetadataHelper.ResolveDefaultLocale(available, "en-GB"));
        Assert.Equal("en_US", CatalogMetadataHelper.ResolveDefaultLocale(available, "en-US"));
        Assert.Equal("fr_CA", CatalogMetadataHelper.ResolveDefaultLocale(available, "fr-CA"));

        var enPrefixMatch = CatalogMetadataHelper.ResolveDefaultLocale(available, "en-AU");
        Assert.StartsWith("en_", enPrefixMatch, StringComparison.Ordinal);

        var deFallback = CatalogMetadataHelper.ResolveDefaultLocale(available, "de-DE");
        Assert.StartsWith("en_", deFallback, StringComparison.Ordinal);

        Assert.Equal("en_GB", CatalogMetadataHelper.ResolveDefaultLocale(["en_GB", "fr_CA"], "de-DE"));
    }

    [Fact]
    public void FormatDetailsText_DecodesHtmlBreaksAndEntities()
    {
        const string raw = "Explore skills.<br><br>&#8226; Level 1 &amp; Fun<br/>&#8226; Ages 3-5";
        var formatted = CatalogMetadataHelper.FormatDetailsText(raw);
        Assert.Equal("Explore skills.\n\n• Level 1 & Fun\n• Ages 3-5", formatted);
    }

    [Fact]
    public void LeapFrogEndpoints_ComputesVerifiedCacheUrlMd5()
    {
        // Verified directly against LeapFrog Connect 2 logs on Windows
        var url = LeapFrogEndpoints.GetPackageDownloadUrl("DELO-0x0042001B-000000", ".lf3");
        Assert.Equal("https://digitalcontent.leapfrog.com/secure/0x0042001B/DELO-0x0042001B-000000.lf3", url);
        Assert.Equal("12af0de84dd89de589f2ac07a2940e14", LeapFrogEndpoints.ComputeCacheUrlMd5(url));
    }
}
