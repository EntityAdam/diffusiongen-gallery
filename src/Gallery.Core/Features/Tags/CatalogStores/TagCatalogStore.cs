using System.Collections.Immutable;
using Gallery.Core.Features.Tags.TagNameValidators;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Tags.CatalogStores;

internal static class TagCatalogStore
{
    public static string[] TagsOf(ImageRecord imageRecord) => imageRecord.Tags.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    public static ImmutableArray<string> NormalizeTagNames(IEnumerable<string> tags) => tags.Where(tag => !string.IsNullOrWhiteSpace(tag))
        .Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToImmutableArray();
    public static ImmutableArray<string> ReconcileNames(TagCatalog tagCatalog, IEnumerable<ImageRecord> imageRecords) =>
        NormalizeTagNames(tagCatalog.Names.Concat(imageRecords.SelectMany(TagsOf)));

    public static TagCatalog MergeEditedTags(TagCatalog tagCatalog, ImageRecord imageRecordForTagRetention, ImageRecord imageRecordToCommit)
    {
        var previousTagNames = TagsOf(imageRecordForTagRetention);
        var updatedTagNames = TagsOf(imageRecordToCommit);
        var alreadyStoredNames = tagCatalog.Names.Concat(previousTagNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var tagName in updatedTagNames.Where(tagName => !alreadyStoredNames.Contains(tagName)))
            TagNameValidator.ValidateTagName(tagName);
        return new(NormalizeTagNames(tagCatalog.Names.Concat(previousTagNames).Concat(updatedTagNames)));
    }

    private static bool HasInitializedNames(TagCatalog tagCatalog) => !tagCatalog.Names.IsDefault;

    public static async Task<(TagCatalog Catalog, bool IsInitialized)> ReadSnapshotAsync(
        IGalleryStore galleryStore, byte[] key, IReadOnlyList<ImageRecord>? imageRecords = null)
    {
        var catalog = await galleryStore.ReadSettingsAsync<TagCatalog>(TagCatalog.SettingId, TagCatalog.SettingPurpose, key);
        if (catalog is { } saved && HasInitializedNames(saved)) return (saved, true);
        catalog = new(NormalizeTagNames((imageRecords ?? await galleryStore.ReadRecordsAsync(key)).SelectMany(TagsOf)));
        return (catalog, false);
    }

    public static async Task<TagCatalog> ReadAsync(IGalleryStore galleryStore, byte[] key, IReadOnlyList<ImageRecord>? imageRecords = null)
    {
        var (catalog, isTagCatalogInitialized) = await ReadSnapshotAsync(galleryStore, key, imageRecords);
        if (!isTagCatalogInitialized) await galleryStore.CommitTagCatalogAsync([], catalog, null, key);
        return catalog;
    }

    public static async Task<IReadOnlyList<string>> LoadTagNamesAsync(IGalleryStore galleryStore, byte[] key)
    {
        await galleryStore.Gate.WaitAsync();
        try { return (await ReadAsync(galleryStore, key)).Names; }
        finally { galleryStore.Gate.Release(); }
    }
}
