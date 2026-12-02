using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenLeapStartManager.Core.Abstractions;
using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Catalog;

/// <summary>
/// Offline-first local archive storing catalog metadata, cover PNGs, and .lf2/.lf3 book packages.
/// </summary>
public sealed class LocalBookArchive : IBookArchive
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Dictionary<string, BookPackage>? _cache;

    public string ArchiveRootPath { get; }
    public string IndexFilePath => Path.Combine(ArchiveRootPath, "index.json");
    public string CatalogsDirectory => Path.Combine(ArchiveRootPath, "catalogs");
    public string PackagesDirectory => Path.Combine(ArchiveRootPath, "packages");
    public string ImagesDirectory => Path.Combine(ArchiveRootPath, "images");

    public LocalBookArchive(string? archiveRootPath = null)
    {
        ArchiveRootPath = string.IsNullOrWhiteSpace(archiveRootPath)
            ? GetDefaultArchiveRootPath()
            : Path.GetFullPath(archiveRootPath);
    }

    public static string GetDefaultArchiveRootPath()
    {
        var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(baseDir))
            baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        return Path.Combine(baseDir, "OpenLeapStartManager", "Library");
    }

    public string GetPackageFilePath(DeviceFamily family, string packageId, string extension = ".lf3")
    {
        var normalizedExt = extension.StartsWith('.') ? extension : "." + extension;
        return Path.Combine(PackagesDirectory, family.ToPackagePrefix(), $"{packageId}{normalizedExt}");
    }

    public string GetCoverImageFilePath(string packageId) =>
        Path.Combine(ImagesDirectory, $"{packageId}.png");

    public string GetThumbnailImageFilePath(string packageId) =>
        Path.Combine(ImagesDirectory, $"{packageId}_sm.png");

    public string GetRawCatalogFilePath(DeviceFamily family, string locale) =>
        Path.Combine(CatalogsDirectory, $"{family.ToCatalogFileStem()}_{locale}.json");

    public async Task<IReadOnlyList<BookPackage>> GetCatalogAsync(
        DeviceFamily? family = null,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var map = await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            IEnumerable<BookPackage> query = map.Values;
            if (family.HasValue)
                query = query.Where(b => b.Family == family.Value);

            return query
                .OrderBy(b => b.Title, StringComparer.OrdinalIgnoreCase)
                .ThenBy(b => b.Id, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<BookPackage?> FindByIdAsync(string packageId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            return null;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var map = await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            return map.TryGetValue(packageId, out var pkg) ? pkg : null;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Merges catalog metadata entries into the local index while preserving any already-downloaded
    /// local package paths, hashes, and cover image paths.
    /// </summary>
    public async Task<int> UpsertCatalogPackagesAsync(
        IEnumerable<BookPackage> packages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(packages);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var map = await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            var upserted = 0;

            foreach (var incoming in packages)
            {
                if (map.TryGetValue(incoming.Id, out var existing))
                {
                    map[incoming.Id] = incoming with
                    {
                        SeriesKey = incoming.SeriesKey ?? existing.SeriesKey,
                        SeriesName = !string.IsNullOrWhiteSpace(incoming.SeriesName)
                            ? incoming.SeriesName
                            : existing.SeriesName,
                        Locales = incoming.Locales is { Count: > 0 }
                            ? incoming.Locales.Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                            : (existing.Locales ?? []),
                        CompressedSizeBytes = incoming.CompressedSizeBytes > 0
                            ? incoming.CompressedSizeBytes
                            : existing.CompressedSizeBytes,
                        Sha1 = !string.IsNullOrWhiteSpace(incoming.Sha1) ? incoming.Sha1 : existing.Sha1,
                        LocalFilePath = !string.IsNullOrWhiteSpace(incoming.LocalFilePath)
                            ? incoming.LocalFilePath
                            : existing.LocalFilePath,
                        CoverImagePath = !string.IsNullOrWhiteSpace(incoming.CoverImagePath)
                            ? incoming.CoverImagePath
                            : existing.CoverImagePath,
                        ThumbnailPath = !string.IsNullOrWhiteSpace(incoming.ThumbnailPath)
                            ? incoming.ThumbnailPath
                            : existing.ThumbnailPath
                    };
                }
                else
                {
                    map[incoming.Id] = incoming;
                }

                upserted++;
            }

            await SaveIndexAsync(map, cancellationToken).ConfigureAwait(false);
            return upserted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Records a locally stored .lf2/.lf3 package file for a catalog entry.
    /// </summary>
    public async Task RecordLocalPackageAsync(
        string packageId,
        string localFilePath,
        long compressedSizeBytes,
        string sha1,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var map = await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            if (!map.TryGetValue(packageId, out var existing))
                return;

            map[packageId] = existing with
            {
                LocalFilePath = Path.GetFullPath(localFilePath),
                CompressedSizeBytes = compressedSizeBytes,
                Sha1 = sha1.ToLowerInvariant()
            };

            await SaveIndexAsync(map, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Records locally cached cover and/or thumbnail PNG paths for a catalog entry.
    /// </summary>
    public async Task RecordCoverImagesAsync(
        string packageId,
        string? coverPath,
        string? thumbnailPath,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var map = await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            if (!map.TryGetValue(packageId, out var existing))
                return;

            map[packageId] = existing with
            {
                CoverImagePath = !string.IsNullOrWhiteSpace(coverPath)
                    ? Path.GetFullPath(coverPath)
                    : existing.CoverImagePath,
                ThumbnailPath = !string.IsNullOrWhiteSpace(thumbnailPath)
                    ? Path.GetFullPath(thumbnailPath)
                    : existing.ThumbnailPath
            };

            await SaveIndexAsync(map, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Imports existing cached .lf2/.lf3 files from LeapFrog Connect 2's LFC_Downloads\cache directory
    /// (&lt;urlMd5&gt;_&lt;fileSha1&gt;.lf3 / .lf2), verifying SHA-1 integrity and mapping them to catalog IDs.
    /// </summary>
    public async Task<int> ImportFromLeapFrogCacheAsync(
        string cacheDirectory,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(cacheDirectory) || !Directory.Exists(cacheDirectory))
            return 0;

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var map = await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            if (map.Count == 0)
                return 0;

            // Build lookup: MD5(UTF8(downloadUrl)) -> (BookPackage, extension)
            var urlMd5Lookup = new Dictionary<string, (BookPackage Package, string Extension)>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var pkg in map.Values)
            {
                if (!LeapFrogEndpoints.TryExtractHexBookId(pkg.Id, out _))
                    continue;

                foreach (var ext in new[] { ".lf3", ".lf2" })
                {
                    foreach (var useHttps in new[] { true, false })
                    {
                        var url = LeapFrogEndpoints.GetPackageDownloadUrl(pkg.Id, ext, useHttps);
                        var md5 = LeapFrogEndpoints.ComputeCacheUrlMd5(url);
                        urlMd5Lookup.TryAdd(md5, (pkg, ext));
                    }
                }
            }

            var importedCount = 0;
            var cacheFiles = Directory.EnumerateFiles(cacheDirectory, "*.lf?", SearchOption.TopDirectoryOnly);

            foreach (var sourcePath in cacheFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
                if (ext is not (".lf3" or ".lf2"))
                    continue;

                var stem = Path.GetFileNameWithoutExtension(sourcePath);
                var parts = stem.Split('_');
                if (parts.Length != 2)
                    continue;

                var urlMd5 = parts[0];
                var expectedSha1 = parts[1].ToLowerInvariant();

                if (!urlMd5Lookup.TryGetValue(urlMd5, out var match))
                    continue;

                var actualSha1 = await ComputeFileSha1Async(sourcePath, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(actualSha1, expectedSha1, StringComparison.OrdinalIgnoreCase))
                    continue;

                var destPath = GetPackageFilePath(match.Package.Family, match.Package.Id, ext);
                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

                if (!File.Exists(destPath))
                {
                    File.Copy(sourcePath, destPath, overwrite: false);
                }

                var fileInfo = new FileInfo(destPath);
                map[match.Package.Id] = match.Package with
                {
                    LocalFilePath = destPath,
                    CompressedSizeBytes = fileInfo.Length,
                    Sha1 = actualSha1
                };
                importedCount++;
            }

            if (importedCount > 0)
            {
                await SaveIndexAsync(map, cancellationToken).ConfigureAwait(false);
            }

            return importedCount;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static async Task<string> ComputeFileSha1Async(string filePath, CancellationToken cancellationToken = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);

        var hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private async Task<Dictionary<string, BookPackage>> EnsureLoadedAsync(CancellationToken cancellationToken)
    {
        if (_cache is not null)
            return _cache;

        var map = new Dictionary<string, BookPackage>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(IndexFilePath))
        {
            await using var stream = new FileStream(
                IndexFilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 16384,
                useAsync: true);

            var items = await JsonSerializer
                .DeserializeAsync<List<BookPackage>>(stream, SerializerOptions, cancellationToken)
                .ConfigureAwait(false);

            if (items is not null)
            {
                foreach (var item in items)
                {
                    map[item.Id] = ResolveStoredPaths(item);
                }
            }
        }

        _cache = map;
        return _cache;
    }

    private async Task SaveIndexAsync(
        Dictionary<string, BookPackage> map,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(ArchiveRootPath);

        var ordered = map.Values
            .OrderBy(b => b.Family)
            .ThenBy(b => b.Id, StringComparer.OrdinalIgnoreCase)
            .Select(MakePathsRelative)
            .ToList();

        var tempPath = IndexFilePath + ".tmp";
        await using (var stream = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 16384,
            useAsync: true))
        {
            await JsonSerializer.SerializeAsync(stream, ordered, SerializerOptions, cancellationToken)
                .ConfigureAwait(false);
        }

        File.Move(tempPath, IndexFilePath, overwrite: true);
    }

    private BookPackage MakePathsRelative(BookPackage pkg) => pkg with
    {
        LocalFilePath = ToRelativeIfUnderRoot(pkg.LocalFilePath),
        CoverImagePath = ToRelativeIfUnderRoot(pkg.CoverImagePath),
        ThumbnailPath = ToRelativeIfUnderRoot(pkg.ThumbnailPath)
    };

    /// <summary>
    /// Populates missing <see cref="BookPackage.Locales"/> and <see cref="BookPackage.SeriesName"/> entries
    /// from already-cached catalog JSON files on disk without re-downloading or overwriting local package paths.
    /// </summary>
    public async Task<int> HydrateMetadataFromCachedCatalogsAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var map = await EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
            if (map.Count == 0 || !Directory.Exists(CatalogsDirectory))
                return 0;

            var needsHydration = map.Values.Any(b =>
                b.Locales.Count == 0 ||
                (!string.IsNullOrWhiteSpace(b.SeriesKey) && string.IsNullOrWhiteSpace(b.SeriesName)));
            if (!needsHydration)
                return 0;

            var localesById = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var seriesById = new Dictionary<string, (string? Key, string? Name, bool IsEnglish)>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var catalogPath in Directory.EnumerateFiles(CatalogsDirectory, "*.json", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!CatalogMetadataHelper.TryParseCatalogFilename(Path.GetFileName(catalogPath), out var family, out var locale))
                    continue;

                var json = await File.ReadAllTextAsync(catalogPath, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(json))
                    continue;

                var isEnglish = locale.StartsWith("en_", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(locale, "en", StringComparison.OrdinalIgnoreCase);

                foreach (var parsed in CatalogJsonParser.Parse(json, family, locale))
                {
                    if (!localesById.TryGetValue(parsed.Id, out var set))
                    {
                        set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        localesById[parsed.Id] = set;
                    }
                    foreach (var l in parsed.Locales)
                        set.Add(l);

                    if (!string.IsNullOrWhiteSpace(parsed.SeriesKey) || !string.IsNullOrWhiteSpace(parsed.SeriesName))
                    {
                        if (!seriesById.TryGetValue(parsed.Id, out var existingSeries) ||
                            (!existingSeries.IsEnglish && isEnglish) ||
                            (string.IsNullOrWhiteSpace(existingSeries.Name) && !string.IsNullOrWhiteSpace(parsed.SeriesName)))
                        {
                            seriesById[parsed.Id] = (
                                parsed.SeriesKey ?? existingSeries.Key,
                                !string.IsNullOrWhiteSpace(parsed.SeriesName) ? parsed.SeriesName : existingSeries.Name,
                                existingSeries.IsEnglish || isEnglish);
                        }
                    }
                }
            }

            var updated = 0;
            foreach (var id in map.Keys.ToList())
            {
                var pkg = map[id];
                var nextSeriesKey = pkg.SeriesKey;
                var nextSeriesName = pkg.SeriesName;
                var nextLocales = pkg.Locales;
                var changed = false;

                if (localesById.TryGetValue(id, out var foundLocales) && foundLocales.Count > 0)
                {
                    var merged = pkg.Locales
                        .Concat(foundLocales)
                        .Select(CatalogMetadataHelper.NormalizeLocaleCode)
                        .Where(l => !string.IsNullOrWhiteSpace(l))
                        .Select(l => l!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .OrderBy(CatalogMetadataHelper.GetLocaleSortOrder)
                        .ThenBy(l => l, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (merged.Count != pkg.Locales.Count ||
                        !merged.SequenceEqual(pkg.Locales, StringComparer.OrdinalIgnoreCase))
                    {
                        nextLocales = merged;
                        changed = true;
                    }
                }

                if (seriesById.TryGetValue(id, out var foundSeries))
                {
                    if (string.IsNullOrWhiteSpace(nextSeriesKey) && !string.IsNullOrWhiteSpace(foundSeries.Key))
                    {
                        nextSeriesKey = foundSeries.Key;
                        changed = true;
                    }

                    if (string.IsNullOrWhiteSpace(nextSeriesName) && !string.IsNullOrWhiteSpace(foundSeries.Name))
                    {
                        nextSeriesName = foundSeries.Name;
                        changed = true;
                    }
                }

                if (changed)
                {
                    map[id] = pkg with
                    {
                        SeriesKey = nextSeriesKey,
                        SeriesName = nextSeriesName,
                        Locales = nextLocales
                    };
                    updated++;
                }
            }

            if (updated > 0)
            {
                await SaveIndexAsync(map, cancellationToken).ConfigureAwait(false);
            }

            return updated;
        }
        finally
        {
            _gate.Release();
        }
    }

    private BookPackage ResolveStoredPaths(BookPackage pkg) => pkg with
    {
        Locales = pkg.Locales ?? [],
        LocalFilePath = ToAbsoluteIfRelative(pkg.LocalFilePath),
        CoverImagePath = ToAbsoluteIfRelative(pkg.CoverImagePath),
        ThumbnailPath = ToAbsoluteIfRelative(pkg.ThumbnailPath)
    };

    private string? ToRelativeIfUnderRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var full = Path.GetFullPath(path);
        var rootWithSep = ArchiveRootPath.EndsWith(Path.DirectorySeparatorChar)
            ? ArchiveRootPath
            : ArchiveRootPath + Path.DirectorySeparatorChar;

        return full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)
            ? Path.GetRelativePath(ArchiveRootPath, full)
            : full;
    }

    private string? ToAbsoluteIfRelative(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        return Path.IsPathRooted(path)
            ? path
            : Path.GetFullPath(Path.Combine(ArchiveRootPath, path));
    }
}
