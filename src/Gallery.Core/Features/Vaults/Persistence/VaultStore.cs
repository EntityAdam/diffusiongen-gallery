using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Vaults;

internal sealed record KeySlot(ImmutableArray<byte> Salt, ImmutableArray<byte> WrappedKey);
internal sealed record VaultHeader(
    int Version,
    [property: JsonPropertyName("Passphrase")] KeySlot PassphraseKeySlot,
    KeySlot Recovery,
    ImmutableArray<byte> KeyCheck,
    string Name = VaultStore.DefaultGalleryName,
    string? CatalogFormat = null);

internal sealed class VaultStore
{
    internal const string HeaderFileName = "vault.json";
    public const string DefaultGalleryName = "unnamed-gallery";
    private const int VaultKeySizeBytes = 32;
    private const int SaltSizeBytes = 32;
    private const int VaultHeaderVersion = 1;
    private const string PassphrasePurpose = "passphrase";
    private const string RecoveryPurpose = "recovery";
    private const string VaultCheckPurpose = "vault-check";
    private const string VaultCheckPlaintext = "gallery-vault";
    private const string EmptyHeaderMessage = "Gallery header is empty.";
    private static readonly JsonSerializerOptions jsonSerializerOptions = CreateVaultJsonOptions();

    private readonly SemaphoreSlim semaphoreSlim = new(1);
    public string Root { get; }
    private string HeaderPath => Path.Combine(Root, HeaderFileName);
    public bool Exists => File.Exists(HeaderPath);
    public CatalogBackend CatalogBackend => ReadCatalogBackend(File.ReadAllText(HeaderPath));

    internal static CatalogBackend ReadCatalogBackend(string headerJson)
    {
        var vaultHeader = JsonSerializer.Deserialize<VaultHeader>(headerJson, jsonSerializerOptions)
            ?? throw new InvalidOperationException(EmptyHeaderMessage);
        ValidateHeader(vaultHeader);
        return vaultHeader.CatalogFormat == "turso-v1" ? CatalogBackend.Turso : CatalogBackend.Sqlite;
    }
    public string Name => Exists
        ? JsonSerializer.Deserialize<VaultHeader>(File.ReadAllText(HeaderPath), jsonSerializerOptions)?.Name
            ?? throw new InvalidOperationException(EmptyHeaderMessage)
        : "";

    public async Task RenameVaultAsync(string name)
    {
        await semaphoreSlim.WaitAsync();
        try { await ReplaceHeaderAsync((await ReadHeaderAsync()) with { Name = name }); }
        finally { semaphoreSlim.Release(); }
    }

    public VaultStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
    }

    public async Task CopyHeaderAsync(string destinationPath)
    {
        await semaphoreSlim.WaitAsync();
        try
        {
            if (!Exists) throw new InvalidOperationException("The gallery header is missing.");
            CopyExistingHeader(destinationPath);
        }
        finally { semaphoreSlim.Release(); }
    }

    private void CopyExistingHeader(string destinationPath) =>
        File.Copy(HeaderPath, destinationPath, overwrite: false);

    public async Task<(byte[] Key, string Recovery)> CreateVaultAsync(string passphrase, string name = DefaultGalleryName, CatalogBackend backend = CatalogBackend.Sqlite)
    {
        await semaphoreSlim.WaitAsync();
        try { return await CreateWithOwnedKeyAsync(passphrase, name, backend); }
        finally { semaphoreSlim.Release(); }
    }

    private async Task<(byte[] Key, string Recovery)> CreateWithOwnedKeyAsync(string passphrase, string name, CatalogBackend backend)
    {
        var key = RandomNumberGenerator.GetBytes(VaultKeySizeBytes);
        try
        {
            PrepareNewVaultDirectory();
            VaultHeader vaultHeader;
            string recoveryPhrase;
            (vaultHeader, recoveryPhrase) = CreateInitialVaultHeader(key, passphrase);
            if (!Enum.IsDefined(backend)) throw new ArgumentOutOfRangeException(nameof(backend));
            await CreateHeaderAsync(vaultHeader with
            {
                Name = name,
                Version = backend == CatalogBackend.Turso ? 2 : VaultHeaderVersion,
                CatalogFormat = backend == CatalogBackend.Turso ? "turso-v1" : null
            });
            return (key, recoveryPhrase);
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private void PrepareNewVaultDirectory()
    {
        if (Exists) throw new InvalidOperationException("A gallery already exists. Unlock it instead.");
        Directory.CreateDirectory(Root);
    }

    public Task<byte[]> UnlockWithPassphraseAsync(string passphrase) =>
        UnlockCredentialAsync(
            passphrase,
            static vaultHeader => vaultHeader.PassphraseKeySlot,
            static secret => secret,
            PassphrasePurpose);

    public Task<byte[]> UnlockWithRecoveryPhraseAsync(string recoveryPhrase) =>
        UnlockCredentialAsync(
            recoveryPhrase,
            static vaultHeader => vaultHeader.Recovery,
            static secret => secret,
            RecoveryPurpose);

    public async Task ChangePassphraseAsync(byte[] key, string passphrase)
    {
        await semaphoreSlim.WaitAsync();
        try
        {
            var vaultHeader = await ReadHeaderAsync();
            VerifyVaultKey(vaultHeader, key);
            var keySlot = Wrap(key, passphrase, PassphrasePurpose);
            await ReplaceHeaderAsync(vaultHeader with { PassphraseKeySlot = keySlot });
        }
        finally { semaphoreSlim.Release(); }
    }

    private static void VerifyVaultKey(VaultHeader vaultHeader, byte[] key)
    {
        var keyCheckPlaintext = VaultCrypto.Decrypt(vaultHeader.KeyCheck.AsSpan(), key, VaultCheckPurpose);
        CryptographicOperations.ZeroMemory(keyCheckPlaintext);
    }

    private static (VaultHeader VaultHeader, string RecoveryPhrase) CreateInitialVaultHeader(
        byte[] key,
        string passphrase)
    {
        var recoveryPhrase = VaultCrypto.CreateRecoveryPhrase();
        var passphraseKeySlot = Wrap(key, passphrase, PassphrasePurpose);
        var recoveryKeySlot = Wrap(key, recoveryPhrase, RecoveryPurpose);
        var keyCheck = VaultCrypto.Encrypt(
            Encoding.UTF8.GetBytes(VaultCheckPlaintext),
            key,
            VaultCheckPurpose);
        var vaultHeader = new VaultHeader(
            VaultHeaderVersion,
            passphraseKeySlot,
            recoveryKeySlot,
            ImmutableArray.CreateRange(keyCheck));
        return (vaultHeader, recoveryPhrase);
    }

    private async Task<byte[]> UnlockCredentialAsync(
        string secret,
        Func<VaultHeader, KeySlot> keySlotSelector,
        Func<string, string> normalizeSecret,
        string purpose)
    {
        await semaphoreSlim.WaitAsync();
        try
        {
            var activity = Activity.Current;
            var headerStarted = VaultOpenTelemetry.Start(activity);
            var vaultHeader = await ReadHeaderAsync();
            VaultOpenTelemetry.Record(activity, "vault.unlock.header_read_ms", headerStarted);
            var keySlot = keySlotSelector(vaultHeader);
            var normalizedSecret = normalizeSecret(secret);
            return UnwrapVaultKey(vaultHeader, keySlot, normalizedSecret, purpose);
        }
        finally { semaphoreSlim.Release(); }
    }

    private static byte[] UnwrapVaultKey(VaultHeader vaultHeader, KeySlot keySlot, string secret, string purpose)
    {
        var activity = Activity.Current;
        byte[] derivedKey;
        var kdfStarted = VaultOpenTelemetry.Start(activity);
        using (var kdfActivity = VaultOpenTelemetry.ActivitySource.StartActivity("vault.unlock.kdf"))
            derivedKey = VaultCrypto.DeriveKey(secret, keySlot.Salt.AsSpan());
        VaultOpenTelemetry.Record(activity, "vault.unlock.kdf_ms", kdfStarted);
        var unwrapStarted = VaultOpenTelemetry.Start(activity);
        try
        {
            var vaultKey = VaultCrypto.Decrypt(keySlot.WrappedKey.AsSpan(), derivedKey, purpose);
            try
            {
                if (vaultKey.Length != VaultKeySizeBytes)
                    throw new CryptographicException("Invalid gallery key.");
                var keyCheckPlaintext = VaultCrypto.Decrypt(vaultHeader.KeyCheck.AsSpan(), vaultKey, VaultCheckPurpose);
                CryptographicOperations.ZeroMemory(keyCheckPlaintext);
                return vaultKey;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(vaultKey);
                throw;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derivedKey);
            VaultOpenTelemetry.Record(activity, "vault.unlock.unwrap_ms", unwrapStarted);
        }
    }

    private async Task<VaultHeader> ReadHeaderAsync()
    {
        var vaultHeader = await LoadHeaderAsync();
        ValidateHeader(vaultHeader);
        return vaultHeader;
    }

    private async Task<VaultHeader> LoadHeaderAsync()
    {
        var vaultHeader = JsonSerializer.Deserialize<VaultHeader>(await File.ReadAllTextAsync(HeaderPath), jsonSerializerOptions);
        if (vaultHeader is null)
            throw new InvalidOperationException(EmptyHeaderMessage);
        return vaultHeader;
    }

    private static void ValidateHeader(VaultHeader vaultHeader)
    {
        if (!IsValidVaultHeader(vaultHeader))
            throw new InvalidOperationException("Unsupported or corrupt gallery header.");
        VaultEnvelopeValidator.Validate(vaultHeader.KeyCheck.AsSpan(), "vault key check");
        VaultEnvelopeValidator.Validate(vaultHeader.PassphraseKeySlot.WrappedKey.AsSpan(), "vault passphrase key slot");
        VaultEnvelopeValidator.Validate(vaultHeader.Recovery.WrappedKey.AsSpan(), "vault recovery key slot");
    }

    private static bool IsValidVaultHeader(VaultHeader vaultHeader) =>
        ((vaultHeader.Version == VaultHeaderVersion && vaultHeader.CatalogFormat is null)
            || (vaultHeader.Version == 2 && vaultHeader.CatalogFormat == "turso-v1")) &&
        IsValidKeySlot(vaultHeader.PassphraseKeySlot) &&
        IsValidKeySlot(vaultHeader.Recovery) &&
        !vaultHeader.KeyCheck.IsDefaultOrEmpty;

    private static bool IsValidKeySlot(KeySlot? keySlot) =>
        keySlot is not null &&
        !keySlot.Salt.IsDefault &&
        keySlot.Salt.Length == SaltSizeBytes &&
        !keySlot.WrappedKey.IsDefaultOrEmpty;

    private static KeySlot Wrap(byte[] key, string secret, string purpose)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSizeBytes);
        var derivedKey = VaultCrypto.DeriveKey(secret, salt);
        try
        {
            var wrappedKey = VaultCrypto.Encrypt(key, derivedKey, purpose);
            return new KeySlot(
                ImmutableArray.CreateRange(salt),
                ImmutableArray.CreateRange(wrappedKey));
        }
        finally { CryptographicOperations.ZeroMemory(derivedKey); }
    }

    private Task CreateHeaderAsync(VaultHeader vaultHeader) =>
        WriteHeaderAsync(vaultHeader, MoveNewHeaderIntoPlace);

    private Task ReplaceHeaderAsync(VaultHeader vaultHeader) =>
        WriteHeaderAsync(vaultHeader, ReplaceExistingHeader);

    private async Task WriteHeaderAsync(
        VaultHeader vaultHeader,
        Action<string, string> finalizeHeaderWrite)
    {
        var temporaryHeaderPath = CreateTemporaryHeaderPath();
        try
        {
            await WriteTemporaryHeaderAsync(temporaryHeaderPath, vaultHeader);
            finalizeHeaderWrite(temporaryHeaderPath, HeaderPath);
        }
        finally
        {
            if (File.Exists(temporaryHeaderPath))
                File.Delete(temporaryHeaderPath);
        }
    }

    private string CreateTemporaryHeaderPath() =>
        HeaderPath + "." + Guid.NewGuid().ToString("N") + ".tmp";

    private static Task WriteTemporaryHeaderAsync(string temporaryHeaderPath, VaultHeader vaultHeader) =>
        File.WriteAllTextAsync(temporaryHeaderPath, JsonSerializer.Serialize(vaultHeader, jsonSerializerOptions));

    private static void MoveNewHeaderIntoPlace(string temporaryHeaderPath, string headerPath) =>
        File.Move(temporaryHeaderPath, headerPath);

    private static void ReplaceExistingHeader(string temporaryHeaderPath, string headerPath) =>
        File.Move(temporaryHeaderPath, headerPath, overwrite: true);

    private static JsonSerializerOptions CreateVaultJsonOptions()
    {
        var jsonSerializerOptions = new JsonSerializerOptions();
        jsonSerializerOptions.Converters.Add(new JsonConverterImmutableByteArray());
        return jsonSerializerOptions;
    }

}
