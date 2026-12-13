using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Web.Components.Features.Collections;

// Paging slices this projection without invalidating the filtered and sorted snapshot.
internal sealed class CollectionMediaProjection(IGalleryCatalog gallery)
{
    private CollectionBrowsingIndex? index;
    private IReadOnlyList<ImageRecord>? indexedImages;
    private CollectionCatalog? indexedCatalog;
    private bool indexedTrash;
    private (CollectionLocation Location, string Query, string Sort, int Rating, bool Favorites, bool Choosing)? view;
    private IReadOnlyList<ImageRecord> media = [];

    internal CollectionBrowsingIndex GetIndex(CollectionCatalog catalog, IReadOnlyList<ImageRecord> images, bool includeTrash)
    {
        if (index is null || !ReferenceEquals(indexedImages, images)
            || !ReferenceEquals(indexedCatalog, catalog) || indexedTrash != includeTrash)
        {
            index = CollectionBrowsingIndex.Create(catalog, images, includeTrash);
            indexedImages = images;
            indexedCatalog = catalog;
            indexedTrash = includeTrash;
            view = null;
        }
        return index;
    }

    internal IReadOnlyList<ImageRecord> GetMedia(CollectionCatalog catalog, IReadOnlyList<ImageRecord> images,
        CollectionLocation location, string query = "", string sort = "sequence", int minRating = 0,
        bool favoritesOnly = false, bool choosingMedia = false, bool includeTrash = false)
    {
        var snapshot = GetIndex(catalog, images, includeTrash);
        var requested = (location, query, sort, minRating, favoritesOnly, choosingMedia);
        if (view == requested) return media;

        // Container pages only need counts.
        if (!snapshot.ShowsMedia(location, choosingMedia)) media = [];
        else
        {
            var filtered = gallery.Filter(snapshot.ScopedMedia(location, choosingMedia), new GalleryFilter
            {
                Search = query, MinRating = minRating, IncludesFavoritesOnly = favoritesOnly,
                Deletion = includeTrash ? GalleryFilter.AnyValue : "active"
            });
            media = (sort == "name" ? filtered.OrderBy(image => image.Name)
                : sort == "sequence" ? filtered.OrderBy(image => image.SetOrder).ThenBy(image => image.Id)
                : filtered.OrderByDescending(image => image.ImportedAt)).ToArray();
        }
        view = requested;
        return media;
    }
}
