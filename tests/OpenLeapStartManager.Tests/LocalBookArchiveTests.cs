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
}
