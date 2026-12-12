using Gallery.Core.Features.Tags;
using Gallery.Core.Features.Tags.CatalogStores;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Tags.CatalogProjectors;

internal static class TagCatalogProjector
{
    internal static (TagCatalog Catalog, IReadOnlyList<TagDefinition> Definitions) Project(
        TagCatalog tagCatalog, IReadOnlyList<ImageRecord> imageRecords)
    {
        var reconciledTagNames = TagCatalogStore.ReconcileNames(tagCatalog, imageRecords);
        var mediaCountsByTagName = imageRecords.SelectMany(image => TagCatalogStore.TagsOf(image).Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(tagOccurrences => tagOccurrences.Key, group => group.Count(), StringComparer.OrdinalIgnoreCase);
        return (new(reconciledTagNames), reconciledTagNames.Select(name => new TagDefinition(name, mediaCountsByTagName.GetValueOrDefault(name))).ToArray());
    }
}
