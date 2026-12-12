using Gallery.Core.Features.Media.Removal.Managers;
using Gallery.Core.Features.Media.Movement.Managers;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Core.Features.Media;

internal sealed class GalleryMediaMaintenance(RemovalManager removalManager, StoredMediaMover storedMediaMover) : IGalleryMediaMaintenance
{
    public Task MoveAsync(string id, string folder, string name) => storedMediaMover.MoveAsync(id, folder, name);

    public Task<List<RemovalItem>> PrepareRemovalAsync(IEnumerable<string> mediaIds) =>
        removalManager.PrepareRemovalAsync(mediaIds);

    public Task RemoveAsync(IReadOnlyList<RemovalItem> removalItems,
        Action<RemovalResult>? reportRemoval = null) =>
        removalManager.RemoveAsync(removalItems, reportRemoval);
}
