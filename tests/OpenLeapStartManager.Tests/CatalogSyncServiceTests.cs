using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using OpenLeapStartManager.Catalog;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Tests;

public class CatalogSyncServiceTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "olsm-sync-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Fact]
    public async Task SyncAndBulkDownload_DownloadsCatalogCoversAndVerifiedPackagesWithLf2Fallback()
    {
        var lf3Bytes = Encoding.UTF8.GetBytes("encrypted-lf3-content-for-delo");
        var lf3Md5 = Convert.ToHexStringLower(MD5.HashData(lf3Bytes));
        var lf3Sha1 = Convert.ToHexStringLower(SHA1.HashData(lf3Bytes));

        var lf2Bytes = Encoding.UTF8.GetBytes("encrypted-lf2-fallback-content");
        var lf2Md5 = Convert.ToHexStringLower(MD5.HashData(lf2Bytes));

        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };

        const string deloJson = """
            {
              "packages": {
                "DELO-0x0042001D-000000": { "title": "Book LF3", "size": 5000000, "version": "1.0" },
                "DELO-0x0042001E-000000": { "title": "Book LF2", "size": 3000000, "version": "1.0" }
              }
            }
            """;

        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.ToString();

            if (url.EndsWith("leapstart_en_US.json", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(deloJson, Encoding.UTF8, "application/json") };

            if (url.EndsWith(".png", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(pngBytes) };

            if (url.EndsWith("DELO-0x0042001D-000000.lf3", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(lf3Bytes) };
                resp.Headers.ETag = new EntityTagHeaderValue($"\"{lf3Md5}\"");
                return resp;
            }

            if (url.EndsWith("DELO-0x0042001E-000000.lf3", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            if (url.EndsWith("DELO-0x0042001E-000000.lf2", StringComparison.Ordinal))
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(lf2Bytes) };
                resp.Headers.ETag = new EntityTagHeaderValue($"\"{lf2Md5}\"");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });

        using var httpClient = new HttpClient(handler);
        var archive = new LocalBookArchive(_tempRoot);
        var sync = new CatalogSyncService(httpClient, archive, maxRetries: 2);

        var syncedCount = await sync.SyncCatalogsAsync([DeviceFamily.Delo], ["en_US", "en_GB"]);
        Assert.Equal(2, syncedCount);

        var coversDownloaded = await sync.DownloadMissingCoversAsync(DeviceFamily.Delo);
        Assert.Equal(2, coversDownloaded);

        var summary = await sync.DownloadMissingPackagesAsync(DeviceFamily.Delo);
        Assert.Equal(2, summary.TotalMissing);
        Assert.Equal(2, summary.Downloaded);
        Assert.Equal(0, summary.Failed);

        var bookLf3 = await archive.FindByIdAsync("DELO-0x0042001D-000000");
        Assert.NotNull(bookLf3);
        Assert.Equal(lf3Sha1, bookLf3.Sha1);
        Assert.True(File.Exists(bookLf3.LocalFilePath));
        Assert.EndsWith(".lf3", bookLf3.LocalFilePath);
        Assert.True(File.Exists(bookLf3.CoverImagePath));
        Assert.True(File.Exists(bookLf3.ThumbnailPath));

        var bookLf2 = await archive.FindByIdAsync("DELO-0x0042001E-000000");
        Assert.NotNull(bookLf2);
        Assert.True(File.Exists(bookLf2.LocalFilePath));
        Assert.EndsWith(".lf2", bookLf2.LocalFilePath);
    }

    [Fact]
    public async Task DownloadMissingPackages_RejectsETagMd5Mismatch()
    {
        var handler = new StubHttpMessageHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(Encoding.UTF8.GetBytes("corrupted-stream"))
            };
            resp.Headers.ETag = new EntityTagHeaderValue("\"00000000000000000000000000000000\"");
            return resp;
        });

        using var httpClient = new HttpClient(handler);
        var archive = new LocalBookArchive(_tempRoot);
        await archive.UpsertCatalogPackagesAsync([
            new BookPackage
            {
                Id = "DELO-0x0042001D-000000",
                Family = DeviceFamily.Delo,
                Title = "Bad ETag Book",
                DeviceSizeBytes = 100
            }
        ]);

        var sync = new CatalogSyncService(httpClient, archive, maxRetries: 1);
        var summary = await sync.DownloadMissingPackagesAsync();

        Assert.Equal(0, summary.Downloaded);
        Assert.Equal(1, summary.Failed);
        Assert.Single(summary.Errors);
    }

    [Fact]
    public async Task DownloadMissingPackages_FailsFastOn403WhenNoCookieProvided()
    {
        var requestCount = 0;
        var handler = new StubHttpMessageHandler(_ =>
        {
            Interlocked.Increment(ref requestCount);
            return new HttpResponseMessage(HttpStatusCode.Forbidden);
        });

        using var httpClient = new HttpClient(handler);
        var archive = new LocalBookArchive(_tempRoot);
        await archive.UpsertCatalogPackagesAsync([
            new BookPackage { Id = "DELO-0x00420001-000000", Family = DeviceFamily.Delo, Title = "B1", DeviceSizeBytes = 100 },
            new BookPackage { Id = "DELO-0x00420002-000000", Family = DeviceFamily.Delo, Title = "B2", DeviceSizeBytes = 100 },
            new BookPackage { Id = "DELO-0x00420003-000000", Family = DeviceFamily.Delo, Title = "B3", DeviceSizeBytes = 100 }
        ]);

        var sync = new CatalogSyncService(httpClient, archive, maxRetries: 1);
        var summary = await sync.DownloadMissingPackagesAsync(maxConcurrency: 1);

        Assert.True(summary.AuthenticationRequired);
        Assert.Equal(0, summary.Downloaded);
        Assert.Equal(1, requestCount); // Stopped after the very first 403
    }

    [Fact]
    public async Task DownloadMissingPackages_RefreshesCookieOnceOn403AndSucceeds()
    {
        var lf3Bytes = Encoding.UTF8.GetBytes("decrypted-ready-lf3-after-cookie-refresh");
        var lf3Md5 = Convert.ToHexStringLower(MD5.HashData(lf3Bytes));
        var lf3Sha1 = Convert.ToHexStringLower(SHA1.HashData(lf3Bytes));

        var refreshCalls = 0;
        var seenCookies = new List<string?>();

        var handler = new StubHttpMessageHandler(req =>
        {
            var cookie = req.Headers.TryGetValues("Cookie", out var vals) ? vals.SingleOrDefault() : null;
            seenCookies.Add(cookie);

            if (cookie == "CloudFront-Policy=expired")
                return new HttpResponseMessage(HttpStatusCode.Forbidden);

            if (cookie == "CloudFront-Policy=fresh")
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(lf3Bytes) };
                resp.Headers.ETag = new EntityTagHeaderValue($"\"{lf3Md5}\"");
                return resp;
            }

            return new HttpResponseMessage(HttpStatusCode.Unauthorized);
        });

        using var httpClient = new HttpClient(handler);
        var archive = new LocalBookArchive(_tempRoot);
        await archive.UpsertCatalogPackagesAsync([
            new BookPackage
            {
                Id = "DELO-0x0042001D-000000",
                Family = DeviceFamily.Delo,
                Title = "Refreshed Book",
                DeviceSizeBytes = 100
            }
        ]);

        var sync = new CatalogSyncService(httpClient, archive, maxRetries: 1);
        var summary = await sync.DownloadMissingPackagesAsync(
            DeviceFamily.Delo,
            maxConcurrency: 1,
            cookieHeaderProvider: (forceRefresh, _) =>
            {
                if (forceRefresh)
                {
                    refreshCalls++;
                    return Task.FromResult<string?>("CloudFront-Policy=fresh");
                }

                return Task.FromResult<string?>("CloudFront-Policy=expired");
            });

        Assert.False(summary.AuthenticationRequired);
        Assert.Equal(1, summary.Downloaded);
        Assert.Equal(0, summary.Failed);
        Assert.Equal(1, refreshCalls);
        Assert.Equal(["CloudFront-Policy=expired", "CloudFront-Policy=fresh"], seenCookies);

        var downloadedBook = await archive.FindByIdAsync("DELO-0x0042001D-000000");
        Assert.NotNull(downloadedBook);
        Assert.Equal(lf3Sha1, downloadedBook.Sha1);
        Assert.True(File.Exists(downloadedBook.LocalFilePath));
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
