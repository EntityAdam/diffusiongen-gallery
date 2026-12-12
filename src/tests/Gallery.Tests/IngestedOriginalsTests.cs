using Gallery.Core.Models;

namespace Gallery.Tests;

[Trait("Category", "acceptance")]
public sealed class IngestedOriginalsTests
{
    [Fact]
    public async Task Scan_UsesRecordedPathsAndSizes_ThenDeletionChecksOnlyTheSelection()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var matching = await ImportSourceAsync(vault, "matching.png", 30);
        var changed = await ImportSourceAsync(vault, "changed.png", 31);
        var skipped = await ImportSourceAsync(vault, "skipped.png", 32);
        var missing = await ImportSourceAsync(vault, "missing.png", 33);
        var resized = await ImportSourceAsync(vault, "resized.png", 34);
        var noPath = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(35, 20)), "no-path.png", "folder");
        var replacement = await File.ReadAllBytesAsync(changed.SourcePath);
        replacement[^1] ^= 1;
        await File.WriteAllBytesAsync(changed.SourcePath, replacement);
        File.Delete(missing.SourcePath);
        await File.WriteAllTextAsync(resized.SourcePath, "new contents");

        var scan = (await vault.Scope.Ingestion.ScanOriginalsAsync()).ToDictionary(original => original.Id);

        Assert.Equal(IngestedOriginalStatus.Found, scan[matching.Id].Status);
        Assert.Equal(IngestedOriginalStatus.Found, scan[changed.Id].Status);
        Assert.Equal(IngestedOriginalStatus.Missing, scan[missing.Id].Status);
        Assert.Equal(IngestedOriginalStatus.SizeChanged, scan[resized.Id].Status);
        Assert.Equal(IngestedOriginalStatus.NoRecordedPath, scan[noPath.Id].Status);

        var results = await vault.Scope.Ingestion.DeleteOriginalsAsync([scan[changed.Id], scan[matching.Id]]);

        Assert.Contains("changed since import", results[0].Error);
        Assert.Null(results[0].IngestedOriginal.OriginalDeletion);
        Assert.Null(results[1].Error);
        Assert.Equal(replacement, await File.ReadAllBytesAsync(changed.SourcePath));
        Assert.False(File.Exists(matching.SourcePath));
        Assert.True(File.Exists(skipped.SourcePath));
        var records = (await vault.Scope.Catalog.ListAsync()).ToDictionary(record => record.Id);
        Assert.Equal(6, records.Count);
        var confirmed = records[matching.Id].OriginalDeletion;
        Assert.Equal(OriginalSourceDeletionMethod.OriginalsCleanup, confirmed?.Method);
        Assert.NotNull(confirmed?.DeletedAt);
        Assert.Null(records[changed.Id].OriginalDeletion);
        Assert.Null(records[missing.Id].OriginalDeletion);
        var rescanned = (await vault.Scope.Ingestion.ScanOriginalsAsync()).ToDictionary(original => original.Id);
        Assert.Equal(IngestedOriginalStatus.Deleted, rescanned[matching.Id].Status);
        Assert.Equal(confirmed, rescanned[matching.Id].OriginalDeletion);
        Assert.Equal(IngestedOriginalStatus.Missing, rescanned[missing.Id].Status);
        await vault.Scope.Ingestion.VerifyImportedAsync(matching.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delete_WhenGalleryItemIsInTrash_DeletesOriginalAndKeepsGalleryCopy(bool markBeforeScan)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var record = await ImportSourceAsync(vault, "source.png", 30);
        if (markBeforeScan)
            await vault.Scope.Records.UpdateAsync(record.Id, edit => edit with { IsMarkedForDeletion = true });
        var original = Assert.Single(await vault.Scope.Ingestion.ScanOriginalsAsync());
        Assert.Equal(IngestedOriginalStatus.Found, original.Status);
        if (!markBeforeScan)
            await vault.Scope.Records.UpdateAsync(record.Id, edit => edit with { IsMarkedForDeletion = true });

        var result = Assert.Single(await vault.Scope.Ingestion.DeleteOriginalsAsync([original]));

        Assert.Null(result.Error);
        Assert.False(File.Exists(record.SourcePath));
        Assert.True(Assert.Single(await vault.Scope.Catalog.ListAsync()).IsMarkedForDeletion);
        await vault.Scope.Ingestion.VerifyImportedAsync(record.Id);
    }

    [Fact]
    public async Task Delete_WhenEncryptedGalleryFileIsMissing_PreservesOriginal()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var record = await ImportSourceAsync(vault, "source.png", 30);
        await vault.Scope.Records.UpdateAsync(record.Id, edit => edit with { IsMarkedForDeletion = true });
        var original = Assert.Single(await vault.Scope.Ingestion.ScanOriginalsAsync());
        var bytes = await File.ReadAllBytesAsync(record.SourcePath);
        File.Delete(record.StoredPath);

        var result = Assert.Single(await vault.Scope.Ingestion.DeleteOriginalsAsync([original]));

        Assert.NotNull(result.Error);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(record.SourcePath));
        Assert.Equal(record.Id, Assert.Single(await vault.Scope.Catalog.ListAsync()).Id);
    }

    [Fact]
    public async Task Delete_WhenConfirmationWriteFails_LeavesAnUnconfirmedAttempt()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var record = await ImportSourceAsync(vault, "source.png", 30);
        var original = Assert.Single(await vault.Scope.Ingestion.ScanOriginalsAsync());
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(vault.Root, "gallery.db")};Pooling=False"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE deletion_writes(count INTEGER NOT NULL);
                INSERT INTO deletion_writes VALUES(0);
                CREATE TRIGGER reject_confirmation BEFORE UPDATE OF record ON images BEGIN
                    UPDATE deletion_writes SET count = count + 1;
                    SELECT CASE WHEN (SELECT count FROM deletion_writes) = 2 THEN RAISE(ABORT, 'test confirmation failure') END;
                END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var result = Assert.Single(await vault.Scope.Ingestion.DeleteOriginalsAsync([original]));

        Assert.Contains("original was deleted", result.Error);
        Assert.False(File.Exists(record.SourcePath));
        var onDisk = Assert.Single(await vault.Scope.Catalog.ListAsync()).OriginalDeletion;
        Assert.Equal(OriginalSourceDeletionMethod.OriginalsCleanup, onDisk?.Method);
        Assert.Null(onDisk!.DeletedAt);
    }

    private static async Task<ImageRecord> ImportSourceAsync(TestVault vault, string filename, int width)
    {
        var bytes = GalleryTests.MakePng(width, 20);
        var path = Path.Combine(vault.Root, filename);
        await File.WriteAllBytesAsync(path, bytes);
        return await vault.Scope.Ingestion.ImportAsync(new MemoryStream(bytes), filename, vault.Root, path);
    }
}
