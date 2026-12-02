using System.Security.Cryptography;
using System.Text;
using OpenLeapStartManager.Catalog;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Tests;

public class LocalBookArchiveTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "olsm-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task UpsertAndReload_PreservesLocalPathsAcrossCatalogRefreshes()
    {
        var archiveDir = Path.Combine(_tempRoot, "library");
        var archive = new LocalBookArchive(archiveDir);

        var pkg = new BookPackage
        {
            Id = "DELO-0x0042001B-000000",
            Family = DeviceFamily.Delo,
            Title = "Initial Title",
            DeviceSizeBytes = 7_000_000
        };

        await archive.UpsertCatalogPackagesAsync([pkg]);

        var localPkgPath = archive.GetPackageFilePath(DeviceFamily.Delo, pkg.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(localPkgPath)!);
        await File.WriteAllBytesAsync(localPkgPath, [1, 2, 3, 4]);
        await archive.RecordLocalPackageAsync(pkg.Id, localPkgPath, 4, "abcdef0123456789");

        // Re-upsert catalog metadata without local path -> local path & hash must be preserved
        await archive.UpsertCatalogPackagesAsync([pkg with { Title = "Updated Title" }]);

        // Reload in a brand new LocalBookArchive instance to test index.json persistence
        var reloaded = new LocalBookArchive(archiveDir);
        var found = await reloaded.FindByIdAsync(pkg.Id);

        Assert.NotNull(found);
        Assert.Equal("Updated Title", found.Title);
        Assert.Equal(localPkgPath, found.LocalFilePath);
        Assert.Equal("abcdef0123456789", found.Sha1);
        Assert.Equal(4, found.CompressedSizeBytes);
    }

    [Fact]
    public async Task ImportFromLeapFrogCacheAsync_ImportsMatchingValidFilesAndSkipsCorruptOnes()
    {
        var archiveDir = Path.Combine(_tempRoot, "library");
        var cacheDir = Path.Combine(_tempRoot, "lfc_cache");
        Directory.CreateDirectory(cacheDir);

        var archive = new LocalBookArchive(archiveDir);
        var validPkg = new BookPackage
        {
            Id = "DELO-0x0042001B-000000",
            Family = DeviceFamily.Delo,
            Title = "Valid Book",
            DeviceSizeBytes = 6_500_000
        };
        var corruptPkg = new BookPackage
        {
            Id = "HOLO-0x0042001C-000000",
            Family = DeviceFamily.Holo,
            Title = "Corrupt Book",
            DeviceSizeBytes = 25_000_000
        };
        await archive.UpsertCatalogPackagesAsync([validPkg, corruptPkg]);

        // Create a valid cached .lf3 file matching <urlMd5>_<fileSha1>.lf3
        var validBytes = Encoding.UTF8.GetBytes("fake-encrypted-lf3-payload");
        var validSha1 = Convert.ToHexStringLower(SHA1.HashData(validBytes));
        var validUrlMd5 = LeapFrogEndpoints.ComputeCacheUrlMd5(
            LeapFrogEndpoints.GetPackageDownloadUrl(validPkg.Id, ".lf3"));
        await File.WriteAllBytesAsync(Path.Combine(cacheDir, $"{validUrlMd5}_{validSha1}.lf3"), validBytes);

        // Create a corrupted cached .lf3 file (wrong SHA-1 in filename)
        var corruptUrlMd5 = LeapFrogEndpoints.ComputeCacheUrlMd5(
            LeapFrogEndpoints.GetPackageDownloadUrl(corruptPkg.Id, ".lf3"));
        await File.WriteAllBytesAsync(
            Path.Combine(cacheDir, $"{corruptUrlMd5}_0000000000000000000000000000000000000000.lf3"),
            Encoding.UTF8.GetBytes("bad-bytes"));

        var imported = await archive.ImportFromLeapFrogCacheAsync(cacheDir);

        Assert.Equal(1, imported);

        var importedValid = await archive.FindByIdAsync(validPkg.Id);
        Assert.NotNull(importedValid);
        Assert.True(importedValid.HasLocalPackage);
        Assert.True(File.Exists(importedValid.LocalFilePath));
        Assert.Equal(validSha1, importedValid.Sha1);

        var skippedCorrupt = await archive.FindByIdAsync(corruptPkg.Id);
        Assert.NotNull(skippedCorrupt);
        Assert.False(skippedCorrupt.HasLocalPackage);
    }

    [Fact]
    public async Task HydrateMetadataFromCachedCatalogsAsync_PopulatesLocalesAndSeriesWithoutOverwritingLocalFiles()
    {
        var archiveDir = Path.Combine(_tempRoot, "library");
        var archive = new LocalBookArchive(archiveDir);

        var sharedOld = new BookPackage
        {
            Id = "DELO-0x0042001D-000000",
            Family = DeviceFamily.Delo,
            Title = "Shared Book",
            SeriesKey = "level1",
            DeviceSizeBytes = 7_000_000
        };
        var gbOnlyOld = new BookPackage
        {
            Id = "DELO-0x00420023-000000",
            Family = DeviceFamily.Delo,
            Title = "UK Only Book",
            SeriesKey = "LTR1",
            DeviceSizeBytes = 8_000_000
        };
        await archive.UpsertCatalogPackagesAsync([sharedOld, gbOnlyOld]);

        var localPkgPath = archive.GetPackageFilePath(DeviceFamily.Delo, sharedOld.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(localPkgPath)!);
        await File.WriteAllBytesAsync(localPkgPath, [9, 8, 7, 6]);
        await archive.RecordLocalPackageAsync(sharedOld.Id, localPkgPath, 4, "feedface01234567");

        Directory.CreateDirectory(archive.CatalogsDirectory);
        await File.WriteAllTextAsync(
            archive.GetRawCatalogFilePath(DeviceFamily.Delo, "en_GB"),
            """
            {
              "packages": {
                "DELO-0x0042001D-000000": { "title": "Shared Book", "size": 7000000 },
                "DELO-0x00420023-000000": { "title": "UK Only Book", "size": 8000000 }
              },
              "series": {
                "level1": { "name": "Level 1", "packages": ["DELO-0x0042001D-000000"] },
                "LTR1": { "name": "Learn to Read Volume 1", "packages": ["DELO-0x00420023-000000"] }
              }
            }
            """);

        await File.WriteAllTextAsync(
            archive.GetRawCatalogFilePath(DeviceFamily.Delo, "en_US"),
            """
            {
              "packages": {
                "DELO-0x0042001D-000000": { "title": "Shared Book", "size": 7000000 }
              },
              "series": {
                "level1": { "name": "Level 1", "packages": ["DELO-0x0042001D-000000"] }
              }
            }
            """);

        var reloaded = new LocalBookArchive(archiveDir);
        var updatedCount = await reloaded.HydrateMetadataFromCachedCatalogsAsync();
        Assert.Equal(2, updatedCount);

        // Verify persisted in index.json and local package path/hash intact
        var persisted = new LocalBookArchive(archiveDir);
        var sharedHydrated = await persisted.FindByIdAsync(sharedOld.Id);
        Assert.NotNull(sharedHydrated);
        Assert.Equal(["en_GB", "en_US"], sharedHydrated.Locales);
        Assert.Equal("Level 1", sharedHydrated.SeriesName);
        Assert.Equal(localPkgPath, sharedHydrated.LocalFilePath);
        Assert.Equal("feedface01234567", sharedHydrated.Sha1);
        Assert.Equal(4, sharedHydrated.CompressedSizeBytes);

        var gbHydrated = await persisted.FindByIdAsync(gbOnlyOld.Id);
        Assert.NotNull(gbHydrated);
        Assert.Equal(["en_GB"], gbHydrated.Locales);
        Assert.Equal("Learn to Read Volume 1", gbHydrated.SeriesName);
    }
}
