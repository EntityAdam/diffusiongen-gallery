using System.Security.Cryptography;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Microsoft.Data.Sqlite;

namespace Gallery.Tests;

public sealed class CollectionCatalogTests
{
    private const string SplitPassphrase = "a different gallery passphrase";

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task SplitMovesTheWholeCollectionToAnIndependentlyEncryptedGallery(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);
        await fixture.InitializeAsync();
        var source = fixture.Scope;
        var parent = Path.GetDirectoryName(source.Vault.VaultRoot)!;
        var media = Directory.CreateDirectory(Path.Combine(parent, "separate-media")).FullName;
        await source.Settings.SaveMediaStorageOptionsAsync(new() { MediaDirectory = media });
        var original = Path.Combine(parent, "original.png");
        var png = GalleryTests.MakePng();
        await File.WriteAllBytesAsync(original, png);
        var active = await source.Ingestion.ImportAsync(new MemoryStream(png), "original.png", parent, original);
        var trash = await source.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(17, 19)), "trash.png", parent);
        var other = await source.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(21, 25)), "other.png", parent);
        var collection = await source.Collections.CreateCollectionAsync("Series");
        var keep = await source.Collections.CreateCollectionAsync("Keep");
        var set = await source.Collections.CreateSetAsync(collection.Id, "Episodes");
        var emptySet = await source.Collections.CreateSetAsync(collection.Id, "Empty set");
        var keepSet = await source.Collections.CreateSetAsync(keep.Id, "Other set");
        await source.Collections.MoveMediaToSetAsync([trash.Id, active.Id], set.Id);
        await source.Collections.MoveMediaToSetAsync([other.Id], keepSet.Id);
        await source.Records.UpdateAsync(active.Id, edit => edit with { Tags = "scene", Rating = 4, IsFavorite = true });
        await source.Records.UpdateAsync(trash.Id, edit => edit with { IsMarkedForDeletion = true });
        var analysis = new VisionAnalysis
        {
            Json = """{"description":"A scene"}""",
            Model = "vision-model",
            SourceContentHash = active.ContentSha256
        };
        analysis = analysis with { Facts = new() { RunId = analysis.RunId, SourceContentHash = active.ContentSha256 } };
        await source.Vision.ApproveVisionAsync(active.Id, "A scene", "scene", analysis.Model, analysis);
        var activeBefore = (await source.Catalog.ListAsync()).Single(record => record.Id == active.Id);
        var sourceCiphertext = await File.ReadAllBytesAsync(active.StoredPath);
        var thumbnail = await source.Media.ThumbnailAsync(active.Id);

        var result = await source.Collections.SplitCollectionAsync(collection.Id, Path.Combine(parent, "shard"),
            SplitPassphrase, SplitPassphrase);

        Assert.True(result.RemovedFromSource, result.Warning);
        Assert.Null(result.Warning);
        Assert.Equal(2, result.MediaCount);
        Assert.Equal(source.Vault.VaultRoot, Path.Combine(parent, "vault"));
        Assert.Equal(other.Id, Assert.Single(await source.Catalog.ListAsync()).Id);
        Assert.Equal(keep.Id, Assert.Single((await source.Collections.LoadCollectionCatalogAsync()).Collections).Id);
        await source.DriveOperations.WaitForDriveOperationsAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.False(File.Exists(active.StoredPath));
        Assert.False(File.Exists(trash.StoredPath));
        Assert.True(File.Exists(other.StoredPath));
        Assert.Equal(png, await File.ReadAllBytesAsync(original));

        var target = GalleryScope.Create(result.Directory,
            new GalleryRuntimeOptions { StateDirectory = Path.Combine(parent, "shard-state") }, new HttpClient());
        await using var targetCleanup = target.CloseOnDispose();
        await target.Vault.UnlockWithRecoveryPhraseAsync(result.RecoveryPhrase);
        var targetCatalog = await target.Collections.LoadCollectionCatalogAsync();
        Assert.Equal(collection.Id, Assert.Single(targetCatalog.Collections).Id);
        Assert.Equal(new[] { set, emptySet }, targetCatalog.Sets.ToArray());
        var moved = (await target.Catalog.ListAsync()).OrderBy(record => record.SetOrder).ToArray();
        Assert.Equal(new[] { trash.Id, active.Id }, moved.Select(record => record.Id));
        Assert.True(moved[0].IsMarkedForDeletion);
        var movedActive = moved[1];
        Assert.Equal(activeBefore.Tags, movedActive.Tags);
        Assert.Equal(activeBefore.Rating, movedActive.Rating);
        Assert.True(movedActive.IsFavorite);
        Assert.Equal(activeBefore.SourcePath, movedActive.SourcePath);
        Assert.Equal(thumbnail, await target.Media.ThumbnailAsync(active.Id));
        Assert.Equal(analysis.RunId, (await target.Vision.ReadVisionAnalysisAsync(active.Id))?.RunId);
        Assert.StartsWith(Path.Combine(result.Directory, "images"), movedActive.StoredPath);
        var destinationCiphertext = await File.ReadAllBytesAsync(movedActive.StoredPath);
        Assert.False(sourceCiphertext.SequenceEqual(destinationCiphertext));
        await target.Ingestion.VerifyImportedAsync(active.Id);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task SplitWithMissingMediaLeavesSourceIntactAndCanRetryAtTheSameDestination(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);
        await fixture.InitializeAsync();
        var source = fixture.Scope;
        var parent = Path.GetDirectoryName(source.Vault.VaultRoot)!;
        var destination = Path.Combine(parent, "shard");
        var image = await source.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", parent);
        var healthy = await source.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(18, 24)), "healthy.png", parent);
        var collection = await source.Collections.CreateCollectionAsync("Series");
        var set = await source.Collections.CreateSetAsync(collection.Id, "Set");
        await source.Collections.MoveMediaToSetAsync([healthy.Id, image.Id], set.Id);
        var ciphertext = await File.ReadAllBytesAsync(image.StoredPath);
        File.Delete(image.StoredPath);

        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            source.Collections.SplitCollectionAsync(collection.Id, destination, SplitPassphrase, SplitPassphrase));

        Assert.False(Directory.Exists(destination));
        Assert.Empty(Directory.EnumerateDirectories(parent, ".gallery-split-*"));
        Assert.True(File.Exists(healthy.StoredPath));
        Assert.Equal(2, (await source.Catalog.ListAsync()).Count);
        Assert.Equal(collection.Id, Assert.Single((await source.Collections.LoadCollectionCatalogAsync()).Collections).Id);

        await File.WriteAllBytesAsync(image.StoredPath, ciphertext);
        var result = await source.Collections.SplitCollectionAsync(collection.Id, destination, SplitPassphrase, SplitPassphrase);
        Assert.True(result.RemovedFromSource, result.Warning);
        Assert.Empty(await source.Catalog.ListAsync());
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task SplitWithContentHashMismatchLeavesSourceIntactAndCanRetry(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);
        await fixture.InitializeAsync();
        var source = fixture.Scope;
        var parent = Path.GetDirectoryName(source.Vault.VaultRoot)!;
        var destination = Path.Combine(parent, "shard");
        var image = await source.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", parent);
        var collection = await source.Collections.CreateCollectionAsync("Series");
        var set = await source.Collections.CreateSetAsync(collection.Id, "Set");
        await source.Collections.MoveMediaToSetAsync([image.Id], set.Id);
        var originalCiphertext = await File.ReadAllBytesAsync(image.StoredPath);
        var key = await new VaultStore(source.Vault.VaultRoot).UnlockWithPassphraseAsync(TestVault.Passphrase);
        try
        {
            var differentImage = GalleryTests.MakePng(18, 24);
            await File.WriteAllBytesAsync(image.StoredPath, VaultCrypto.Encrypt(differentImage, key, $"image:{image.Id}"));
        }
        finally { CryptographicOperations.ZeroMemory(key); }

        var error = await Assert.ThrowsAsync<CryptographicException>(() =>
            source.Collections.SplitCollectionAsync(collection.Id, destination, SplitPassphrase, SplitPassphrase));

        Assert.Contains("does not match its catalog fingerprint", error.Message);
        Assert.False(Directory.Exists(destination));
        Assert.Empty(Directory.EnumerateDirectories(parent, ".gallery-split-*"));
        Assert.True(File.Exists(image.StoredPath));
        Assert.Equal(set.Id, Assert.Single(await source.Catalog.ListAsync()).SetId);
        Assert.Equal(collection.Id, Assert.Single((await source.Collections.LoadCollectionCatalogAsync()).Collections).Id);

        await File.WriteAllBytesAsync(image.StoredPath, originalCiphertext);
        var result = await source.Collections.SplitCollectionAsync(collection.Id, destination, SplitPassphrase, SplitPassphrase);
        Assert.True(result.RemovedFromSource, result.Warning);
    }

    [Fact]
    public async Task PublishedSplitRemainsOpenableWhenSourceRemovalRollsBack()
    {
        await using var fixture = new ServiceFixture(CatalogBackend.Sqlite);
        await fixture.InitializeAsync();
        var source = fixture.Scope;
        var parent = Path.GetDirectoryName(source.Vault.VaultRoot)!;
        var image = await source.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", parent);
        var collection = await source.Collections.CreateCollectionAsync("Series");
        var set = await source.Collections.CreateSetAsync(collection.Id, "Set");
        await source.Collections.MoveMediaToSetAsync([image.Id], set.Id);
        await using (var connection = new SqliteConnection($"Data Source={Path.Combine(source.Vault.VaultRoot, "gallery.db")};Pooling=False"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TRIGGER reject_split_cleanup BEFORE INSERT ON drive_operations
                WHEN NEW.kind = 'delete-file'
                BEGIN SELECT RAISE(ABORT, 'test cleanup failure'); END;
                """;
            await command.ExecuteNonQueryAsync();
        }

        var result = await source.Collections.SplitCollectionAsync(collection.Id, Path.Combine(parent, "shard"),
            SplitPassphrase, SplitPassphrase);

        Assert.False(result.RemovedFromSource);
        Assert.Contains("test cleanup failure", result.Warning);
        Assert.True(File.Exists(image.StoredPath));
        Assert.Equal(image.Id, Assert.Single(await source.Catalog.ListAsync()).Id);
        Assert.Equal(collection.Id, Assert.Single((await source.Collections.LoadCollectionCatalogAsync()).Collections).Id);
        var target = GalleryScope.Create(result.Directory,
            new GalleryRuntimeOptions { StateDirectory = Path.Combine(parent, "shard-state") }, new HttpClient());
        await using var targetCleanup = target.CloseOnDispose();
        await target.Vault.UnlockWithPassphraseAsync(SplitPassphrase);
        await target.Ingestion.VerifyImportedAsync(image.Id);
    }

    [Fact]
    public async Task SplitRejectsExistingAndNestedDestinationsAndSupportsEmptyCollections()
    {
        await using var fixture = new ServiceFixture(CatalogBackend.Sqlite);
        await fixture.InitializeAsync();
        var source = fixture.Scope;
        var parent = Path.GetDirectoryName(source.Vault.VaultRoot)!;
        var existing = Directory.CreateDirectory(Path.Combine(parent, "existing")).FullName;
        var sentinel = Path.Combine(existing, "keep.txt");
        await File.WriteAllTextAsync(sentinel, "keep");
        var collection = await source.Collections.CreateCollectionAsync("Empty");

        await Assert.ThrowsAsync<IOException>(() =>
            source.Collections.SplitCollectionAsync(collection.Id, existing, SplitPassphrase, SplitPassphrase));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            source.Collections.SplitCollectionAsync(collection.Id, Path.Combine(source.Vault.VaultRoot, "nested"),
                SplitPassphrase, SplitPassphrase));
        Assert.Equal("keep", await File.ReadAllTextAsync(sentinel));

        var result = await source.Collections.SplitCollectionAsync(collection.Id, Path.Combine(parent, "shard"),
            SplitPassphrase, SplitPassphrase);
        Assert.True(result.RemovedFromSource, result.Warning);
        Assert.Equal(0, result.MediaCount);
        Assert.Empty((await source.Collections.LoadCollectionCatalogAsync()).Collections);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task CollectionCommandsUseTheSelectedVaultAfterSwitching(CatalogBackend backend)
    {
        await using var source = new ServiceFixture(backend);
        await using var destination = new ServiceFixture(backend);
        await source.InitializeAsync();
        var sourceRoot = source.Scope.Vault.VaultRoot;
        var sourceCollection = await source.Scope.Collections.CreateCollectionAsync("Source");
        await destination.InitializeAsync();
        var destinationCollection = await destination.Scope.Collections.CreateCollectionAsync("Destination");
        var destinationRoot = destination.Scope.Vault.VaultRoot;
        await destination.Scope.Vault.CloseVaultAsync();

        await source.Scope.Vault.OpenExistingVaultAsync(destinationRoot);
        await source.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
        var catalog = await source.Scope.Collections.LoadCollectionCatalogAsync();
        Assert.Equal(destinationCollection.Id, Assert.Single(catalog.Collections).Id);
        await source.Scope.Collections.RenameCollectionAsync(destinationCollection.Id, "Renamed");

        await source.Scope.Vault.OpenExistingVaultAsync(sourceRoot);
        await source.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
        catalog = await source.Scope.Collections.LoadCollectionCatalogAsync();
        Assert.Equal(sourceCollection, Assert.Single(catalog.Collections));

        await destination.Scope.Vault.OpenExistingVaultAsync(destinationRoot);
        await destination.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
        catalog = await destination.Scope.Collections.LoadCollectionCatalogAsync();
        Assert.Equal("Renamed", Assert.Single(catalog.Collections).Name);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task UndoCannotReplaceAnotherVaultsCollectionCatalog(CatalogBackend backend)
    {
        await using var source = new ServiceFixture(backend);
        await using var destination = new ServiceFixture(backend);
        await source.InitializeAsync();
        await destination.InitializeAsync();
        var sourceCollection = await source.Scope.Collections.CreateCollectionAsync("Source");
        var undo = (await source.Scope.Collections.RenameCollectionAsync(sourceCollection.Id, "Source renamed")).UndoState;
        var destinationCollection = await destination.Scope.Collections.CreateCollectionAsync("Destination");
        await destination.Scope.Collections.RenameCollectionAsync(destinationCollection.Id, "Destination renamed");

        await Assert.ThrowsAsync<InvalidOperationException>(() => destination.Scope.Collections.UndoCollectionChangeAsync(undo));

        Assert.Equal("Destination renamed", Assert.Single((await destination.Scope.Collections.LoadCollectionCatalogAsync()).Collections).Name);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task FailedDestinationMoveLeavesNoContainersAndExistingDestinationsAreReused(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);
        await fixture.InitializeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Scope.Collections.MoveMediaToDestinationAsync(["missing"], "New", "Set"));
        var empty = await fixture.Scope.Collections.LoadCollectionCatalogAsync();
        Assert.Empty(empty.Collections);
        Assert.Empty(empty.Sets);
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(17, 19)), "second.png", "folder");
        var moved = await fixture.Scope.Collections.MoveMediaToDestinationAsync([first.Id], "New", "Set");
        var reused = await fixture.Scope.Collections.MoveMediaToDestinationAsync([second.Id], " new ", " SET ");
        Assert.Single(reused.UpdatedCatalog.Collections);
        Assert.Single(reused.UpdatedCatalog.Sets);
        Assert.Equal(moved.UpdatedCatalog.Sets[0].Id, reused.UpdatedCatalog.Sets[0].Id);
        Assert.All(await fixture.Scope.Catalog.ListAsync(), image => Assert.Equal(moved.UpdatedCatalog.Sets[0].Id, image.SetId));
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task DestinationMoveIgnoresInvalidNamesWhenBothDestinationIdsAreProvided(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);
        await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        var collection = await fixture.Scope.Collections.CreateCollectionAsync("Collection");
        var set = await fixture.Scope.Collections.CreateSetAsync(collection.Id, "Set");

        await fixture.Scope.Collections.MoveMediaToDestinationAsync([image.Id], "\n", "\n", collection.Id, set.Id);

        Assert.Equal(set.Id, Assert.Single(await fixture.Scope.Catalog.ListAsync()).SetId);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task EmptyHierarchySurvivesReopeningAndNamesAreUniqueWithinParents(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);await fixture.InitializeAsync();
        var first = await fixture.Scope.Collections.CreateCollectionAsync("Series");
        var other = await fixture.Scope.Collections.CreateCollectionAsync("Portraits");
        var set = await fixture.Scope.Collections.CreateSetAsync(first.Id, "Season 1");
        await fixture.Scope.Collections.CreateSetAsync(other.Id, "Season 1");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Collections.CreateCollectionAsync(" series "));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Collections.CreateSetAsync(first.Id, "SEASON 1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Collections.CreateSetAsync("missing", "Invalid"));
        var vault = fixture.Scope.Vault.VaultRoot;await fixture.Scope.Vault.CloseVaultAsync();await fixture.Scope.Vault.OpenExistingVaultAsync(vault);await fixture.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
        var catalog = await fixture.Scope.Collections.LoadCollectionCatalogAsync();
        Assert.Equal(2, catalog.Collections.Length);Assert.Contains(catalog.Sets, item => item.Id == set.Id);Assert.Empty(await fixture.Scope.Catalog.ListAsync());
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task MovesReplaceOwnershipAndUndoPreservesLaterTagAndRatingEdits(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        var a = await fixture.Scope.Collections.CreateCollectionAsync("A");var b = await fixture.Scope.Collections.CreateCollectionAsync("B");
        var sa = await fixture.Scope.Collections.CreateSetAsync(a.Id, "First");var sb = await fixture.Scope.Collections.CreateSetAsync(b.Id, "Second");
        await fixture.Scope.Collections.MoveMediaToSetAsync([image.Id], sa.Id);
        var moved = await fixture.Scope.Collections.MoveMediaToSetAsync([image.Id, image.Id], sb.Id);
        var updated = Assert.Single(await fixture.Scope.Catalog.ListAsync());Assert.Equal(sb.Id, updated.SetId);Assert.Equal(new[] { "B" }, updated.Collections.ToArray());
        await fixture.Scope.Records.UpdateAsync(image.Id, edit => edit with { Tags = "later", Rating = 5 });
        await fixture.Scope.Collections.UndoCollectionChangeAsync(moved.UndoState);
        updated = Assert.Single(await fixture.Scope.Catalog.ListAsync());Assert.Equal(sa.Id, updated.SetId);Assert.Equal("later", updated.Tags);Assert.Equal(5, updated.Rating);
        Assert.Equal(new[] { "A" }, updated.Collections.ToArray());
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Collections.UndoCollectionChangeAsync(moved.UndoState));
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task DeleteCollectionReturnsMediaToInboxAndUndoRestoresHierarchy(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        await fixture.Scope.Records.UpdateAsync(image.Id, edit => edit with { Tags = "safe", Rating = 4, IsFavorite = true });
        var collection = await fixture.Scope.Collections.CreateCollectionAsync("Series");var set = await fixture.Scope.Collections.CreateSetAsync(collection.Id, "First");
        await fixture.Scope.Collections.MoveMediaToSetAsync([image.Id], set.Id);
        var deleted = await fixture.Scope.Collections.DeleteContainerAsync(collection.Id, false);
        Assert.Empty(deleted.UpdatedCatalog.Collections);Assert.Empty(deleted.UpdatedCatalog.Sets);
        var unorganized = Assert.Single(await fixture.Scope.Catalog.ListAsync());Assert.Null(unorganized.SetId);Assert.Empty(unorganized.Collections);Assert.Equal("safe", unorganized.Tags);Assert.Equal(4, unorganized.Rating);Assert.True(unorganized.IsFavorite);
        Assert.True(File.Exists(unorganized.StoredPath));
        await fixture.Scope.Collections.UndoCollectionChangeAsync(deleted.UndoState);
        Assert.Equal(set.Id, Assert.Single(await fixture.Scope.Catalog.ListAsync()).SetId);Assert.Single((await fixture.Scope.Collections.LoadCollectionCatalogAsync()).Collections);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task RenameAndSetMoveCascadeWithoutChangingTagsAndMissingBatchMemberRollsBack(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        var a = await fixture.Scope.Collections.CreateCollectionAsync("Old");var b = await fixture.Scope.Collections.CreateCollectionAsync("Other");var set = await fixture.Scope.Collections.CreateSetAsync(a.Id, "First");
        await fixture.Scope.Collections.MoveMediaToSetAsync([image.Id], set.Id);
        await fixture.Scope.Settings.SaveViewAsync("Saved", new GalleryFilter { Collection = "Old" });
        await fixture.Scope.Settings.SaveViewAsync("Already renamed", new GalleryFilter { Collection = "Renamed", CommaSeparatedTagNames = "preserved" });
        var renamed = await fixture.Scope.Collections.RenameCollectionAsync(a.Id, "Renamed");
        Assert.Equal("Renamed", Assert.Single(await fixture.Scope.Catalog.ListAsync()).Collections[0]);        Assert.Equal("Renamed", Assert.Single(await fixture.Scope.Settings.LoadViewsAsync(), view => view.Name == "Saved").GalleryFilter.Collection);
        await fixture.Scope.Settings.SaveViewAsync("Saved", new GalleryFilter { Collection = "Renamed", CommaSeparatedTagNames = "updated", MinRating = 4 });
        await fixture.Scope.Collections.UndoCollectionChangeAsync(renamed.UndoState);
        var views = await fixture.Scope.Settings.LoadViewsAsync();
        Assert.Equal("Old", Assert.Single(views, view => view.Name == "Saved").GalleryFilter.Collection);
        Assert.Equal("updated", Assert.Single(views, view => view.Name == "Saved").GalleryFilter.CommaSeparatedTagNames);
        Assert.Equal(4, Assert.Single(views, view => view.Name == "Saved").GalleryFilter.MinRating);
        Assert.Equal("Renamed", Assert.Single(views, view => view.Name == "Already renamed").GalleryFilter.Collection);
        await fixture.Scope.Collections.RenameCollectionAsync(a.Id, "Renamed");
        await fixture.Scope.Collections.MoveSetAsync(set.Id, b.Id);Assert.Equal("Other", Assert.Single(await fixture.Scope.Catalog.ListAsync()).Collections[0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Collections.MoveMediaToSetAsync([image.Id, "missing"], null));
        Assert.Equal(set.Id, Assert.Single(await fixture.Scope.Catalog.ListAsync()).SetId);
        await fixture.Scope.Collections.DeleteContainerAsync(set.Id, true);Assert.Null(Assert.Single(await fixture.Scope.Catalog.ListAsync()).SetId);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task UndoRenameRejectsSavedViewCollectionChangesMadeAfterRename(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);
        await fixture.InitializeAsync();
        var collection = await fixture.Scope.Collections.CreateCollectionAsync("Old");
        await fixture.Scope.Settings.SaveViewAsync("Saved", new GalleryFilter { Collection = "Old" });
        var renamed = await fixture.Scope.Collections.RenameCollectionAsync(collection.Id, "Renamed");
        await fixture.Scope.Settings.SaveViewAsync("Saved", new GalleryFilter { Collection = "Other" });

        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Collections.UndoCollectionChangeAsync(renamed.UndoState));

        Assert.Equal("Renamed", Assert.Single((await fixture.Scope.Collections.LoadCollectionCatalogAsync()).Collections).Name);
        Assert.Equal("Other", Assert.Single(await fixture.Scope.Settings.LoadViewsAsync()).GalleryFilter.Collection);
    }

    [Fact]
    public void PathOfReportsSetAndParentIdsWhenTheParentCollectionIsMissing()
    {
        var catalog = new CollectionCatalog([], [new("set-id", "missing-collection-id", "Set", 0)]);
        var image = new ImageRecord { Id = "media-id", Name = "image.png", Sha256 = new string('A', 64), SetId = "set-id" };

        var exception = Assert.Throws<InvalidOperationException>(() => catalog.PathOf(image));

        Assert.Contains("set-id", exception.Message);
        Assert.Contains("missing-collection-id", exception.Message);
        Assert.Contains("no matches", exception.Message);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task LegacySingleMembershipMigratesAndAmbiguousMembershipIsPreservedForReview(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);await fixture.InitializeAsync();
        var one = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "one.png", "folder");
        var many = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4,4)), "many.png", "folder");
        await fixture.Scope.Records.UpdateAsync(one.Id, edit => edit with { Collections = ["Series"] });
        await fixture.Scope.Records.UpdateAsync(many.Id, edit => edit with { Collections = ["Series", "Portraits"] });
        var catalog = await fixture.Scope.Collections.LoadCollectionCatalogAsync();var records = await fixture.Scope.Catalog.ListAsync();
        var single = records.Single(image => image.Id == one.Id);Assert.NotNull(single.SetId);Assert.EndsWith("/ Imported media", catalog.PathOf(single));
        var ambiguous = records.Single(image => image.Id == many.Id);Assert.Null(ambiguous.SetId);Assert.Empty(ambiguous.Collections);Assert.Equal(new[] { "Series", "Portraits" }, ambiguous.LegacyCollections.ToArray());
        await fixture.Scope.Collections.MoveMediaToSetAsync([many.Id], single.SetId);Assert.Empty((await fixture.Scope.Catalog.ListAsync()).Single(image => image.Id == many.Id).LegacyCollections);
        Assert.Equal(catalog.Collections.Length, (await fixture.Scope.Collections.LoadCollectionCatalogAsync()).Collections.Length);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task SequenceAndSetOrderingAreDeterministic(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);await fixture.InitializeAsync();
        var a = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "one.png", "folder");var b = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4,4)), "two.png", "folder");
        var collection = await fixture.Scope.Collections.CreateCollectionAsync("Series");var first = await fixture.Scope.Collections.CreateSetAsync(collection.Id, "First");var second = await fixture.Scope.Collections.CreateSetAsync(collection.Id, "Second");
        await fixture.Scope.Collections.ReorderSetAsync(second.Id, -1);Assert.Equal(second.Id, (await fixture.Scope.Collections.LoadCollectionCatalogAsync()).Sets.OrderBy(set => set.Order).First().Id);
        await fixture.Scope.Collections.MoveMediaToSetAsync([b.Id, a.Id], first.Id);Assert.Equal(new[] { b.Id, a.Id }, (await fixture.Scope.Catalog.ListAsync()).OrderBy(image => image.SetOrder).Select(image => image.Id));
        await fixture.Scope.Collections.ReorderMediaAsync(first.Id, a.Id, -1);Assert.Equal(a.Id, (await fixture.Scope.Catalog.ListAsync()).OrderBy(image => image.SetOrder).First().Id);
    }

    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task AdapterRollsBackEntireHierarchyTransactionWhenARecordIsMissing(CatalogBackend backend)
    {
        var root = Path.Combine(Path.GetTempPath(), "collection-atomic-" + Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            IGalleryStore store = new GalleryStoreFactory().Create(root, backend);await store.InitializeAsync(key);await using var operation = await store.OpenOperationAsync(key);
            var image = new ImageRecord { Id = "exists", Name = "sample", Sha256 = new string('A',64) };using var thumbnail = new ImageThumbnail([1,2,3]);await store.InsertAsync(image, thumbnail, key);
            await store.CommitCollectionCatalogAsync([], CollectionCatalog.Empty, null, key);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CommitCollectionCatalogAsync([image with { SetId = "set" }, image with { Id = "missing", SetId = "set" }], new([new("collection", "New", DateTimeOffset.UtcNow)], [new("set", "collection", "Set", 0)]), null, key));
            Assert.Null((await store.ReadRecordAsync(image.Id, key)).SetId);Assert.Empty((await store.ReadSettingsAsync<CollectionCatalog>(CollectionCatalog.SettingId, CollectionCatalog.SettingPurpose, key))!.Collections);
        }
        finally { CryptographicOperations.ZeroMemory(key);Directory.Delete(root,true); }
    }
    [Theory]
    [InlineData(CatalogBackend.Sqlite)]
    [InlineData(CatalogBackend.Turso)]
    public async Task LegacyEditCannotBypassSingleDestinationAfterHierarchyIsInitialized(CatalogBackend backend)
    {
        await using var fixture = new ServiceFixture(backend);await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "one.png", "folder");
        var collection = await fixture.Scope.Collections.CreateCollectionAsync("Collection");
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Records.UpdateAsync(image.Id, edit => edit with { Collections = ["Other"] }));
        var set = await fixture.Scope.Collections.CreateSetAsync(collection.Id, "Set");await fixture.Scope.Collections.MoveMediaToSetAsync([image.Id], set.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Records.UpdateAsync(image.Id, edit => edit with { Collections = ["Other"] }));
        Assert.Equal(set.Id, Assert.Single(await fixture.Scope.Catalog.ListAsync()).SetId);
    }

    private sealed class ServiceFixture : IAsyncDisposable
    {
        private readonly string root = Path.Combine(TemporaryRoot(), "tag-library-" + Guid.NewGuid().ToString("N"));
        private static string TemporaryRoot()
        {
            string path = Path.GetTempPath();
            return OperatingSystem.IsMacOS() && path.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + path : path;
        }
        public GalleryScope Scope { get; }
        public ServiceFixture(CatalogBackend backend, HttpClient? client = null) => Scope = GalleryScope.Create(Path.Combine(root, "vault"),
            new GalleryRuntimeOptions { CatalogBackend = backend, StateDirectory = Path.Combine(root, "state") }, client ?? new HttpClient());
        public Task<string> InitializeAsync() => Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        public async ValueTask DisposeAsync()
        {
            await Scope.CloseAndDisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}
