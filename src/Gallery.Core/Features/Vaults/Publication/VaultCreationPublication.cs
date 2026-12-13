using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Infrastructure.Persistence;

namespace Gallery.Core.Features.Vaults.Publication;

internal static class VaultCreationPublication
{
    private const string CreationMarkerFileName = ".vault-create.json";
    private const string CreationStagingPrefix = ".vault-create-";
    private const string InvalidCreationReceiptMessage = "The interrupted gallery creation receipt is invalid; existing files were preserved.";
    internal sealed record CreationPublication(string StagingDirectory, string CatalogSha256, string HeaderSha256);

    internal static string CreateStagingDirectory(string vaultRoot) =>
        Path.Combine(vaultRoot, CreationStagingPrefix + Guid.NewGuid().ToString("N"));

    internal static bool HasReceipt(string vaultRoot) =>
        File.Exists(Path.Combine(vaultRoot, CreationMarkerFileName));

    internal static void RemoveReceipt(string vaultRoot) =>
        File.Delete(Path.Combine(vaultRoot, CreationMarkerFileName));

    internal static void PublishCreationReceipt(string staging, string vaultRoot)
    {
        var creationPublication = new CreationPublication(Path.GetFileName(staging),
            FileHash(Path.Combine(staging, GalleryStoreFactory.CatalogFileName)),
            FileHash(Path.Combine(staging, VaultStore.HeaderFileName)));
        var stagedMarkerPath = Path.Combine(staging, CreationMarkerFileName);
        using (var fileStream = new FileStream(stagedMarkerPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(fileStream, creationPublication, StorageJson.Default.CreationPublication);
            fileStream.Flush(flushToDisk: true);
        }
        File.Move(stagedMarkerPath, Path.Combine(vaultRoot, CreationMarkerFileName), overwrite: false);
    }

    // Caller holds the destination checkout. A durable receipt identifies only this creation's files.
    internal static void RecoverInterruptedCreation(string vaultRoot)
    {
        var markerPath = Path.Combine(vaultRoot, CreationMarkerFileName);
        if (!File.Exists(markerPath)) return;
        CreationPublication? creationPublication;
        try { creationPublication = JsonSerializer.Deserialize(File.ReadAllText(markerPath), StorageJson.Default.CreationPublication); }
        catch (JsonException jsonException)
        {
            throw new IOException(InvalidCreationReceiptMessage, jsonException);
        }
        if (!HasValidCreationReceipt(creationPublication))
            throw new IOException(InvalidCreationReceiptMessage);

        var staging = Path.Combine(vaultRoot, creationPublication!.StagingDirectory);
        if (Directory.Exists(staging) && File.GetAttributes(staging).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("The interrupted gallery staging directory cannot be a symbolic link.");
        var catalogPath = Path.Combine(vaultRoot, GalleryStoreFactory.CatalogFileName);
        var headerPath = Path.Combine(vaultRoot, VaultStore.HeaderFileName);
        if (File.Exists(headerPath))
        {
            if (FileHash(headerPath) != creationPublication.HeaderSha256)
                throw new IOException("The gallery header changed after interrupted creation; existing files were preserved.");
        }
        else if (File.Exists(catalogPath))
        {
            var stagedCatalogPath = Path.Combine(staging, GalleryStoreFactory.CatalogFileName);
            var stagedHeaderPath = Path.Combine(staging, VaultStore.HeaderFileName);
            if (File.Exists(stagedCatalogPath) || !File.Exists(stagedHeaderPath)
                || FileHash(stagedHeaderPath) != creationPublication.HeaderSha256
                || FileHash(catalogPath) != creationPublication.CatalogSha256
                || File.Exists(catalogPath + "-wal") || File.Exists(catalogPath + "-shm"))
                throw new IOException("The catalog cannot be identified as an interrupted creation; existing files were preserved.");
            File.Move(catalogPath, stagedCatalogPath, overwrite: false);
        }
        if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        File.Delete(markerPath);
    }

    private static bool IsFileHash(string? fileHash) =>
        fileHash is { Length: 64 } && fileHash.All(char.IsAsciiHexDigit);

    private static bool HasValidCreationReceipt(CreationPublication? creationPublication) =>
        creationPublication is not null && creationPublication.StagingDirectory is not null
        && creationPublication.StagingDirectory.StartsWith(CreationStagingPrefix, StringComparison.Ordinal)
        && Guid.TryParseExact(creationPublication.StagingDirectory[CreationStagingPrefix.Length..], "N", out _)
        && IsFileHash(creationPublication.CatalogSha256) && IsFileHash(creationPublication.HeaderSha256);

    private static string FileHash(string path)
    {
        using var fileStream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fileStream));
    }

    internal static void DeleteStaging(string staging)
    {
        try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
        // Cleanup runs in finally after create/publish. We intentionally swallow filesystem cleanup
        // failures here and avoid logging paths by design: preserving the primary outcome matters more,
        // and the worst case is leftover staging files/directories that can be removed manually.
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
