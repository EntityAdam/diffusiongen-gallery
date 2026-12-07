using Gallery.Core.Models;

namespace Gallery.Core.Features.Media.Removal.Managers.Validators;

internal static class RemovalRules
{
    public static bool CanRemove(ImageRecord imageRecord) => imageRecord.IsMarkedForDeletion;
}
