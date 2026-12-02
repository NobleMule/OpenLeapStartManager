using System.Net;
using System.Security.Cryptography;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Catalog;

public sealed record CatalogSyncProgress(
    int CompletedItems,
    int TotalItems,
    string CurrentItem,
    string Message);

public sealed record PackageDownloadProgress(
    int CompletedPackages,
    int TotalPackages,
    string PackageId,
    long CurrentBytesDownloaded,
    long? CurrentBytesTotal);

public sealed record BulkDownloadSummary(
    int TotalMissing,
    int Downloaded,
    int Skipped,
    int Failed,
    IReadOnlyList<string> Errors,
    bool AuthenticationRequired = false);

/// <summary>
/// Synchronizes LeapFrog DevManagement catalogs, cover PNGs, and .lf2/.lf3 book packages
/// into a <see cref="LocalBookArchive"/> with retries and hash/ETag verification.
/// </summary>
public sealed class CatalogSyncService
{
    private readonly HttpClient _httpClient;
    private readonly LocalBookArchive _archive;
    private readonly int _maxRetries;

    public CatalogSyncService(
        HttpClient httpClient,
        LocalBookArchive archive,
        int maxRetries = 3)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _archive = archive ?? throw new ArgumentNullException(nameof(archive));
        _maxRetries = Math.Max(1, maxRetries);
    }

    /// <summary>
    /// Downloads and merges catalog JSON files for the requested device families and locales.
    /// </summary>
    public async Task<int> SyncCatalogsAsync(
        IEnumerable<DeviceFamily>? families = null,
        IEnumerable<string>? locales = null,
        IProgress<CatalogSyncProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var targetFamilies = (families ?? [DeviceFamily.Delo, DeviceFamily.Holo, DeviceFamily.Hlo2, DeviceFamily.Lssb]).ToList();
        var targetLocales = (locales ?? LeapFrogEndpoints.DefaultLocales).ToList();

        var pairs = (from f in targetFamilies
                     from l in targetLocales
                     select (Family: f, Locale: l)).ToList();

        Directory.CreateDirectory(_archive.CatalogsDirectory);

        var allParsed = new Dictionary<string, BookPackage>(StringComparer.OrdinalIgnoreCase);
        var completed = 0;

        foreach (var (family, locale) in pairs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = LeapFrogEndpoints.GetCatalogUrl(family, locale);
            var label = $"{family.ToCatalogFileStem()}_{locale}.json";

            progress?.Report(new CatalogSyncProgress(completed, pairs.Count, label, $"Fetching {label}..."));

            var json = await FetchStringOrNullOnNotFoundAsync(url, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(json))
            {
                var rawPath = _archive.GetRawCatalogFilePath(family, locale);
                await File.WriteAllTextAsync(rawPath, json, cancellationToken).ConfigureAwait(false);

                foreach (var pkg in CatalogJsonParser.Parse(json, family, locale))
                {
                    // Prefer first locale's localized title/details (e.g. en_US), while merging all locales and series metadata.
                    if (allParsed.TryGetValue(pkg.Id, out var existing))
                    {
                        var mergedLocales = existing.Locales
                            .Concat(pkg.Locales)
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToList();
                        allParsed[pkg.Id] = existing with
                        {
                            SeriesKey = existing.SeriesKey ?? pkg.SeriesKey,
                            SeriesName = existing.SeriesName ?? pkg.SeriesName,
                            Locales = mergedLocales
                        };
                    }
                    else
                    {
                        allParsed[pkg.Id] = pkg;
                    }
                }
            }

            completed++;
            progress?.Report(new CatalogSyncProgress(completed, pairs.Count, label, $"Processed {label}"));
        }

        if (allParsed.Count > 0)
        {
            await _archive.UpsertCatalogPackagesAsync(allParsed.Values, cancellationToken).ConfigureAwait(false);
        }

        return allParsed.Count;
    }

    /// <summary>
    /// Downloads missing cover PNGs (&lt;id&gt;.png and &lt;id&gt;_sm.png) for books in the local archive.
    /// </summary>
    public async Task<int> DownloadMissingCoversAsync(
        DeviceFamily? family = null,
        int maxConcurrency = 6,
        IProgress<CatalogSyncProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var catalog = await _archive.GetCatalogAsync(family, cancellationToken).ConfigureAwait(false);
        var missing = catalog
            .Where(b =>
                string.IsNullOrWhiteSpace(b.CoverImagePath) || !File.Exists(b.CoverImagePath) ||
                string.IsNullOrWhiteSpace(b.ThumbnailPath) || !File.Exists(b.ThumbnailPath))
            .ToList();

        if (missing.Count == 0)
            return 0;

        Directory.CreateDirectory(_archive.ImagesDirectory);

        var downloadedCount = 0;
        var completed = 0;
        using var semaphore = new SemaphoreSlim(Math.Max(1, maxConcurrency));

        var tasks = missing.Select(async book =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string? coverPath = book.CoverImagePath;
                string? thumbPath = book.ThumbnailPath;
                var updated = false;

                if (string.IsNullOrWhiteSpace(coverPath) || !File.Exists(coverPath))
                {
                    var targetCover = _archive.GetCoverImageFilePath(book.Id);
                    if (await TryDownloadFileAsync(LeapFrogEndpoints.GetCoverImageUrl(book.Id), targetCover, cancellationToken).ConfigureAwait(false))
                    {
                        coverPath = targetCover;
                        updated = true;
                    }
                }

                if (string.IsNullOrWhiteSpace(thumbPath) || !File.Exists(thumbPath))
                {
                    var targetThumb = _archive.GetThumbnailImageFilePath(book.Id);
                    if (await TryDownloadFileAsync(LeapFrogEndpoints.GetThumbnailImageUrl(book.Id), targetThumb, cancellationToken).ConfigureAwait(false))
                    {
                        thumbPath = targetThumb;
                        updated = true;
                    }
                }

                if (updated)
                {
                    await _archive.RecordCoverImagesAsync(book.Id, coverPath, thumbPath, cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref downloadedCount);
                }

                var done = Interlocked.Increment(ref completed);
                progress?.Report(new CatalogSyncProgress(done, missing.Count, book.Id, $"Covers: {book.Title}"));
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return downloadedCount;
    }

    /// <summary>
    /// Downloads all missing .lf3 (falling back to .lf2) book packages with retry and SHA-1 / ETag verification.
    /// Supply <paramref name="cookieHeader"/> or <paramref name="cookieHeaderProvider"/> when downloading
    /// from LeapFrog's authenticated CloudFront distribution.
    /// </summary>
    public async Task<BulkDownloadSummary> DownloadMissingPackagesAsync(
        DeviceFamily? family = null,
        int maxConcurrency = 3,
        IProgress<PackageDownloadProgress>? progress = null,
        string? cookieHeader = null,
        CancellationToken cancellationToken = default,
        Func<bool, CancellationToken, Task<string?>>? cookieHeaderProvider = null)
    {
        var catalog = await _archive.GetCatalogAsync(family, cancellationToken).ConfigureAwait(false);
        var missing = catalog
            .Where(b => string.IsNullOrWhiteSpace(b.LocalFilePath) || !File.Exists(b.LocalFilePath))
            .ToList();

        if (missing.Count == 0)
            return new BulkDownloadSummary(0, 0, catalog.Count, 0, []);

        var downloaded = 0;
        var failed = 0;
        var completed = 0;
        var consecutiveForbidden = 0;
        var authRequired = false;
        var errors = new List<string>();
        var errorLock = new object();

        using var authAbortCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var semaphore = new SemaphoreSlim(Math.Max(1, maxConcurrency));

        var tasks = missing.Select(async book =>
        {
            try
            {
                await semaphore.WaitAsync(authAbortCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (authRequired && !cancellationToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                var success = false;
                var sawForbidden = false;
                var refreshedThisBook = false;
                var hasAuthContext = cookieHeaderProvider is not null || !string.IsNullOrWhiteSpace(cookieHeader);
                string? lastError = null;

                void ReportBytes(long bytesDone, long? bytesTotal) =>
                    progress?.Report(new PackageDownloadProgress(
                        Volatile.Read(ref completed),
                        missing.Count,
                        book.Id,
                        bytesDone,
                        bytesTotal));

                foreach (var ext in new[] { ".lf3", ".lf2" })
                {
                    var url = LeapFrogEndpoints.GetPackageDownloadUrl(book.Id, ext);
                    var destPath = _archive.GetPackageFilePath(book.Family, book.Id, ext);

                    string? activeCookie;
                    try
                    {
                        activeCookie = cookieHeaderProvider is not null
                            ? await cookieHeaderProvider(false, authAbortCts.Token).ConfigureAwait(false)
                            : cookieHeader;
                    }
                    catch (LeapFrogAuthenticationException ex)
                    {
                        lastError = ex.Message;
                        sawForbidden = true;
                        authRequired = true;
                        await authAbortCts.CancelAsync().ConfigureAwait(false);
                        break;
                    }

                    hasAuthContext = cookieHeaderProvider is not null || !string.IsNullOrWhiteSpace(activeCookie);

                    var (ok, notFound, forbidden, sha1, length, error) = await TryDownloadVerifiedPackageAsync(
                        book.Id,
                        url,
                        destPath,
                        book.Sha1,
                        activeCookie,
                        ReportBytes,
                        authAbortCts.Token).ConfigureAwait(false);

                    if (forbidden && cookieHeaderProvider is not null && !refreshedThisBook)
                    {
                        refreshedThisBook = true;
                        string? refreshedCookie;
                        try
                        {
                            refreshedCookie = await cookieHeaderProvider(true, authAbortCts.Token).ConfigureAwait(false);
                        }
                        catch (LeapFrogAuthenticationException ex)
                        {
                            lastError = ex.Message;
                            sawForbidden = true;
                            authRequired = true;
                            await authAbortCts.CancelAsync().ConfigureAwait(false);
                            break;
                        }

                        if (!string.IsNullOrWhiteSpace(refreshedCookie))
                        {
                            (ok, notFound, forbidden, sha1, length, error) = await TryDownloadVerifiedPackageAsync(
                                book.Id,
                                url,
                                destPath,
                                book.Sha1,
                                refreshedCookie,
                                ReportBytes,
                                authAbortCts.Token).ConfigureAwait(false);
                        }
                    }

                    if (ok)
                    {
                        await _archive.RecordLocalPackageAsync(book.Id, destPath, length, sha1, cancellationToken).ConfigureAwait(false);
                        Interlocked.Exchange(ref consecutiveForbidden, 0);
                        Interlocked.Increment(ref downloaded);
                        success = true;
                        break;
                    }

                    lastError = error;
                    if (forbidden)
                    {
                        sawForbidden = true;
                        // If no auth context was provided, fail fast on 403 rather than hammering the server
                        if (!hasAuthContext)
                            break;
                    }

                    if (!notFound && !forbidden)
                        break;
                }

                if (!success)
                {
                    Interlocked.Increment(ref failed);
                    lock (errorLock)
                    {
                        errors.Add($"{book.Id}: {lastError ?? "Download failed"}");
                    }

                    if (sawForbidden)
                    {
                        var streak = Interlocked.Increment(ref consecutiveForbidden);
                        var threshold = hasAuthContext ? 5 : 1;
                        if (streak >= threshold)
                        {
                            authRequired = true;
                            await authAbortCts.CancelAsync().ConfigureAwait(false);
                        }
                    }
                }

                var done = Interlocked.Increment(ref completed);
                progress?.Report(new PackageDownloadProgress(done, missing.Count, book.Id, 0, null));
            }
            catch (OperationCanceledException) when (authRequired && !cancellationToken.IsCancellationRequested)
            {
                // Aborted cleanly after detecting CloudFront 403 authentication requirement.
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);

        return new BulkDownloadSummary(
            TotalMissing: missing.Count,
            Downloaded: downloaded,
            Skipped: catalog.Count - missing.Count,
            Failed: failed,
            Errors: errors,
            AuthenticationRequired: authRequired);
    }

    private async Task<(bool Ok, bool NotFound, bool Forbidden, string Sha1, long Length, string? Error)> TryDownloadVerifiedPackageAsync(
        string packageId,
        string url,
        string destPath,
        string? expectedSha1,
        string? cookieHeader,
        Action<long, long?> onBytes,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        var partPath = destPath + ".part";
        string? lastError = null;

        for (var attempt = 1; attempt <= _maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (!string.IsNullOrWhiteSpace(cookieHeader))
                    request.Headers.TryAddWithoutValidation("Cookie", cookieHeader.Trim());

                using var response = await _httpClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotFound)
                    return (false, true, false, string.Empty, 0L, "HTTP 404 (NotFound)");

                if (response.StatusCode == HttpStatusCode.Forbidden)
                    return (false, false, true, string.Empty, 0L, "HTTP 403 (Forbidden — LeapFrog session cookies required)");

                response.EnsureSuccessStatusCode();

                var contentLength = response.Content.Headers.ContentLength;
                var etagMd5 = TryExtractMd5FromETag(response.Headers.ETag?.Tag);

                using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
                using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);

                long totalRead = 0;
                await using (var remoteStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var fileStream = new FileStream(
                    partPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true))
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        sha1.AppendData(buffer, 0, read);
                        md5.AppendData(buffer, 0, read);
                        totalRead += read;
                        onBytes(totalRead, contentLength);
                    }
                }

                var actualSha1 = Convert.ToHexStringLower(sha1.GetHashAndReset());
                var actualMd5 = Convert.ToHexStringLower(md5.GetHashAndReset());

                if (!string.IsNullOrWhiteSpace(expectedSha1) &&
                    !string.Equals(actualSha1, expectedSha1, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(partPath);
                    lastError = $"SHA-1 mismatch (expected {expectedSha1}, got {actualSha1})";
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(etagMd5) &&
                    !string.Equals(actualMd5, etagMd5, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(partPath);
                    lastError = $"ETag MD5 mismatch (expected {etagMd5}, got {actualMd5})";
                    continue;
                }

                File.Move(partPath, destPath, overwrite: true);
                return (true, false, false, actualSha1, totalRead, null);
            }
            catch (OperationCanceledException)
            {
                TryDelete(partPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDelete(partPath);
                lastError = ex.Message;

                if (attempt < _maxRetries)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(300 * attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return (false, false, false, string.Empty, 0L, lastError ?? $"Failed to download {packageId}");
    }

    private async Task<string?> FetchStringOrNullOnNotFoundAsync(string url, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= _maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                    return null;

                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch when (attempt < _maxRetries)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }

        return null;
    }

    private async Task<bool> TryDownloadFileAsync(string url, string destPath, CancellationToken cancellationToken)
    {
        var partPath = destPath + ".part";
        for (var attempt = 1; attempt <= _maxRetries; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await _httpClient
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);

                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
                    return false;

                response.EnsureSuccessStatusCode();

                await using (var remote = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var local = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 32768, useAsync: true))
                {
                    await remote.CopyToAsync(local, cancellationToken).ConfigureAwait(false);
                }

                File.Move(partPath, destPath, overwrite: true);
                return true;
            }
            catch (OperationCanceledException)
            {
                TryDelete(partPath);
                throw;
            }
            catch
            {
                TryDelete(partPath);
                if (attempt < _maxRetries)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        return false;
    }

    internal static string? TryExtractMd5FromETag(string? rawETag)
    {
        if (string.IsNullOrWhiteSpace(rawETag))
            return null;

        var trimmed = rawETag.Trim();
        if (trimmed.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[2..].Trim();

        trimmed = trimmed.Trim('"');
        if (trimmed.Length != 32)
            return null;

        foreach (var ch in trimmed)
        {
            if (!Uri.IsHexDigit(ch))
                return null;
        }

        return trimmed.ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
