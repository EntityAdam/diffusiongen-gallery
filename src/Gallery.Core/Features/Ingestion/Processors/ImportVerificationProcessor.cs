using System.Security.Cryptography;
using Gallery.Core.Models;
using SixLabors.ImageSharp;

namespace Gallery.Core.Features.Ingestion.Processors;

internal static class ImportVerificationProcessor
{
    public static void Verify(ImageRecord imageRecord, ReadOnlySpan<byte> thumbnail, byte[] plaintextMediaBytes)
    {
        try
        {
            VerifyContentHash(imageRecord, plaintextMediaBytes);
            VerifyImageDimensions(imageRecord, plaintextMediaBytes);
            VerifyThumbnail(thumbnail);
        }
        finally { CryptographicOperations.ZeroMemory(plaintextMediaBytes); }
    }

    private static void VerifyContentHash(ImageRecord imageRecord, byte[] plaintextMediaBytes)
    {
        if (!SavedContentMatches(imageRecord, plaintextMediaBytes))
            throw new CryptographicException("Saved file did not match the imported content.");
    }

    private static bool SavedContentMatches(ImageRecord imageRecord, byte[] plaintextMediaBytes) =>
        imageRecord.ContentSha256.Length > 0 && Convert.ToHexString(SHA256.HashData(plaintextMediaBytes)) == imageRecord.ContentSha256;

    private static void VerifyImageDimensions(ImageRecord imageRecord, byte[] plaintextMediaBytes)
    {
        if (imageRecord.IsVideo) return;
        if (!DimensionsMatch(Image.Identify(plaintextMediaBytes), imageRecord))
            throw new CryptographicException("Saved media dimensions did not match the catalog.");
    }

    private static bool DimensionsMatch(ImageInfo imageInfo, ImageRecord imageRecord) =>
        imageInfo.Width == imageRecord.Width && imageInfo.Height == imageRecord.Height;

    private static void VerifyThumbnail(ReadOnlySpan<byte> thumbnail) => Image.Identify(thumbnail);
}
