using System.Security.Cryptography;
using Gallery.Core.Features.Vaults.Security;

namespace Gallery.Core.Features.Storage;

internal static class EncryptedFile
{
    internal static async Task<byte[]> ReadAndDecryptAsync(
        string path, byte[] key, string purpose, long maximumEnvelopeBytes, string source, string sizeLimitMessage)
    {
        await using var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (fileStream.Length > maximumEnvelopeBytes)
            throw new InvalidDataException(sizeLimitMessage);
        if (fileStream.Length < VaultCrypto.EnvelopeHeaderSizeBytes)
            VaultEnvelopeValidator.Validate(ReadOnlySpan<byte>.Empty, source);

        var envelopeHeader = new byte[VaultCrypto.EnvelopeHeaderSizeBytes];
        try
        {
            await fileStream.ReadExactlyAsync(envelopeHeader);
            VaultEnvelopeValidator.Validate(envelopeHeader, source);

            var envelopeLength = fileStream.Length;
            if (envelopeLength > maximumEnvelopeBytes) throw new InvalidDataException(sizeLimitMessage);
            if (envelopeLength < VaultCrypto.EnvelopeHeaderSizeBytes)
                VaultEnvelopeValidator.Validate(ReadOnlySpan<byte>.Empty, source);
            var encryptedEnvelopeBytes = new byte[checked((int)envelopeLength)];
            try
            {
                envelopeHeader.CopyTo(encryptedEnvelopeBytes, 0);
                await fileStream.ReadExactlyAsync(encryptedEnvelopeBytes.AsMemory(envelopeHeader.Length));
                if (await fileStream.ReadAsync(new byte[1]) != 0) throw new InvalidDataException(sizeLimitMessage);
                return VaultCrypto.Decrypt(encryptedEnvelopeBytes, key, purpose);
            }
            finally { CryptographicOperations.ZeroMemory(encryptedEnvelopeBytes); }
        }
        finally { CryptographicOperations.ZeroMemory(envelopeHeader); }
    }

    internal static async Task WriteNewAsync(string path, ReadOnlyMemory<byte> encryptedEnvelope)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await using var fileStream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await fileStream.WriteAsync(encryptedEnvelope);
        fileStream.Flush(flushToDisk: true);
    }
}
