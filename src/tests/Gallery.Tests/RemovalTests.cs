using Gallery.Core.Features.Media.Removal.Managers;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Models;

namespace Gallery.Tests;

[Trait("Category", "acceptance")]
public sealed class RemovalTests
{
    [Fact]
    public async Task Listing_WhenRemovalIsInterrupted_ThenReadsCatalogAndThumbnailWithoutTouchingStaging()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await ImportRecoveryImageAsync(fixture, false);
        var stagedPath = record.StoredPath + ".removing-" + record.Id;
        File.Move(record.StoredPath, stagedPath);
        var orphanDirectory = Path.Combine(fixture.Root, "images", "unrelated-shard");
        Directory.CreateDirectory(orphanDirectory);
        var orphanPath = Path.Combine(orphanDirectory, "orphan.dpng.removing-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllBytesAsync(orphanPath, [1, 2, 3]);

        // Act - browse without running recovery
        var records = await fixture.Scope.Catalog.ListAsync();
        var thumbnail = await fixture.Scope.Media.ThumbnailAsync(record.Id);

        // Assert
        Assert.Equal(record.Id, Assert.Single(records).Id);
        Assert.StartsWith("data:image/png;base64,", thumbnail);
        Assert.True(File.Exists(stagedPath));
        Assert.False(File.Exists(record.StoredPath));
        Assert.True(File.Exists(orphanPath));

        // Act - start and await background recovery
        await fixture.Scope.Catalog.LoadAsync();
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();

        // Assert
        Assert.True(File.Exists(record.StoredPath));
        Assert.False(File.Exists(stagedPath));
        Assert.False(File.Exists(orphanPath));
    }

    [Fact]
    public async Task Listing_WhenStagedCopiesConflict_ThenCanBrowseWhileBackgroundRecoveryReportsConflict()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await ImportRecoveryImageAsync(fixture, false);
        var stagedPath = record.StoredPath + ".removing-" + record.Id;
        File.Copy(record.StoredPath, stagedPath);
        var conflictingPath = record.StoredPath + ".removing-" + Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(conflictingPath, [1, 2, 3]);

        // Act - listing stays available before recovery
        var listedRecords = await fixture.Scope.Catalog.ListAsync();

        // Assert
        Assert.Equal(record.Id, Assert.Single(listedRecords).Id);

        // Act - loading returns the catalog while background recovery reconciles staging
        var loadedRecords = await fixture.Scope.Catalog.LoadAsync();
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();

        // Assert
        Assert.Equal(record.Id, Assert.Single(loadedRecords).Id);
        Assert.True(File.Exists(record.StoredPath));
        Assert.False(File.Exists(stagedPath));
        Assert.True(File.Exists(conflictingPath));
        Assert.Equal(1, fixture.Scope.DriveOperations.DriveQueueStatus.Failed);
    }

    // Recovery preserves catalogued media for both staging formats and storage locations.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Recovery_WhenRemovalIsInterrupted_ThenRestoresCurrentAndLegacyCiphertextAtItsCataloguedPath(
        bool imageWasMoved, bool stagingUsesLegacyIdentity)
    {
        // Arrange
        using var testVault = new TestVault();
        await testVault.InitializeAsync();
        var imageRecord = await ImportRecoveryImageAsync(testVault, imageWasMoved);
        var stagingIdentity = stagingUsesLegacyIdentity ? Guid.NewGuid().ToString("N") : imageRecord.Id;
        var stagedPath = imageRecord.StoredPath + ".removing-" + stagingIdentity;
        var expectedCiphertext = await File.ReadAllBytesAsync(imageRecord.StoredPath);
        File.Move(imageRecord.StoredPath, stagedPath);

        // Act
        var imageRecords = await testVault.Scope.Catalog.LoadAsync();
        await testVault.Scope.DriveOperations.WaitForDriveOperationsAsync();
        var actualCiphertext = await File.ReadAllBytesAsync(imageRecord.StoredPath);
        var stagedFileExists = File.Exists(stagedPath);
        await testVault.Scope.Ingestion.VerifyImportedAsync(imageRecord.Id);

        // Assert
        Assert.Equal(imageRecord.Id, Assert.Single(imageRecords).Id);
        Assert.Equal(imageRecord.StoredPath, imageRecords[0].StoredPath);
        Assert.Equal(expectedCiphertext, actualCiphertext);
        Assert.False(stagedFileExists);
    }

    // Background recovery restores interrupted staging; a later removal then deletes catalog and ciphertext together.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Removal_WhenInterruptedRemovalWasRecovered_ThenDeletesCiphertextAndCatalogTogether(
        bool imageWasMoved, bool stagingUsesLegacyIdentity)
    {
        // Arrange
        using var testVault = new TestVault();
        await testVault.InitializeAsync();
        var imageRecord = await ImportRecoveryImageAsync(testVault, imageWasMoved);
        await testVault.Scope.Records.UpdateAsync(imageRecord.Id, imageRecordEdit => imageRecordEdit with { IsMarkedForDeletion = true });
        var stagingIdentity = stagingUsesLegacyIdentity ? Guid.NewGuid().ToString("N") : imageRecord.Id;
        var stagedPath = imageRecord.StoredPath + ".removing-" + stagingIdentity;
        File.Move(imageRecord.StoredPath, stagedPath);
        await testVault.Scope.Catalog.LoadAsync();
        await testVault.Scope.DriveOperations.WaitForDriveOperationsAsync();
        var removalItems = await testVault.Scope.MediaMaintenance.PrepareRemovalAsync([imageRecord.Id]);

        // Act
        var removalResults = new List<RemovalResult>();
        var removalError = await Record.ExceptionAsync(() => testVault.Scope.MediaMaintenance.RemoveAsync(
            removalItems, removalResults.Add));
        await testVault.Scope.DriveOperations.WaitForDriveOperationsAsync();
        var storedFileExists = File.Exists(imageRecord.StoredPath);
        var stagedFileExists = File.Exists(stagedPath);
        var imageRecords = await testVault.Scope.Catalog.ListAsync();

        // Assert
        Assert.Null(removalError);
        var removalResult = Assert.Single(removalResults);
        Assert.Equal(imageRecord.Id, removalResult.Id);
        Assert.True(removalResult.WasRemoved);
        Assert.Null(removalResult.ErrorMessage);
        Assert.False(storedFileExists);
        Assert.False(stagedFileExists);
        Assert.Empty(imageRecords);
    }

    // Recovery reconciles equal copies, but preserves every copy when their bytes disagree.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_WhenMultipleStagedCopiesAgree_ThenRestoresOneAndRemovesOnlyDuplicates(bool imageWasMoved)
    {
        // Arrange
        using var testVault = new TestVault();
        await testVault.InitializeAsync();
        var imageRecord = await ImportRecoveryImageAsync(testVault, imageWasMoved);
        var expectedCiphertext = await File.ReadAllBytesAsync(imageRecord.StoredPath);
        var currentStagedPath = imageRecord.StoredPath + ".removing-" + imageRecord.Id;
        var legacyStagedPath = imageRecord.StoredPath + ".removing-" + Guid.NewGuid().ToString("N");
        File.Copy(imageRecord.StoredPath, legacyStagedPath);
        File.Move(imageRecord.StoredPath, currentStagedPath);

        // Act
        var imageRecords = await testVault.Scope.Catalog.LoadAsync();
        await testVault.Scope.DriveOperations.WaitForDriveOperationsAsync();
        var actualCiphertext = await File.ReadAllBytesAsync(imageRecord.StoredPath);
        var currentStageExists = File.Exists(currentStagedPath);
        var legacyStageExists = File.Exists(legacyStagedPath);

        // Assert
        Assert.Equal(imageRecord.Id, Assert.Single(imageRecords).Id);
        Assert.Equal(expectedCiphertext, actualCiphertext);
        Assert.False(currentStageExists);
        Assert.False(legacyStageExists);
    }

    // Only an authentic ciphertext is restored; a conflicting copy is preserved and reported as a failed operation.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_WhenStagedCopiesConflict_ThenRestoresTheAuthenticCopyAndPreservesTheOther(bool imageWasMoved)
    {
        // Arrange
        using var testVault = new TestVault();
        await testVault.InitializeAsync();
        var imageRecord = await ImportRecoveryImageAsync(testVault, imageWasMoved);
        var expectedCiphertext = await File.ReadAllBytesAsync(imageRecord.StoredPath);
        byte[] conflictingCiphertext = [1, 2, 3];
        var currentStagedPath = imageRecord.StoredPath + ".removing-" + imageRecord.Id;
        var legacyStagedPath = imageRecord.StoredPath + ".removing-" + Guid.NewGuid().ToString("N");
        await File.WriteAllBytesAsync(legacyStagedPath, conflictingCiphertext);
        File.Move(imageRecord.StoredPath, currentStagedPath);
        var expectedCatalogPayload = await testVault.RawStore.ReadRecordAsync(imageRecord.Id);

        // Act
        await testVault.Scope.Catalog.LoadAsync();
        await testVault.Scope.DriveOperations.WaitForDriveOperationsAsync();
        var storedCiphertext = await File.ReadAllBytesAsync(imageRecord.StoredPath);
        var legacyCiphertext = await File.ReadAllBytesAsync(legacyStagedPath);
        var catalogPayload = await testVault.RawStore.ReadRecordAsync(imageRecord.Id);

        // Assert
        Assert.Equal(expectedCiphertext, storedCiphertext);
        Assert.False(File.Exists(currentStagedPath));
        Assert.Equal(conflictingCiphertext, legacyCiphertext);
        Assert.Equal(expectedCatalogPayload, catalogPayload);
        Assert.Equal(1, testVault.Scope.DriveOperations.DriveQueueStatus.Failed);
    }

    [Fact]
    public async Task Removal_WhenReceiptObserverClearsThePlan_ThenRemovesTheCapturedSelectionOnce()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(20, 10)), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(21, 10)), "second.png", "folder");
        await fixture.Scope.Records.UpdateManyAsync([first.Id, second.Id], image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([first.Id, second.Id, first.Id]);
        string[] expectedIds = [first.Id, second.Id];
        var receipts = new List<RemovalResult>();

        // Act
        await fixture.Scope.MediaMaintenance.RemoveAsync(plan, receipt =>
        {
            receipts.Add(receipt);
            plan.Clear();
        });
        var remaining = await fixture.Scope.Catalog.ListAsync();

        // Assert
        Assert.Equal(expectedIds, receipts.Select(receipt => receipt.Id));
        Assert.All(receipts, receipt => Assert.True(receipt.WasRemoved));
        Assert.Empty(remaining);
    }

    [Fact]
    public async Task Removal_WhenReceiptObserverReadsCatalogAndWaitsForDrive_ThenContinuesInReceiptOrder()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(20, 10)), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(21, 10)), "second.png", "folder");
        await fixture.Scope.Records.UpdateManyAsync([first.Id, second.Id], image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([first.Id, second.Id]);
        var receipts = new List<RemovalResult>();

        await Task.Run(() => fixture.Scope.MediaMaintenance.RemoveAsync(plan, receipt =>
            {
                receipts.Add(receipt);
                fixture.Scope.DriveOperations.WaitForDriveOperationsAsync().GetAwaiter().GetResult();
                var remaining = fixture.Scope.Catalog.ListAsync().GetAwaiter().GetResult();
                Assert.Empty(remaining);
                Assert.False(File.Exists(receipt.Id == first.Id ? first.StoredPath : second.StoredPath));
            })).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal([first.Id, second.Id], receipts.Select(receipt => receipt.Id));
        Assert.All(receipts, receipt => Assert.True(receipt.WasRemoved));
    }

    [Fact]
    public async Task Removal_WhenReceiptObserverThrows_ThenStartsCommittedDriveWorkAndReportsEntireBatch()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(20, 10)), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(21, 10)), "second.png", "folder");
        await fixture.Scope.Records.UpdateManyAsync([first.Id, second.Id], image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([first.Id, second.Id]);
        var observed = new List<string>();
        var callbackError = new InvalidOperationException("observer failed");

        var thrown = await Assert.ThrowsAsync<AggregateException>(() => fixture.Scope.MediaMaintenance.RemoveAsync(
            plan, receipt =>
            {
                observed.Add(receipt.Id);
                if (receipt.Id == first.Id) throw callbackError;
            }));
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Same(callbackError, Assert.Single(thrown.InnerExceptions));
        Assert.Equal([first.Id, second.Id], observed);
        Assert.Empty(await fixture.Scope.Catalog.ListAsync());
        Assert.False(File.Exists(first.StoredPath));
        Assert.False(File.Exists(second.StoredPath));
    }

    [Fact]
    public async Task Removal_WhenItemObserverAndQueueFail_ThenReleasesGateAndReportsFailuresInOrder()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(20, 10)), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(21, 10)), "second.png", "folder");
        await fixture.Scope.Records.UpdateManyAsync([first.Id, second.Id], image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([first.Id, second.Id]);
        await fixture.Scope.Records.UpdateAsync(first.Id, image => image with { IsMarkedForDeletion = false });
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();
        var events = new List<string>();
        var queueFailure = new IOException("queue failed");
        var observerFailure = new InvalidOperationException("observer failed");
        var manager = new RemovalManager(new GalleryLifetime(fixture.Store, fixture.Vault), fixture.Session, () =>
        {
            Assert.Equal(1, fixture.Store.Gate.CurrentCount);
            events.Add("queue");
            throw queueFailure;
        });
        var receipts = new List<RemovalResult>();

        var error = await Assert.ThrowsAsync<AggregateException>(() => manager.RemoveAsync(
            plan, receipt =>
            {
                Assert.Equal(1, fixture.Store.Gate.CurrentCount);
                events.Add(receipt.Id);
                receipts.Add(receipt);
                if (receipt.Id == first.Id) throw observerFailure;
            }));

        Assert.Equal(["queue", first.Id, second.Id], events);
        Assert.False(receipts[0].WasRemoved);
        Assert.True(receipts[1].WasRemoved);
        Assert.Same(receipts[0].RemovalFailure!.Exception, error.InnerExceptions[0]);
        Assert.Same(observerFailure, error.InnerExceptions[1]);
        Assert.Same(queueFailure, error.InnerExceptions[2]);
        Assert.Equal(first.Id, Assert.Single(await fixture.Scope.Catalog.ListAsync()).Id);
    }

    [Fact]
    public async Task Removal_WhenOnlyQueueStartFails_ThenDeliversReceiptsAndRethrowsTheSameException()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        await fixture.Scope.Records.UpdateAsync(image.Id, record => record with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([image.Id]);
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();
        var queueFailure = new IOException("queue failed");
        var events = new List<string>();
        var manager = new RemovalManager(new GalleryLifetime(fixture.Store, fixture.Vault), fixture.Session, () =>
        {
            Assert.Equal(1, fixture.Store.Gate.CurrentCount);
            events.Add("queue");
            throw queueFailure;
        });
        var receipts = new List<RemovalResult>();

        var error = await Assert.ThrowsAsync<IOException>(() => manager.RemoveAsync(
            plan, receipt =>
            {
                Assert.Equal(1, fixture.Store.Gate.CurrentCount);
                events.Add(receipt.Id);
                receipts.Add(receipt);
            }));

        Assert.Same(queueFailure, error);
        Assert.Equal(["queue", image.Id], events);
        Assert.True(Assert.Single(receipts).WasRemoved);
        Assert.Empty(await fixture.Scope.Catalog.ListAsync());
    }

    [Fact]
    public async Task Removal_WhenLaterRecordIsInvalid_ThenReleasesGateAndKeepsTheOriginalFailure()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(20, 10)), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(21, 10)), "second.png", "folder");
        await fixture.Scope.Records.UpdateManyAsync([first.Id, second.Id], image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([first.Id, second.Id]);
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();
        await fixture.RawStore.UpdateAsync(second.Id, VaultCrypto.Encrypt("{"u8, fixture.Session.Key, $"record:{second.Id}"));
        var queueCalls = 0;
        var manager = new RemovalManager(new GalleryLifetime(fixture.Store, fixture.Vault), fixture.Session, () =>
        {
            Assert.Equal(1, fixture.Store.Gate.CurrentCount);
            queueCalls++;
            throw new IOException("queue failed");
        });
        var receipts = new List<RemovalResult>();

        await Assert.ThrowsAsync<System.Text.Json.JsonException>(() => manager.RemoveAsync(
            plan, receipts.Add));

        Assert.Equal(1, queueCalls);
        Assert.Equal(1, fixture.Store.Gate.CurrentCount);
        Assert.Empty(receipts);
        await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.RawStore.ReadRecordAsync(first.Id));
    }

    private static async Task<ImageRecord> ImportRecoveryImageAsync(TestVault testVault, bool imageWasMoved)
    {
        var imageRecord = await testVault.Scope.Ingestion.ImportAsync(
            new MemoryStream(GalleryTests.MakePng()), "image.png", "browser-folder");
        if (!imageWasMoved) return imageRecord;
        var destinationFolder = Path.Combine(testVault.Root, "moved-images");
        Directory.CreateDirectory(destinationFolder);
        await testVault.Scope.MediaMaintenance.MoveAsync(imageRecord.Id, destinationFolder, "moved");
        await testVault.Scope.DriveOperations.WaitForDriveOperationsAsync();
        return imageRecord with { StoredPath = Path.Combine(destinationFolder, "moved.dpng") };
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("modified")]
    [InlineData("missing")]
    [InlineData("directory")]
    public async Task Removal_WhenSourceStatusVaries_ThenDeletesOnlyTheGalleryCopy(string sourceStatus)
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var source = Path.Combine(fixture.Root, "source.png");
        var bytes = GalleryTests.MakePng();
        await File.WriteAllBytesAsync(source, bytes);
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(bytes), "source.png", fixture.Root, source);
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { IsMarkedForDeletion = true });
        if (sourceStatus == "directory")
        {
            File.Delete(source);
            Directory.CreateDirectory(source);
        }

        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([record.Id]);
        if (sourceStatus == "missing") File.Delete(source);
        if (sourceStatus == "modified")
        {
            bytes = GalleryTests.MakePng(40, 20);
            await File.WriteAllBytesAsync(source, bytes);
        }

        var results = new List<RemovalResult>();
        await fixture.Scope.MediaMaintenance.RemoveAsync(plan, results.Add);
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();

        var result = Assert.Single(results);
        Assert.True(result.WasRemoved);
        Assert.Null(result.ErrorMessage);
        if (sourceStatus == "directory")
            Assert.True(Directory.Exists(source));
        else if (sourceStatus == "missing")
            Assert.False(File.Exists(source));
        else
            Assert.Equal(bytes, await File.ReadAllBytesAsync(source));
        Assert.False(File.Exists(Path.Combine(fixture.Root, record.Id + ".png")));
        Assert.False(File.Exists(record.StoredPath));
        Assert.Empty(await fixture.Scope.Catalog.ListAsync());
        var fingerprint = VaultCrypto.ContentFingerprint(fixture.Session.Key, Convert.FromHexString(record.Sha256));
        Assert.Equal(0, await CountFingerprintRowsAsync(fixture.Root, fingerprint));
    }

    [Fact]
    public async Task ThumbnailRead_WhenImageWasRemoved_ThenIdentifiesItsMissingThumbnail()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var bytes = GalleryTests.MakePng();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(bytes), "image.png", "folder");
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([record.Id]);
        await fixture.Scope.MediaMaintenance.RemoveAsync(plan);
        var expectedFailure = ExpectedExceptionContract.Create(typeof(ThumbnailNotFoundException),
            ["thumbnail", record.Id, "found 0"], System.Net.HttpStatusCode.NotFound, Severity.Error,
            "Media thumbnail does not exist.", "Gallery.ReadThumbnail",
            new Dictionary<string, object?> { ["Image.Id"] = record.Id });

        // Act
        var exception = await Assert.ThrowsAsync<ThumbnailNotFoundException>(() => fixture.Scope.Media.ThumbnailAsync(record.Id));

        // Assert
        AsserterExceptionContract.AssertMatches(expectedFailure, exception);
    }

    [Fact]
    public async Task Import_WhenPreviouslyRemovedContentIsImported_ThenAcceptsItAsANewImage()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var bytes = GalleryTests.MakePng();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(bytes), "image.png", "folder");
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([record.Id]);
        await fixture.Scope.MediaMaintenance.RemoveAsync(plan);

        // Act
        var importedRecord = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(bytes), "reimport.png", "folder");

        // Assert
        Assert.NotEqual(record.Id, importedRecord.Id);
        Assert.Equal(record.Sha256, importedRecord.Sha256);
        Assert.Equal(importedRecord.Id, Assert.Single(await fixture.Scope.Catalog.ListAsync()).Id);
    }

    [Fact]
    public async Task RemovalPreview_WhenImageIsUnmarked_ThenRejectsIt()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        // Act
        var exception = await Assert.ThrowsAsync<ImageNotMarkedForDeletionException>(() => fixture.Scope.MediaMaintenance.PrepareRemovalAsync([record.Id]));

        // Assert
        var expectedFailure = ExpectedExceptionContract.Create(typeof(ImageNotMarkedForDeletionException),
            [record.Id, "marked for deletion"], System.Net.HttpStatusCode.BadRequest, Severity.Error,
            "Media item must be marked for deletion.", "Gallery.PrepareRemoval",
            new Dictionary<string, object?> { ["Image.Id"] = record.Id, ["Image.MarkedForDeletion"] = false });
        AsserterExceptionContract.AssertMatches(expectedFailure, exception);
    }

    [Fact]
    public async Task Removal_WhenImageIsUnmarkedAfterPreview_ThenRetainsIt()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([record.Id]);
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { IsMarkedForDeletion = false });

        // Act
        var results = new List<RemovalResult>();
        var removalError = await Record.ExceptionAsync(() => fixture.Scope.MediaMaintenance.RemoveAsync(plan, results.Add));

        // Assert
        Assert.IsType<AggregateException>(removalError);
        var result = Assert.Single(results);
        Assert.False(result.WasRemoved);
        Assert.Contains("no longer marked", result.ErrorMessage);
        Assert.True(File.Exists(record.StoredPath));
    }

    [Fact]
    public async Task Removal_WhenCiphertextIsTampered_ThenBackgroundDeletionPreservesTheFile()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([record.Id]);
        var ciphertext = await File.ReadAllBytesAsync(record.StoredPath);
        ciphertext[^1] ^= 1;
        await File.WriteAllBytesAsync(record.StoredPath, ciphertext);

        await fixture.Scope.MediaMaintenance.RemoveAsync(plan);
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();

        Assert.Empty(await fixture.Scope.Catalog.ListAsync());
        Assert.Equal(ciphertext, await File.ReadAllBytesAsync(record.StoredPath));
        Assert.Equal(1, fixture.Scope.DriveOperations.DriveQueueStatus.Failed);
    }

    [Fact]
    public async Task Removal_WhenMarkIsClearedAfterPreview_ThenRetainsThatItemAndContinues()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(31, 20)), "second.png", "folder");
        await fixture.Scope.Records.UpdateManyAsync([first.Id, second.Id], image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([first.Id, second.Id]);
        await fixture.Scope.Records.UpdateAsync(first.Id, image => image with { IsMarkedForDeletion = false });
        var expectedCiphertext = await File.ReadAllBytesAsync(first.StoredPath);
        var receipts = new List<RemovalResult>();

        var error = await Record.ExceptionAsync(() => fixture.Scope.MediaMaintenance.RemoveAsync(
            plan, receipts.Add));
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();

        Assert.IsType<AggregateException>(error);
        Assert.Equal([first.Id, second.Id], receipts.Select(receipt => receipt.Id));
        Assert.False(receipts[0].WasRemoved);
        Assert.Contains("no longer marked for deletion", receipts[0].ErrorMessage);
        Assert.IsType<ImageNotMarkedForDeletionException>(receipts[0].RemovalFailure!.Exception.InnerException);
        Assert.True(receipts[1].WasRemoved);
        Assert.Equal(first.Id, Assert.Single(await fixture.Scope.Catalog.ListAsync()).Id);
        Assert.Equal(expectedCiphertext, await File.ReadAllBytesAsync(first.StoredPath));
        Assert.False(File.Exists(second.StoredPath));
    }

    [Fact]
    public async Task BulkRemoval_WhenOneImageFails_ThenReportsPerImageAndContinues()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var records = new List<ImageRecord>();
        for (var index = 0; index < 3; index++)
        {
            var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(30 + index, 20)), "same.png", "folder");
            await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { IsMarkedForDeletion = true });
            records.Add(record);
        }
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync(records.Select(record => record.Id));
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(fixture.Root, "gallery.db")};Pooling=False"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = $"CREATE TRIGGER prevent_one_delete BEFORE DELETE ON images WHEN OLD.id = '{records[1].Id}' BEGIN SELECT RAISE(ABORT, 'test failure'); END";
            await command.ExecuteNonQueryAsync();
        }
        // Act
        var results = new List<RemovalResult>();
        var removalError = await Record.ExceptionAsync(() => fixture.Scope.MediaMaintenance.RemoveAsync(plan, results.Add));

        // Assert
        Assert.IsType<AggregateException>(removalError);
        Assert.Equal(2, results.Count(result => result.WasRemoved));
        Assert.Single(results, result => result.ErrorMessage is not null);
        Assert.Equal(records[1].Id, Assert.Single(await fixture.Scope.Catalog.ListAsync()).Id);
    }

    [Fact]
    public async Task Removal_WhenDatabaseDeleteFails_ThenRetainsCataloguedCiphertext()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        await fixture.Scope.Records.UpdateAsync(record.Id, image => image with { IsMarkedForDeletion = true });
        var plan = await fixture.Scope.MediaMaintenance.PrepareRemovalAsync([record.Id]);
        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(fixture.Root, "gallery.db")};Pooling=False"))
        {
            await connection.OpenAsync();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TRIGGER prevent_delete BEFORE DELETE ON images BEGIN SELECT RAISE(ABORT, 'test failure'); END";
            await command.ExecuteNonQueryAsync();
        }
        var removalReceipts = new List<RemovalResult>();

        // Act
        var removalError = await Record.ExceptionAsync(() => fixture.Scope.MediaMaintenance.RemoveAsync(plan, removalReceipts.Add));

        // Assert - gather independent observations and the single removal receipt
        var records = await fixture.Scope.Catalog.ListAsync();
        var storedFileExists = File.Exists(record.StoredPath);
        var stagedPaths = Directory.GetFiles(Path.GetDirectoryName(record.StoredPath)!, "*.removing-*");
        var result = Assert.Single(removalReceipts);

        // Assert
        Assert.IsType<AggregateException>(removalError);
        Assert.False(result.WasRemoved);
        Assert.Contains("test failure", result.ErrorMessage);
        Assert.True(storedFileExists);
        Assert.Single(records);
        Assert.Empty(stagedPaths);
    }

    [Fact]
    public async Task Recovery_WhenRemovalIsInterruptedBeforeCatalogDeletion_ThenRecoversCiphertext()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        var stagedPath = record.StoredPath + ".removing-" + record.Id;
        File.Move(record.StoredPath, stagedPath);

        // Act
        var records = await fixture.Scope.Catalog.LoadAsync();
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();

        // Assert
        Assert.Equal(record.Id, Assert.Single(records).Id);
        Assert.True(File.Exists(record.StoredPath));
        Assert.False(File.Exists(stagedPath));
        await fixture.Scope.Ingestion.VerifyImportedAsync(record.Id);
    }

    [Fact]
    public async Task Recovery_WhenCatalogEntryIsDeleted_ThenCleansStagedCiphertext()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var record = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        var stagedPath = record.StoredPath + ".removing-" + record.Id;
        File.Move(record.StoredPath, stagedPath);
        await DeleteCatalogRowAsync(fixture.Root, record.Id);

        // Act
        var records = await fixture.Scope.Catalog.LoadAsync();
        await fixture.Scope.DriveOperations.WaitForDriveOperationsAsync();

        // Assert
        Assert.Empty(records);
        Assert.False(File.Exists(stagedPath));
    }

    private static async Task<long> CountFingerprintRowsAsync(string vaultRoot, byte[] fingerprint)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(vaultRoot, "gallery.db")};Pooling=False;Mode=ReadOnly");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM images WHERE fingerprint = $fingerprint";
        command.Parameters.AddWithValue("$fingerprint", fingerprint);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static async Task DeleteCatalogRowAsync(string vaultRoot, string imageId)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(
            $"Data Source={Path.Combine(vaultRoot, "gallery.db")};Pooling=False");
        await connection.OpenAsync();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM images WHERE id = $id";
        command.Parameters.AddWithValue("$id", imageId);
        await command.ExecuteNonQueryAsync();
    }

}
