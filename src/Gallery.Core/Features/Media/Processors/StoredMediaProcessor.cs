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

    public static string RelativePath(ImageRecord record)
    {
        if (!IsValidStorageIdentifier(record.Id))
            throw new InvalidOperationException("The gallery contains an invalid media identifier.");
        return Path.Combine("images", record.Id[..2], record.Id[2..4],
            record.Id + (record.IsVideo ? EncryptedMp4Extension : EncryptedPngExtension));
    }

    private static bool IsValidStorageIdentifier(string imageId) =>
        imageId.Length >= 4 && imageId.All(char.IsAsciiHexDigit);

    public static Task<byte[]> ReadAsync(ImageRecord record, byte[] key) =>
        ReadAsync(record.StoredPath, record.Id, key,
            (record.IsVideo ? MediaSizeLimits.MaxVideoBytes : MediaSizeLimits.MaxImageBytes)
            + VaultCrypto.EnvelopeHeaderSizeBytes);

    public static Task<byte[]> ReadAsync(string path, string imageId, byte[] key) =>
        ReadAsync(path, imageId, key, MaximumUnclassifiedEnvelopeBytes);

    private static Task<byte[]> ReadAsync(string path, string imageId, byte[] key, long maximumEnvelopeBytes) =>
        EncryptedFile.ReadAndDecryptAsync(path, key, $"image:{imageId}", maximumEnvelopeBytes,
            $"stored media '{imageId}'", $"Stored media '{imageId}' exceeds the supported size.");

    public static (byte[] EncryptedMedia, byte[] EncryptedThumbnail) EncryptImport(
        ImageRecord record, ReadOnlySpan<byte> content, ReadOnlySpan<byte> thumbnail, byte[] key) =>
        (VaultCrypto.Encrypt(content, key, $"image:{record.Id}"),
            VaultCrypto.Encrypt(thumbnail, key, $"thumbnail:{record.Id}"));

    internal static async Task VerifyCiphertextAsync(string path, string imageId, byte[] key)
    {
        var plain = await ReadAsync(path, imageId, key);
        CryptographicOperations.ZeroMemory(plain);
    }

    internal static async Task VerifyContentAsync(ImageRecord record, byte[] key)
    {
        var plain = await ReadAsync(record, key);
        try { VerifyContentHash(record, plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    internal static async Task CopyEncryptedAsync(ImageRecord source, string targetId, string targetPath,
        byte[] sourceKey, byte[] targetKey)
    {
        var plain = await ReadAsync(source, sourceKey);
        byte[] encrypted;
        try
        {
            VerifyContentHash(source, plain);
            encrypted = VaultCrypto.Encrypt(plain, targetKey, $"image:{targetId}");
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        await EncryptedFile.WriteNewAsync(targetPath, encrypted);
        await VerifyCiphertextAsync(targetPath, targetId, targetKey);
    }

    private static void VerifyContentHash(ImageRecord record, byte[] plain)
    {
        if (!Convert.ToHexString(SHA256.HashData(plain)).Equals(record.ContentSha256, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException($"Stored media '{record.Name}' does not match its catalog fingerprint.");
    }
}
