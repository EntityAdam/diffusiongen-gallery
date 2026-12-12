using System.Collections.Immutable;

namespace Gallery.Core.Models;

public sealed record CollectionDefinition(string Id, string Name, DateTimeOffset UpdatedAt);
public sealed record MediaSet(string Id, string CollectionId, string Name, int Order);
public sealed record CollectionCatalog(ImmutableArray<CollectionDefinition> Collections, ImmutableArray<MediaSet> Sets, long Revision = 0)
{
    public const string SettingId = "collection-hierarchy";
    public const string SettingPurpose = "collection-hierarchy:v1";
    public static CollectionCatalog Empty { get; } = new([], []);
    public string PathOf(ImageRecord imageRecord)
    {
        var mediaSet = Sets.FirstOrDefault(item => item.Id == imageRecord.SetId);
        if (mediaSet is null) return "Unorganized";

        var collections = Collections.Where(collectionDefinition => collectionDefinition.Id == mediaSet.CollectionId).Take(2).ToArray();
        if (collections.Length != 1)
            throw new InvalidOperationException(
                $"Set '{mediaSet.Id}' expected exactly one parent collection with ID '{mediaSet.CollectionId}', but found {(collections.Length == 0 ? "no matches" : "multiple matches")}.");
        return $"{collections[0].Name} / {mediaSet.Name}";
    }
}

// Undo contains only organization data. Fresh notes, tags and ratings are preserved when it is applied.
public sealed record MediaPlacement(string Id, string? SetId, long Order, ImmutableArray<string> Collections, ImmutableArray<string> LegacyCollections);
public sealed record CollectionUndo(
    CollectionCatalog collectionCatalog, long ExpectedRevision, ImmutableArray<MediaPlacement> BeforeMediaPlacements,
    ImmutableArray<MediaPlacement> AfterMediaPlacements, string? RenamedCollectionId = null)
{
    internal object? ResourceIdentity { get; init; }
    internal ImmutableArray<SavedViewCollectionChange>? RenamedViewChanges { get; init; }
}

internal sealed record SavedViewCollectionChange(string Name, string BeforeCollection, string AfterCollection);
public sealed record CollectionMutation(CollectionCatalog UpdatedCatalog, CollectionUndo UndoState)
{
    public ImmutableArray<ImageRecord> ChangedRecords { get; init; } = [];
}

public sealed record CollectionSplitProgress(int CopiedMedia, int TotalMedia);
public sealed record CollectionSplitResult(string Directory, string RecoveryPhrase, int MediaCount,
    bool RemovedFromSource, string? Warning);
