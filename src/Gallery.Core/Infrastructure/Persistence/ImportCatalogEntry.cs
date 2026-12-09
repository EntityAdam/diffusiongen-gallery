using System.Collections.Immutable;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence;

internal sealed record ImportCatalogEntry(ImageRecord Record, ImmutableArray<byte> EncryptedThumbnail)
{
    public ImportCatalogEntry(ImageRecord imageRecord, byte[] encryptedThumbnail)
        : this(imageRecord,  ImmutableArray.CreateRange(encryptedThumbnail)) { }
}

internal sealed record ImportCommitResult(ImmutableArray<string> ImportedIds, ImmutableArray<string> DuplicateIds);

internal sealed record CollectionImportEdit(ImageRecord Record, VisionAnalysis? Analysis, bool Existing);

internal sealed record CatalogImportSource(string Id, string SourcePath, string Sha256, long OriginalBytes,
    OriginalSourceDeletion? OriginalDeletion = null);
