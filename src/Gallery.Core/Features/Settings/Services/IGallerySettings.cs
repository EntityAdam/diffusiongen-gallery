using Gallery.Core.Models;

namespace Gallery.Core.Services;

public interface IGallerySettings
{
    Task<UiPreferences> LoadPreferencesAsync();
    Task SavePreferencesAsync(UiPreferences uiPreferences);
    Task<IngestionOptions> LoadIngestionOptionsAsync();
    Task SaveIngestionOptionsAsync(IngestionOptions ingestionOptions);
    Task<MediaStorageOptions> LoadMediaStorageOptionsAsync();
    Task SaveMediaStorageOptionsAsync(MediaStorageOptions mediaStorageOptions);
    Task<List<SavedView>> LoadViewsAsync();
    Task SaveViewAsync(string name, GalleryFilter galleryFilter);
    Task DeleteViewAsync(string name);
}
