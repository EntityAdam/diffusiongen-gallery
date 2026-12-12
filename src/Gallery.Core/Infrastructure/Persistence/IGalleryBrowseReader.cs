using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence;

internal enum InitialPageMode
{
    Active,
    Marked
}

/// <summary>Reads browse data using the caller's leased vault key.</summary>
internal interface IGalleryBrowseReader
{
    Task<long> CountRecordsAsync(byte[] key, CancellationToken cancellationToken = default);
    Task<List<ImageRecord>> ReadRecordsAsync(byte[] key, CancellationToken cancellationToken = default);
    Task<GalleryCatalog?> ReadInitialPageAsync(int pageSize, InitialPageMode mode, byte[] key, CancellationToken cancellationToken);
    Task<GalleryCatalog> ReadCatalogSnapshotAsync(byte[] key, CancellationToken cancellationToken);
    Task<List<ImageRecord>> ReadBrowseRecordsAsync(IEnumerable<string> ids, byte[] key, CancellationToken cancellationToken);
}
