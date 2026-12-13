using Gallery.Core.Infrastructure.Persistence;
using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Features.Vaults.Security;

namespace Gallery.Core.Features.Backups;

internal static class ArchiveManifestProcessor
{
    private const string Purpose = "backup-manifest:v1";

    public static byte[] Protect<T>(T manifest, byte[] key) =>
        EncryptAndZero(JsonSerializer.SerializeToUtf8Bytes(manifest, StorageJson.Contract<T>()), key);

    public static T Read<T>(ReadOnlySpan<byte> envelope, byte[] key)
    {
        VaultEnvelopeValidator.Validate(envelope, "backup manifest");
        return DeserializeAndZero<T>(VaultCrypto.Decrypt(envelope, key, Purpose));
    }

    private static byte[] EncryptAndZero(byte[] plaintext, byte[] key)
    {
        try { return VaultCrypto.Encrypt(plaintext, key, Purpose); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static T DeserializeAndZero<T>(byte[] plaintext)
    {
        try { return JsonSerializer.Deserialize(plaintext, StorageJson.Contract<T>()) ?? throw new InvalidOperationException("Backup manifest is empty."); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}
