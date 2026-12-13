using Gallery.Core.Infrastructure.Persistence;
using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Features.Vaults.Security;

namespace Gallery.Core.Features.Storage.DriveOperations;

internal static class DriveOperationProcessor
{
    public static byte[] PathFingerprint(byte[] key, string path) => VaultCrypto.PathFingerprint(key, path);

    public static NewDriveOperation Create(string kind, string path, string? imageId, byte[] key, bool operationIsRecursive = false)
    {
        var targetPathFingerprint = VaultCrypto.PathFingerprint(key, path);
        var payload = ProtectPayload(new DriveOperationPayload(path, operationIsRecursive), key, PayloadPurpose(kind, targetPathFingerprint));
        return new(kind, targetPathFingerprint, imageId, payload);
    }

    public static DriveOperationPayload ReadDriveOperationPayload(DriveOperation driveOperation, byte[] key)
    {
        VaultEnvelopeValidator.Validate(driveOperation.Payload.AsSpan(), $"drive operation payload '{driveOperation.Sequence}'");
        return UnprotectPayload(driveOperation.Payload.AsSpan(), key, PayloadPurpose(driveOperation.Kind, driveOperation.Target.AsSpan()));
    }

    internal static string PayloadPurpose(string kind, ReadOnlySpan<byte> targetPathFingerprint) =>
        $"drive-operation:{kind}:{Convert.ToHexString(targetPathFingerprint)}";

    private static byte[] ProtectPayload(DriveOperationPayload driveOperationPayload, byte[] key, string purpose)
    {
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(driveOperationPayload, StorageJson.Default.DriveOperationPayload);
        try { return VaultCrypto.Encrypt(plaintext, key, purpose); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static DriveOperationPayload UnprotectPayload(ReadOnlySpan<byte> payload, byte[] key, string purpose)
    {
        var plaintext = VaultCrypto.Decrypt(payload, key, purpose);
        try { return JsonSerializer.Deserialize(plaintext, StorageJson.Default.DriveOperationPayload) ?? throw new InvalidOperationException("Drive operation payload is empty."); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }
}
