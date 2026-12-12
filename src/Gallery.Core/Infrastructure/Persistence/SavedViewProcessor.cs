using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence;

internal static class SavedViewProcessor
{
    public static void Replace(List<SavedView> savedViews, string name, GalleryFilter galleryFilter)
    {
        Remove(savedViews, name);
        savedViews.Add(new SavedView(name, galleryFilter with { }));
    }

    public static void Remove(List<SavedView> savedViews, string name) =>
        savedViews.RemoveAll(savedView => savedView.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
}
