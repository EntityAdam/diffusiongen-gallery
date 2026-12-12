using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Infrastructure.Persistence;

namespace Gallery.Core.Features.Backups;

internal static class BackupArchive
{
    internal const string ActivitySourceName = "Gallery.Core.Backup";
    internal static readonly ActivitySource ActivitySource = new(ActivitySourceName);
    internal const string CatalogFileName = GalleryStoreFactory.CatalogFileName;
    internal const string VaultHeaderFileName = VaultStore.HeaderFileName;
    private const int MaximumEncryptedManifestBytes = 16 * 1024 * 1024;
    // The fixed-format header holds only a name, key slots and salts.
    internal const long MaximumVaultHeaderBytes = 1024 * 1024;

    internal sealed record MediaEntry(string StoredPath, string Sha256, string Extension);
    internal sealed record Manifest(
        int FormatVersion,
        string BackupId,
        string BackupType,
        string? ParentBackupName,
        DateTimeOffset CreatedAt,
        ImmutableDictionary<string, MediaEntry> Media,
        string? DatabaseFingerprint = null,
        string? VaultHeaderSha256 = null);

    internal static string ManifestName(string archiveName) => archiveName + ".manifest";

    internal static Task<string> ReadSnapshotFingerprintAsync(IGalleryCatalogSnapshots galleryCatalogSnapshots, string databasePath, byte[] key) =>
        galleryCatalogSnapshots.ComputeSnapshotFingerprintAsync(databasePath, StoredBackupSettings.SettingId, key);

    internal static async Task<long> VerifyArchiveEntryAsync(
        ZipArchiveEntry zipArchiveEntry, string? expectedHash, string? destinationPath = null)
    {
        await using var stream = zipArchiveEntry.Open();
        using var incrementalHash = expectedHash is null ? null : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var fileStream = destinationPath is null ? null : File.Create(destinationPath);
        var bytes = new byte[81920];
        long length = 0;
        int count;
        while ((count = await stream.ReadAsync(bytes)) != 0)
        {
            length += count;
            if (length > zipArchiveEntry.Length)
                throw new InvalidDataException($"Archive entry '{zipArchiveEntry.FullName}' exceeds its declared length.");
            incrementalHash?.AppendData(bytes, 0, count);
            if (fileStream is not null) await fileStream.WriteAsync(bytes.AsMemory(0, count));
        }
        if (length != zipArchiveEntry.Length || (incrementalHash is not null
            && !Convert.ToHexString(incrementalHash.GetHashAndReset()).Equals(expectedHash, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException($"Archive entry '{zipArchiveEntry.FullName}' failed its integrity check.");
        return length;
    }

    // Manifests written before hashes were recorded have null hashes and are always treated as changed.
    internal static bool IsUnchangedSince(
        Manifest manifest, IReadOnlyDictionary<string, MediaEntry> mediaEntriesByRecordId,
        string DatabaseFingerprint, string vaultHeaderSha256)
    {
        if (manifest.DatabaseFingerprint != DatabaseFingerprint || manifest.VaultHeaderSha256 != vaultHeaderSha256)
            return false;
        if (manifest.Media.Count != mediaEntriesByRecordId.Count) return false;
        foreach (var (recordId, entry) in mediaEntriesByRecordId)
        {
            if (!manifest.Media.TryGetValue(recordId, out var manifestMediaEntry)
                || !AreMediaEntriesEquivalent(manifestMediaEntry, entry))
                return false;
        }
        return true;
    }

    internal static bool AreMediaEntriesEquivalent(MediaEntry? manifestMediaEntry, MediaEntry capturedMediaEntry) =>
        manifestMediaEntry is not null
        && manifestMediaEntry.Sha256 == capturedMediaEntry.Sha256
        && manifestMediaEntry.Extension == capturedMediaEntry.Extension;

    internal static bool IsValidSha256(string? sha256Digest) =>
        sha256Digest is { Length: 64 } && sha256Digest.All(char.IsAsciiHexDigit);

    internal static byte[] ReadArchiveManifest(string archivePath)
    {
        using var zipArchive = ZipFile.OpenRead(archivePath);
        return ReadArchiveManifest(zipArchive);
    }

    internal static byte[] ReadArchiveManifest(ZipArchive zipArchive)
    {
        var zipArchiveEntry = zipArchive.GetEntry("manifest.enc")
            ?? throw new InvalidOperationException("The completed backup archive is missing its manifest.");
        return ReadArchiveManifest(zipArchiveEntry);
    }

    internal static byte[] ReadArchiveManifest(ZipArchiveEntry zipArchiveEntry)
    {
        if (zipArchiveEntry.Length > MaximumEncryptedManifestBytes)
            throw new InvalidDataException("The embedded manifest is too large.");
        using var stream = zipArchiveEntry.Open();
        using var memoryStream = new MemoryStream((int)zipArchiveEntry.Length);
        var bytes = new byte[81920];
        int count;
        while ((count = stream.Read(bytes)) != 0)
        {
            if (memoryStream.Length + count > MaximumEncryptedManifestBytes
                || memoryStream.Length + count > zipArchiveEntry.Length)
                throw new InvalidDataException("The embedded manifest exceeds its supported size.");
            memoryStream.Write(bytes, 0, count);
        }
        if (memoryStream.Length != zipArchiveEntry.Length)
            throw new InvalidDataException("The embedded manifest is incomplete.");
        return memoryStream.ToArray();
    }

    internal static async Task<byte[]> ReadEncryptedManifestFileAsync(string manifestPath)
    {
        await using var fileStream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fileStream.Length > MaximumEncryptedManifestBytes)
            throw new InvalidOperationException("A backup manifest is too large. Create a new full backup.");
        using var memoryStream = new MemoryStream((int)fileStream.Length);
        var bytes = new byte[81920];
        int count;
        while ((count = await fileStream.ReadAsync(bytes)) != 0)
        {
            if (memoryStream.Length + count > MaximumEncryptedManifestBytes)
                throw new InvalidOperationException("A backup manifest is too large. Create a new full backup.");
            memoryStream.Write(bytes, 0, count);
        }
        return memoryStream.ToArray();
    }

    internal static async Task WriteAsync(
        string archivePath, Manifest manifest, IReadOnlyDictionary<string, string> stagedMediaPathsBySha256, byte[] key)
    {
        var headerPath = Path.Combine(Path.GetDirectoryName(archivePath)!, VaultHeaderFileName);
        if (new FileInfo(headerPath).Length > MaximumVaultHeaderBytes)
            throw new InvalidOperationException("The vault header is too large to publish in a backup.");

        var encryptedManifest = ArchiveManifestProcessor.Protect(manifest, key);
        try
        {
            if (encryptedManifest.Length > MaximumEncryptedManifestBytes)
                throw new InvalidOperationException("A backup manifest is too large to publish.");
            await using var fileStream = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            using var zipArchive = new ZipArchive(fileStream, ZipArchiveMode.Create, leaveOpen: true);
            AddFile(zipArchive, VaultHeaderFileName, headerPath);
            AddFile(zipArchive, CatalogFileName, Path.Combine(Path.GetDirectoryName(archivePath)!, CatalogFileName));
            await WriteManifestEntryAsync(zipArchive, encryptedManifest);
            AddStagedMedia(zipArchive, stagedMediaPathsBySha256);
            zipArchive.Dispose();
            await fileStream.FlushAsync();
        }
        finally { CryptographicOperations.ZeroMemory(encryptedManifest); }
    }

    private static async Task WriteManifestEntryAsync(ZipArchive zipArchive, byte[] encryptedManifest)
    {
        var zipArchiveEntry = zipArchive.CreateEntry("manifest.enc", CompressionLevel.NoCompression);
        await using var stream = zipArchiveEntry.Open();
        await stream.WriteAsync(encryptedManifest);
    }

    private static void AddStagedMedia(ZipArchive zipArchive, IReadOnlyDictionary<string, string> stagedMediaPathsBySha256)
    {
        foreach (var (sha256, path) in stagedMediaPathsBySha256)
            AddFile(zipArchive, MediaBlobEntryName(sha256), path);
    }

    private static void AddFile(ZipArchive zipArchive, string entryName, string filePath)
    {
        var zipArchiveEntry = zipArchive.CreateEntry(entryName, CompressionLevel.NoCompression);
        using var fileStream = File.OpenRead(filePath);
        using var stream = zipArchiveEntry.Open();
        fileStream.CopyTo(stream);
    }

    internal static string MediaBlobEntryName(string sha256) => $"media/{sha256}.blob";

    // Backups are written without compression, so no genuine entry, nor all entries together, expands beyond the
    // archive itself. Declared sizes are then enforced while each entry is copied.
    internal static void RequireEntriesWithinArchive(ZipArchive zipArchive, long archiveLength)
    {
        long declaredBytes = 0;
        foreach (var zipArchiveEntry in zipArchive.Entries)
        {
            if (zipArchiveEntry.Length < 0 || zipArchiveEntry.Length > archiveLength - declaredBytes)
                throw new InvalidDataException("The backup archive declares more content than it contains.");
            declaredBytes += zipArchiveEntry.Length;
        }
    }

    internal static async Task ExtractRequiredEntryAsync(
        ZipArchive zipArchive, string name, string destination, long maximumBytes)
    {
        var zipArchiveEntry = zipArchive.GetEntry(name) ?? throw new InvalidOperationException($"Backup is missing '{name}'.");
        if (zipArchiveEntry.Length > maximumBytes)
            throw new InvalidDataException($"Backup entry '{name}' exceeds its supported size.");
        if (File.Exists(destination)) throw new IOException($"The restore file '{destination}' already exists.");
        await VerifyArchiveEntryAsync(zipArchiveEntry, expectedHash: null, destination);
    }
}
