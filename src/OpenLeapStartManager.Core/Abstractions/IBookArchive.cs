using OpenLeapStartManager.Core.Models;

namespace OpenLeapStartManager.Core.Abstractions;

/// <summary>
/// Local offline-first book package (.lf2/.lf3), catalog metadata, and cover image archive.
/// </summary>
public interface IBookArchive
{
    string ArchiveRootPath { get; }

    Task<IReadOnlyList<BookPackage>> GetCatalogAsync(
        DeviceFamily? family = null,
        CancellationToken cancellationToken = default);

    Task<BookPackage?> FindByIdAsync(string packageId, CancellationToken cancellationToken = default);

    Task<int> ImportFromLeapFrogCacheAsync(string cacheDirectory, CancellationToken cancellationToken = default);
}
