using System.Collections.Immutable;

namespace Gallery.Core.Models;

public enum CollectionImportMode
{
    MediaOnly,
    KeepSourceData
}

public sealed record CollectionImportSource(string Directory, string Name,
    IReadOnlyList<CollectionDefinition> Collections, CollectionImportPending? Pending);
public sealed record CollectionImportPending(string Directory, string CollectionName, CollectionImportMode Mode, bool DestinationCommitted);
public sealed record CollectionImportPreview(string CollectionName, int NewMedia, int Duplicates, bool DestinationCommitted,
    string Version);
public sealed record CollectionImportProgress(int VerifiedMedia, int TotalMedia);
public sealed record CollectionImportResult(int NewMedia, int Duplicates, bool SourceConsumed, string? Warning);

internal sealed record CollectionImportReceipt(string TargetDirectory, string SourceDirectory, string SourceIdentity, string CollectionId,
    string CollectionName, CollectionImportMode Mode, string SourceVersion,
    ImmutableArray<CollectionImportCounterpart> Counterparts, bool DestinationCommitted)
{
    public const string SettingId = "collection-import";
    public const string Purpose = "collection-import:v1";
}

internal sealed record CollectionImportCounterpart(string SourceId, string TargetId, string ContentHash, string? NewPath)
{
    public string? StagingPath => NewPath is null ? null : NewPath + ".collection-import";
}
