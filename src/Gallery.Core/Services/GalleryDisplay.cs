using Gallery.Core.Features.Formatters;
using Gallery.Core.Models;

namespace Gallery.Core.Services;

public static class GalleryDisplay
{
    public static string FormatModelFilename(string model) => GalleryDisplayFormatter.FormatModelFilename(model);

    public static string FormatDuration(ImageRecord imageRecord) => GalleryDisplayFormatter.FormatDuration(imageRecord);

    public static string FormatBytes(long bytes) => GalleryDisplayFormatter.FormatBytes(bytes);

    public static string FormatOriginalDeletion(OriginalSourceDeletion originalSourceDeletion)
    {
        var operation = originalSourceDeletion.Method == OriginalSourceDeletionMethod.Ingestion ? "ingestion" : "Originals cleanup";
        return originalSourceDeletion.DeletedAt is { } deletedAt
            ? $"Deleted during {operation} · {deletedAt.ToLocalTime():g}"
            : $"Deletion during {operation} is unconfirmed";
    }
}
