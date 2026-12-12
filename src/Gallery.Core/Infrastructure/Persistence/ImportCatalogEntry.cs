using System.Collections.Immutable;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence;

internal sealed record ImportCatalogEntry(ImageRecord ImageRecord, ImmutableArray<byte> EncryptedThumbnail)
{
    public ImportCatalogEntry(ImageRecord imageRecord, byte[] encryptedThumbnail)
        : this(imageRecord,  ImmutableArray.CreateRange(encryptedThumbnail)) { }
}

internal sealed record ImportCommitResult(ImmutableArray<string> ImportedIds, ImmutableArray<string> DuplicateIds);

internal sealed record CollectionImportEdit(ImageRecord ImageRecord, VisionAnalysis? VisionAnalysis, bool ImageRecordExists);

internal sealed record CatalogImportSource(string Id, string SourcePath, string Sha256, long OriginalBytes,
    OriginalSourceDeletion? OriginalSourceDeletion = null);
