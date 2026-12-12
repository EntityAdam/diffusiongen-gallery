using System.Security.Cryptography;
using Gallery.Core.Features.Storage;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Media.Processors;

internal static class StoredMediaProcessor
{
    internal const string EncryptedPngExtension = ".dpng";
    internal const string EncryptedMp4Extension = ".dmp4";
    private const long MaximumUnclassifiedEnvelopeBytes =
        MediaSizeLimits.MaxVideoBytes + VaultCrypto.EnvelopeHeaderSizeBytes;

    public static string RelativePath(ImageRecord imageRecord)
    {
        if (!IsValidStorageIdentifier(imageRecord.Id))
            throw new InvalidOperationException("The gallery contains an invalid media identifier.");
        return Path.Combine("images", imageRecord.Id[..2], imageRecord.Id[2..4],
            imageRecord.Id + (imageRecord.IsVideo ? EncryptedMp4Extension : EncryptedPngExtension));
    }

    private static bool IsValidStorageIdentifier(string imageId) =>
        imageId.Length >= 4 && imageId.All(char.IsAsciiHexDigit);

    public static Task<byte[]> ReadAsync(ImageRecord imageRecord, byte[] key) =>
        ReadAsync(imageRecord.StoredPath, imageRecord.Id, key,
            (imageRecord.IsVideo ? MediaSizeLimits.MaxVideoBytes : MediaSizeLimits.MaxImageBytes)
            + VaultCrypto.EnvelopeHeaderSizeBytes);

    public static Task<byte[]> ReadAsync(string path, string imageId, byte[] key) =>
        ReadAsync(path, imageId, key, MaximumUnclassifiedEnvelopeBytes);

    private static Task<byte[]> ReadAsync(string path, string imageId, byte[] key, long maximumEnvelopeBytes) =>
        EncryptedFile.ReadAndDecryptAsync(path, key, $"image:{imageId}", maximumEnvelopeBytes,
            $"stored media '{imageId}'", $"Stored media '{imageId}' exceeds the supported size.");

    public static (byte[] EncryptedMedia, byte[] EncryptedThumbnail) EncryptImport(
        ImageRecord imageRecord, ReadOnlySpan<byte> content, ReadOnlySpan<byte> thumbnail, byte[] key) =>
        (VaultCrypto.Encrypt(content, key, $"image:{imageRecord.Id}"),
            VaultCrypto.Encrypt(thumbnail, key, $"thumbnail:{imageRecord.Id}"));

    internal static async Task VerifyCiphertextAsync(string path, string imageId, byte[] key)
    {
        var plaintextMediaBytes = await ReadAsync(path, imageId, key);
        CryptographicOperations.ZeroMemory(plaintextMediaBytes);
    }

    internal static async Task VerifyContentAsync(ImageRecord imageRecord, byte[] key)
    {
        var mediaContentBytes = await ReadAsync(imageRecord, key);
        try { VerifyContentHash(imageRecord, mediaContentBytes); }
        finally { CryptographicOperations.ZeroMemory(mediaContentBytes); }
    }

    internal static async Task CopyEncryptedAsync(ImageRecord imageRecord, string targetId, string targetPath,
        byte[] sourceKey, byte[] targetKey)
    {
        var plaintext = await ReadAsync(imageRecord, sourceKey);
        byte[] encryptedBytes;
        try
        {
            VerifyContentHash(imageRecord, plaintext);
            encryptedBytes = VaultCrypto.Encrypt(plaintext, targetKey, $"image:{targetId}");
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        await EncryptedFile.WriteNewAsync(targetPath, encryptedBytes);
        await VerifyCiphertextAsync(targetPath, targetId, targetKey);
    }

    private static void VerifyContentHash(ImageRecord imageRecord, byte[] mediaContentBytes)
    {
        if (!Convert.ToHexString(SHA256.HashData(mediaContentBytes)).Equals(imageRecord.ContentSha256, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException($"Stored media '{imageRecord.Name}' does not match its catalog fingerprint.");
    }
}
