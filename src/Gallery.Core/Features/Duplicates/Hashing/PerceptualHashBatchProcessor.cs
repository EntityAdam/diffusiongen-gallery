using System.Security.Cryptography;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using SixLabors.ImageSharp;

namespace Gallery.Core.Features.Duplicates.Hashing;

internal static class PerceptualHashBatchProcessor
{
    // The caller owns every thumbnail; all parallel readers finish before this task returns or throws.
    public static Task<Dictionary<string, PerceptualHash>> ComputeAsync(
        IReadOnlyList<(ImageRecord ImageRecord, ImageThumbnail ImageThumbnail)> imageRecordsWithThumbnails) => Task.Run(() =>
    {
        var computedHashes = ComputeHashesInParallel(imageRecordsWithThumbnails);
        return IndexHashesByImageId(imageRecordsWithThumbnails, computedHashes);
    });

    private static PerceptualHash[] ComputeHashesInParallel(
        IReadOnlyList<(ImageRecord ImageRecord, ImageThumbnail ImageThumbnail)> imageRecordsWithThumbnails)
    {
        var computedHashes = new PerceptualHash[imageRecordsWithThumbnails.Count];
        Parallel.For(0, imageRecordsWithThumbnails.Count, index =>
        {
            ImageRecord imageRecord;
            ImageThumbnail imageThumbnail;
            (imageRecord, imageThumbnail) = imageRecordsWithThumbnails[index];
            try
            {
                computedHashes[index] = new(imageRecord.ContentSha256,
                    PerceptualImageHasher.DifferenceHash(imageThumbnail.Content.Span));
            }
            catch (Exception exception) when (exception is CryptographicException or ImageFormatException or UnknownImageFormatException)
            {
                throw new InvalidOperationException($"Could not compute a perceptual hash for media item '{imageRecord.Id}'.", exception);
            }
        });
        return computedHashes;
    }

    private static Dictionary<string, PerceptualHash> IndexHashesByImageId(
        IReadOnlyList<(ImageRecord ImageRecord, ImageThumbnail ImageThumbnail)> imageRecordsWithThumbnails,
        PerceptualHash[] computedHashes)
    {
        var hashesByImageId = new Dictionary<string, PerceptualHash>(imageRecordsWithThumbnails.Count, StringComparer.Ordinal);
        for (var index = 0; index < imageRecordsWithThumbnails.Count; index++)
            hashesByImageId.Add(imageRecordsWithThumbnails[index].ImageRecord.Id, computedHashes[index]);
        return hashesByImageId;
    }
}
