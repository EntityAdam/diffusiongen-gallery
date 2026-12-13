using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Features.Collections;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Microsoft.Data.Sqlite;

namespace Gallery.Tests;

public sealed class CollectionImportTests
{
    private const string Passphrase = TestVault.Passphrase;

    [Theory]
    [InlineData(CollectionImportMode.MediaOnly, CatalogBackend.Sqlite, CatalogBackend.Turso)]
    [InlineData(CollectionImportMode.KeepSourceData, CatalogBackend.Turso, CatalogBackend.Sqlite)]
    [InlineData(CollectionImportMode.KeepSourceData, CatalogBackend.Sqlite, CatalogBackend.Turso)]
    public async Task ImportConsumesOnlyTheSelectedCollectionAndAppliesTheChosenDuplicatePolicy(
        CollectionImportMode mode, CatalogBackend sourceBackend, CatalogBackend targetBackend)
    {
        await using var fixture = new ImportFixture(sourceBackend, targetBackend);
        await fixture.InitializeAsync();
        var source = fixture.Source;
        var target = fixture.Target;
        var keepSource = mode == CollectionImportMode.KeepSourceData;
        var collection = await source.Collections.CreateCollectionAsync("Travel");
        var streets = await source.Collections.CreateSetAsync(collection.Id, "Streets");
        await source.Collections.CreateSetAsync(collection.Id, "Empty set");
        var otherCollection = await source.Collections.CreateCollectionAsync("Keep at source");
        var otherSet = await source.Collections.CreateSetAsync(otherCollection.Id, "Unrelated");
        var originalPath = Path.Combine(fixture.Root, "original.png");
        var uniqueBytes = GalleryTests.MakePng(18, 21);
        await File.WriteAllBytesAsync(originalPath, uniqueBytes);
        var unique = await source.Ingestion.ImportAsync(new MemoryStream(uniqueBytes), "original.png", fixture.Root, originalPath);
        var duplicate = await ImportAsync(source, "source duplicate", 20, 24);
        var unrelated = await ImportAsync(source, "unrelated", 23, 25);
        await source.Collections.MoveMediaToSetAsync([duplicate.Id, unique.Id], streets.Id);
        await source.Collections.MoveMediaToSetAsync([unrelated.Id], otherSet.Id);
        await source.Records.UpdateAsync(duplicate.Id, edit => edit with
        {
            Rating = 5, Tags = "street", IsMarkedForDeletion = true, IsReviewed = true, UserDescription = "source notes"
        });
        await source.Records.UpdateAsync(unique.Id, edit => edit with { Rating = 4, IsFavorite = true, Tags = "new tag" });
        var sourceAnalysis = await ApproveAnalysisAsync(source, duplicate, "Source vision");
        var uniqueThumbnail = await source.Media.ThumbnailAsync(unique.Id);

        var existing = await ImportAsync(target, "destination duplicate", 20, 24);
        var oldCollection = await target.Collections.CreateCollectionAsync(keepSource ? "Destination" : "Travel");
        var oldSet = await target.Collections.CreateSetAsync(oldCollection.Id, "Existing set");
        await target.Collections.MoveMediaToSetAsync([existing.Id], oldSet.Id);
        await target.Records.UpdateAsync(existing.Id, edit => edit with { Rating = 2, Tags = "existing", UserDescription = "destination notes" });
        await target.Records.UpdateAsync(existing.Id, edit => edit with { IsReviewed = false });
        var oldAnalysis = await ApproveAnalysisAsync(target, existing, "Destination vision");
        var existingCiphertext = await File.ReadAllBytesAsync(existing.StoredPath);
        await source.Vault.CloseVaultAsync();

        var preview = await target.Collections.PreviewCollectionImportAsync(fixture.SourceRoot, fixture.SourceRecovery,
            useRecovery: true, collection.Id, mode);
        Assert.Equal(1, preview.NewMedia);
        Assert.Equal(1, preview.Duplicates);
        var result = await target.Collections.ImportCollectionAsync(fixture.SourceRoot, fixture.SourceRecovery,
            useRecovery: true, collection.Id, mode, preview.Version);

        Assert.True(result.SourceConsumed, result.Warning);
        Assert.Null(result.Warning);
        Assert.Null(await target.Collections.ReadPendingCollectionImportAsync());
        Assert.Equal(fixture.TargetRoot, target.Vault.VaultRoot);
        var records = await target.Catalog.ListAsync();
        Assert.Equal(2, records.Count);
        var imported = records.Single(record => record.Id != existing.Id);
        var retained = records.Single(record => record.Id == existing.Id);
        Assert.Equal(uniqueThumbnail, await target.Media.ThumbnailAsync(imported.Id));
        await target.Ingestion.VerifyImportedAsync(imported.Id);
        Assert.Equal(existing.StoredPath, retained.StoredPath);
        Assert.Equal(existingCiphertext, await File.ReadAllBytesAsync(retained.StoredPath));
        Assert.Equal(keepSource ? sourceAnalysis.RunId : oldAnalysis.RunId,
            (await target.Vision.ReadVisionAnalysisAsync(existing.Id))?.RunId);
        Assert.Equal(keepSource ? "source notes" : "destination notes", retained.UserDescription);
        Assert.Equal(keepSource ? "street" : "existing", retained.Tags);
        Assert.Equal(keepSource ? 5 : 2, retained.Rating);
        Assert.Equal(keepSource, retained.IsMarkedForDeletion);
        Assert.Equal(keepSource, retained.IsReviewed);
        Assert.Equal(keepSource ? 4 : 0, imported.Rating);
        Assert.Equal(keepSource, imported.IsFavorite);
        Assert.Equal(keepSource ? "new tag" : "", imported.Tags);

        var catalog = await target.Collections.LoadCollectionCatalogAsync();
        if (keepSource)
        {
            var importedCollection = catalog.Collections.Single(item => item.Name == "Travel");
            var importedSets = catalog.Sets.Where(set => set.CollectionId == importedCollection.Id).OrderBy(set => set.Order).ToArray();
            Assert.Equal(new[] { "Streets", "Empty set" }, importedSets.Select(set => set.Name));
            Assert.Equal(importedSets[0].Id, imported.SetId);
            Assert.Equal(imported.SetId, retained.SetId);
            Assert.True(retained.SetOrder < imported.SetOrder);
        }
        else
        {
            Assert.Equal(oldCollection.Id, Assert.Single(catalog.Collections).Id);
            Assert.Equal(oldSet.Id, retained.SetId);
            Assert.Null(imported.SetId);
        }

        Assert.False(File.Exists(duplicate.StoredPath));
        Assert.False(File.Exists(unique.StoredPath));
        Assert.True(File.Exists(unrelated.StoredPath));
        Assert.Equal(uniqueBytes, await File.ReadAllBytesAsync(originalPath));
        await fixture.ReopenSourceAsync();
        Assert.Equal(unrelated.Id, Assert.Single(await source.Catalog.ListAsync()).Id);
        Assert.Equal(otherCollection.Id, Assert.Single((await source.Collections.LoadCollectionCatalogAsync()).Collections).Id);
    }

    [Fact]
    public async Task CollisionOrStalePreviewLeavesBothGalleriesIntact()
    {
        await using var fixture = new ImportFixture();
        await fixture.InitializeAsync();
        var collection = await fixture.Source.Collections.CreateCollectionAsync("Series");
        await fixture.Source.Collections.CreateSetAsync(collection.Id, "Empty set");
        await fixture.Source.Vault.CloseVaultAsync();
        var target = fixture.Target.Collections;
        var preview = await target.PreviewCollectionImportAsync(fixture.SourceRoot, Passphrase, false, collection.Id,
            CollectionImportMode.KeepSourceData);
        await target.CreateCollectionAsync("series");
        await Assert.ThrowsAsync<InvalidOperationException>(() => target.ImportCollectionAsync(fixture.SourceRoot, Passphrase, false,
            collection.Id, CollectionImportMode.KeepSourceData, preview.Version));
        Assert.Null(await target.ReadPendingCollectionImportAsync());
        Assert.Single((await target.LoadCollectionCatalogAsync()).Collections);
        await fixture.ReopenSourceAsync();
        Assert.Equal(collection.Id, Assert.Single((await fixture.Source.Collections.LoadCollectionCatalogAsync()).Collections).Id);
    }

    [Fact]
    public async Task FailedDestinationCommitRollsBackRecordsAndFilesBeforeConsumingSource()
    {
        await using var fixture = new ImportFixture();
        await fixture.InitializeAsync();
        var (collection, image) = await PrepareOneAsync(fixture);
        await ExecuteSqlAsync(fixture.TargetRoot, """
            CREATE TRIGGER reject_import_commit BEFORE UPDATE ON settings
            WHEN NEW.id = 'collection-import'
            BEGIN SELECT RAISE(ABORT, 'test destination commit failure'); END;
            """);

        await Assert.ThrowsAsync<SqliteException>(() => RunImportAsync(fixture, collection));
        Assert.Null(await fixture.Target.Collections.ReadPendingCollectionImportAsync());
        Assert.Empty(await fixture.Target.Catalog.ListAsync());
        Assert.Empty((await fixture.Target.Collections.LoadCollectionCatalogAsync()).Collections);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(fixture.TargetRoot, "images"), "*", SearchOption.AllDirectories));
        Assert.True(File.Exists(image.StoredPath));
        await fixture.ReopenSourceAsync();
        Assert.Equal(image.Id, Assert.Single(await fixture.Source.Catalog.ListAsync()).Id);
    }

    [Theory]
    [InlineData(false, CatalogBackend.Sqlite)]
    [InlineData(true, CatalogBackend.Sqlite)]
    [InlineData(true, CatalogBackend.Turso)]
    public async Task CleanupResumesFromCommittedReceiptAfterReopenOrRelocation(bool relocate, CatalogBackend targetBackend)
    {
        await using var fixture = new ImportFixture(targetBackend: targetBackend);
        await fixture.InitializeAsync();
        var (collection, sourceImage) = await PrepareOneAsync(fixture);
        await ExecuteSqlAsync(fixture.SourceRoot, """
            CREATE TRIGGER reject_import_cleanup BEFORE DELETE ON images
            BEGIN SELECT RAISE(ABORT, 'test source commit failure'); END;
            """);

        var first = await RunImportAsync(fixture, collection);
        Assert.False(first.SourceConsumed);
        Assert.Contains("test source commit failure", first.Warning);
        var imported = Assert.Single(await fixture.Target.Catalog.ListAsync());
        Assert.True(File.Exists(sourceImage.StoredPath));

        if (relocate)
        {
            var relocatedCatalog = Path.Combine(fixture.Root, "relocated");
            await fixture.Target.Vault.RelocateCatalogAsync(relocatedCatalog);
            Assert.Equal(relocatedCatalog, fixture.Target.Vault.VaultRoot);
            Assert.False(File.Exists(Path.Combine(fixture.TargetRoot, "gallery.db")));
        }
        else
        {
            await fixture.Target.Vault.CloseVaultAsync();
            await fixture.Target.Vault.OpenExistingVaultAsync(fixture.TargetRoot);
        }
        await fixture.Target.Vault.UnlockWithPassphraseAsync(Passphrase);
        var pending = Assert.IsType<CollectionImportPending>(await fixture.Target.Collections.ReadPendingCollectionImportAsync());
        Assert.True(pending.DestinationCommitted);
        await ExecuteSqlAsync(fixture.SourceRoot, "DROP TRIGGER reject_import_cleanup");

        var ciphertext = await File.ReadAllBytesAsync(imported.StoredPath);
        File.Delete(imported.StoredPath);
        var missingDestination = await RunImportAsync(fixture, collection);
        Assert.False(missingDestination.SourceConsumed);
        Assert.True(File.Exists(sourceImage.StoredPath));
        await File.WriteAllBytesAsync(imported.StoredPath, ciphertext);

        var resumed = await RunImportAsync(fixture, collection);
        Assert.True(resumed.SourceConsumed, resumed.Warning);
        Assert.Null(await fixture.Target.Collections.ReadPendingCollectionImportAsync());
        var destinationRecord = Assert.Single(await fixture.Target.Catalog.ListAsync());
        Assert.Equal(imported.Id, destinationRecord.Id);
        Assert.Equal(imported.StoredPath, destinationRecord.StoredPath);
        await fixture.Target.Ingestion.VerifyImportedAsync(destinationRecord.Id);
        Assert.False(File.Exists(sourceImage.StoredPath));
        await fixture.ReopenSourceAsync();
        Assert.Empty(await fixture.Source.Catalog.ListAsync());
    }

    [Fact]
    public async Task RetryClearsReceiptWhenSourceRemovalAlreadyCommitted()
    {
        await using var fixture = new ImportFixture();
        await fixture.InitializeAsync();
        var (collection, sourceImage) = await PrepareOneAsync(fixture);
        await ExecuteSqlAsync(fixture.TargetRoot, """
            CREATE TRIGGER reject_receipt_deletion BEFORE DELETE ON settings
            WHEN OLD.id = 'collection-import'
            BEGIN SELECT RAISE(ABORT, 'test receipt deletion failure'); END;
            """);

        var first = await RunImportAsync(fixture, collection);
        Assert.True(first.SourceConsumed, first.Warning);
        Assert.Contains("test receipt deletion failure", first.Warning);
        Assert.False(File.Exists(sourceImage.StoredPath));
        Assert.NotNull(await fixture.Target.Collections.ReadPendingCollectionImportAsync());
        var imported = Assert.Single(await fixture.Target.Catalog.ListAsync());
        await ExecuteSqlAsync(fixture.TargetRoot, "DROP TRIGGER reject_receipt_deletion");

        var inspected = await fixture.Target.Collections.InspectCollectionImportAsync(fixture.SourceRoot, Passphrase, false);
        Assert.Equal(collection.Id, Assert.Single(inspected.Collections).Id);
        var resumed = await RunImportAsync(fixture, collection);
        Assert.True(resumed.SourceConsumed, resumed.Warning);
        Assert.Null(resumed.Warning);
        Assert.Null(await fixture.Target.Collections.ReadPendingCollectionImportAsync());
        Assert.Equal(imported.Id, Assert.Single(await fixture.Target.Catalog.ListAsync()).Id);
    }

    [Fact]
    public void SourceFingerprintPreservesTheOriginalReceiptFormat()
    {
        var time = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        var collection = new CollectionDefinition("collection", "Series", time);
        var sets = new[] { new MediaSet("set", collection.Id, "Set", 0) };
        var records = new[]
        {
            new ImageRecord { Id = "one", ImportedAt = time, SetId = "set", ContentSha256 = "hash" },
            new ImageRecord
            {
                Id = "two", ImportedAt = time, SetId = "set", IsFavorite = true, IsReviewed = true,
                OriginalDeletion = new(OriginalSourceDeletionMethod.Ingestion, time),
                Generation = new() { Prompt = "prompt", Steps = 20 },
                VisionFacts = new()
                {
                    RunId = "run",
                    Entities = [new("item", "object", "subject", [new("color", "blue")])],
                    Relationships = [new("item", "near", "other")]
                }
            }
        };

        var input = new CollectionSourceV1(collection, sets, records);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(input, CollectionSourceFingerprint.V1);
        Assert.Equal(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", "CollectionSourceV1.json")), bytes);
        Assert.Equal("0279423E54D32CF1BC9A5F16B1333A94D1F25EC39BACA013823F02F6DD274A48", Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static async Task<(CollectionDefinition Collection, ImageRecord Image)> PrepareOneAsync(ImportFixture fixture)
    {
        var collection = await fixture.Source.Collections.CreateCollectionAsync("Source collection");
        var set = await fixture.Source.Collections.CreateSetAsync(collection.Id, "Set");
        var image = await ImportAsync(fixture.Source, "image", 20, 24);
        await fixture.Source.Collections.MoveMediaToSetAsync([image.Id], set.Id);
        await fixture.Source.Vault.CloseVaultAsync();
        return (collection, image);
    }

    private static async Task<CollectionImportResult> RunImportAsync(ImportFixture fixture, CollectionDefinition collection)
    {
        var target = fixture.Target.Collections;
        const CollectionImportMode mode = CollectionImportMode.KeepSourceData;
        var preview = await target.PreviewCollectionImportAsync(fixture.SourceRoot, Passphrase, false, collection.Id, mode);
        return await target.ImportCollectionAsync(fixture.SourceRoot, Passphrase, false, collection.Id, mode, preview.Version);
    }

    private static Task<ImageRecord> ImportAsync(GalleryScope gallery, string name, int width, int height) =>
        gallery.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(width, height)), name + ".png", "originals");

    private static async Task<VisionAnalysis> ApproveAnalysisAsync(GalleryScope gallery, ImageRecord image, string description)
    {
        var analysis = new VisionAnalysis { Json = "{}", Model = "vision-test", SourceContentHash = image.ContentSha256 };
        analysis = analysis with { Facts = new() { RunId = analysis.RunId, SourceContentHash = image.ContentSha256 } };
        await gallery.Vision.ApproveVisionAsync(image.Id, description, "", analysis.Model, analysis);
        return analysis;
    }

    private static async Task ExecuteSqlAsync(string root, string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={Path.Combine(root, "gallery.db")};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private sealed class ImportFixture : IAsyncDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("gallery-collection-import-").FullName;
        public string SourceRoot => Path.Combine(Root, "source");
        public string TargetRoot => Path.Combine(Root, "target");
        public GalleryScope Source { get; }
        public GalleryScope Target { get; }
        public string SourceRecovery { get; private set; } = "";

        public ImportFixture(CatalogBackend sourceBackend = CatalogBackend.Sqlite, CatalogBackend targetBackend = CatalogBackend.Sqlite)
        {
            Source = CreateScope(SourceRoot, sourceBackend);
            Target = CreateScope(TargetRoot, targetBackend);
        }

        public async Task InitializeAsync()
        {
            SourceRecovery = await Source.Vault.CreateVaultAsync(Passphrase, Passphrase);
            await Target.Vault.CreateVaultAsync(Passphrase, Passphrase);
        }

        public async Task ReopenSourceAsync()
        {
            await Source.Vault.OpenExistingVaultAsync(SourceRoot);
            await Source.Vault.UnlockWithPassphraseAsync(Passphrase);
        }

        private static GalleryScope CreateScope(string root, CatalogBackend backend) =>
            GalleryScope.Create(root, new GalleryRuntimeOptions { StateDirectory = root + "-state", CatalogBackend = backend }, new HttpClient());

        public async ValueTask DisposeAsync()
        {
            await Task.WhenAll(Source.CloseAndDisposeAsync(), Target.CloseAndDisposeAsync());
            Directory.Delete(Root, recursive: true);
        }
    }
}
