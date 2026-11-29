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
