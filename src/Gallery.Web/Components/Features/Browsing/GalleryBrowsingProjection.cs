using System.Collections.Immutable;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Web.Components.Features.Browsing;

public sealed record CollectionGroup(string Name, ImmutableArray<ImageRecord> Images);

internal sealed record GalleryBrowsingProjection
{
    public GalleryBrowsingProjection(ImmutableArray<ImageRecord> imageRecords,
        ImmutableDictionary<string, PromptGroup> promptGroupsByImageId,
        ImmutableDictionary<string, DiffusionModelGroup> diffusionModelGroupsByImageId,
        ImmutableDictionary<string, CollectionGroup> collectionGroupsByImageId)
    {
        // Box once so repeated interface reads retain the snapshot's identity.
        Images = imageRecords;
        PromptGroupsByImageId = promptGroupsByImageId;
        DiffusionModelGroupsByImageId = diffusionModelGroupsByImageId;
        CollectionGroupsByImageId = collectionGroupsByImageId;
    }

    public IReadOnlyList<ImageRecord> Images { get; }
    public ImmutableDictionary<string, PromptGroup> PromptGroupsByImageId { get; }
    public ImmutableDictionary<string, DiffusionModelGroup> DiffusionModelGroupsByImageId { get; }
    public ImmutableDictionary<string, CollectionGroup> CollectionGroupsByImageId { get; }

    internal static GalleryBrowsingProjection Empty { get; } =
        new(ImmutableArray<ImageRecord>.Empty, ImmutableDictionary<string, PromptGroup>.Empty,
            ImmutableDictionary<string, DiffusionModelGroup>.Empty, ImmutableDictionary<string, CollectionGroup>.Empty);
}

internal static class GalleryBrowsingProjector
{
    private const string PromptGrouping = "prompt";
    private const string ModelGrouping = "model";
    internal const string CollectionGrouping = "collection";

    public static GalleryBrowsingProjection Create(IGalleryCatalog galleryService,
        IReadOnlyList<ImageRecord> sourceImages, GalleryFilter galleryFilter, string grouping,
        IReadOnlySet<string>? awaitingApprovalIds = null, GalleryBrowsingProjection? previousReviewProjection = null,
        CollectionCatalog? collections = null)
    {
        var filteredImages = galleryService.Filter(sourceImages, galleryFilter, awaitingApprovalIds);
        var promptGroups = grouping == PromptGrouping
            ? GroupByPrompt(galleryService, filteredImages, previousReviewProjection) : [];
        var diffusionModelGroups = grouping == ModelGrouping ? galleryService.GroupByDiffusionModel(filteredImages) : [];
        var collectionGroups = grouping == CollectionGrouping ? GroupByCollection(filteredImages, collections ?? CollectionCatalog.Empty) : [];
        var images = SelectImages(grouping, filteredImages, promptGroups, diffusionModelGroups, collectionGroups);
        var promptGroupsByImageId = IndexPromptGroupsByImageId(promptGroups);
        var diffusionModelGroupsByImageId = IndexDiffusionModelGroupsByImageId(diffusionModelGroups);
        var collectionGroupsByImageId = collectionGroups
            .SelectMany(group => group.Images.Select(image => (image.Id, Group: group)))
            .ToImmutableDictionary(item => item.Id, item => item.Group);
        return new(images, promptGroupsByImageId, diffusionModelGroupsByImageId, collectionGroupsByImageId);
    }

    private static List<CollectionGroup> GroupByCollection(IReadOnlyList<ImageRecord> images, CollectionCatalog catalog)
    {
        var collectionsById = catalog.Collections.ToDictionary(collection => collection.Id);
        var collectionsBySetId = catalog.Sets.ToDictionary(set => set.Id, set => collectionsById.GetValueOrDefault(set.CollectionId));
        return images.GroupBy(image => image.SetId is { } setId ? collectionsBySetId.GetValueOrDefault(setId) : null)
            .OrderBy(group => group.Key is null)
            .ThenBy(group => group.Key?.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new CollectionGroup(group.Key?.Name ?? "Unorganized", group.ToImmutableArray()))
            .ToList();
    }

    private static List<PromptGroup> GroupByPrompt(IGalleryCatalog galleryService, IReadOnlyList<ImageRecord> filteredImages,
        GalleryBrowsingProjection? previousReviewProjection)
    {
        if (previousReviewProjection is null) return galleryService.GroupByPrompt(filteredImages);

        // Preserve the order of visible shared prompts while their pending items are reviewed or removed.
        var previousSharedPrompts = previousReviewProjection.Images
            .Select(image => previousReviewProjection.PromptGroupsByImageId[image.Id])
            .Where(group => group.Kind == PromptGroup.Shared)
            .DistinctBy(group => group.Prompt, StringComparer.Ordinal)
            .Select(group => group.Prompt)
            .ToArray();
        var previousPrompts = previousSharedPrompts.ToHashSet(StringComparer.Ordinal);
        var imagesByPrompt = filteredImages.ToLookup(image => image.Prompt, StringComparer.Ordinal);
        var groups = previousSharedPrompts.Where(imagesByPrompt.Contains)
            .Select(prompt => new PromptGroup(PromptGroup.Shared, prompt, imagesByPrompt[prompt].ToImmutableArray()))
            .ToList();
        groups.AddRange(galleryService.GroupByPrompt(filteredImages.Where(image => !previousPrompts.Contains(image.Prompt))));
        return groups;
    }

    private static ImmutableArray<ImageRecord> SelectImages(string grouping, IReadOnlyList<ImageRecord> filteredImages,
        IReadOnlyList<PromptGroup> promptGroups, IReadOnlyList<DiffusionModelGroup> diffusionModelGroups,
        IReadOnlyList<CollectionGroup> collectionGroups) =>
        grouping switch
        {
            PromptGrouping => promptGroups.SelectMany(promptGroup => promptGroup.Images).ToImmutableArray(),
            ModelGrouping => diffusionModelGroups.SelectMany(diffusionModelGroup => diffusionModelGroup.Images).ToImmutableArray(),
            CollectionGrouping => collectionGroups.SelectMany(group => group.Images).ToImmutableArray(),
            _ => filteredImages.ToImmutableArray()
        };

    private static ImmutableDictionary<string, PromptGroup> IndexPromptGroupsByImageId(IEnumerable<PromptGroup> promptGroups) =>
        promptGroups
            .SelectMany(promptGroup => promptGroup.Images.Select(imageRecord => (imageRecord.Id, Group: promptGroup)))
            .ToImmutableDictionary(item => item.Id, item => item.Group);

    private static ImmutableDictionary<string, DiffusionModelGroup> IndexDiffusionModelGroupsByImageId(
        IEnumerable<DiffusionModelGroup> diffusionModelGroups) =>
        diffusionModelGroups
            .SelectMany(diffusionModelGroup => diffusionModelGroup.Images.Select(imageRecord => (imageRecord.Id, Group: diffusionModelGroup)))
            .ToImmutableDictionary(item => item.Id, item => item.Group);
}
