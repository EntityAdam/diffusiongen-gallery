using System.Security.Cryptography;
using System.Text;
using Gallery.Core.Services.Processors;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Gallery.Tests;

// Curation scenarios enter the production gallery boundary; independent persisted-state arrangements
// exercise migrated cached hashes without invoking the duplicate-rule implementation.
[Trait("Category", "acceptance")]
public sealed class CurationTests
{
    private static byte[] MakePattern(int width, int height, int variant)
    {
        using var image = new Image<Rgba32>(width, height);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var value = variant == 0
                    ? (byte)(127 + 120 * Math.Sin(x * 6.0 / width * Math.PI) * Math.Cos(y * 3.0 / height * Math.PI))
                    : (byte)((x * 8 / width + y * 8 / height) % 2 == 0 ? 30 : 220);
                image[x, y] = new Rgba32(value, (byte)(255 - value), value, 255);
            }
        using var output = new MemoryStream();
        image.SaveAsPng(output);
        return output.ToArray();
    }

    [Fact]
    public async Task DuplicateScan_WhenImagesAreResizedOrDifferent_ThenGroupsOnlyTheResizedCopy()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var original = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(320, 240, 0)), "original.png", "folder");
        var resized = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(160, 120, 0)), "resized.png", "folder");
        var different = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(320, 240, 1)), "different.png", "folder");
        var expectedIds = new[] { original.Id, resized.Id }.Order(StringComparer.Ordinal);

        // Act
        var scan = await fixture.Scope.Duplicates.ScanDuplicatesAsync();

        // Assert - the actual perceptual threshold groups the resized copy and excludes the different image
        Assert.Equal(expectedIds, Assert.Single(scan.DuplicateGroups).ImageIds.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(different.Id, scan.DuplicateGroups.SelectMany(group => group.ImageIds));
    }

    [Fact]
    public async Task DuplicateScan_WhenNearCopiesAreImported_GroupsKeepsAndEncryptsTheCachedResult()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var initialCache = await fixture.Scope.Duplicates.CachedDuplicateScanAsync();
        var small = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(200, 150, 0)), "small.png", "folder");
        var large = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(400, 300, 0)), "large.png", "folder");
        var other = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(200, 150, 1)), "other.png", "folder");
        var progress = new SynchronousProgress();

        // Act
        var scan = await fixture.Scope.Duplicates.ScanDuplicatesAsync(progress);
        var initialProgress = progress.Snapshot();
        var cachedResult = await fixture.Scope.Duplicates.CachedDuplicateScanAsync();
        var encryptedSettings = new Dictionary<string, string>();
        foreach (var id in new[] { "duplicate-scan", "perceptual-hashes" })
            encryptedSettings[id] = Encoding.UTF8.GetString((await fixture.RawStore.ReadSettingsAsync(id))!);
        await fixture.Scope.Records.UpdateAsync(small.Id, image => image with { Rating = 5 });
        var rescanProgress = new SynchronousProgress();
        var rescan = await fixture.Scope.Duplicates.ScanDuplicatesAsync(rescanProgress);
        var finalProgress = rescanProgress.Snapshot();

        // Assert
        Assert.Null(initialCache);
        Assert.Equal(3, scan.ScannedCount);
        var group = Assert.Single(scan.DuplicateGroups);
        Assert.Equal(large.Id, group.KeepId);
        Assert.Equal<string>([large.Id, small.Id], group.ImageIds);
        Assert.DoesNotContain(other.Id, group.ImageIds);
        Assert.False(group.IsExact);
        Assert.Equal(new FileInfo(small.StoredPath).Length, group.ReclaimableBytes);
        Assert.Equal((3, 3), initialProgress[^1]);

        Assert.NotNull(cachedResult);
        var cached = cachedResult!;
        Assert.Equal(scan.ScannedAt, cached.ScannedAt);
        Assert.Equal<string>(group.ImageIds,
            Assert.Single(cached.DuplicateGroups).ImageIds);
        foreach (var (id, setting) in encryptedSettings)
            Assert.DoesNotContain(small.Id, setting);

        // A rescan reuses cached fingerprints and reflects curation changes in the keeper.
        Assert.Equal((3, 3), finalProgress[0]);
        Assert.Equal(small.Id, Assert.Single(rescan.DuplicateGroups).KeepId);
    }

    [Fact]
    public async Task DuplicateScan_WhenCachedHashesUseLegacyPngSha256Field_ReusesThem()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(40, 30, 0)), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(40, 30, 1)), "second.png", "folder");
        await DuplicateCacheArrangement.ArrangeAsync(fixture, [(first, 1UL), (second, 2UL)]);
        var progress = new SynchronousProgress();

        await fixture.Scope.Duplicates.ScanDuplicatesAsync(progress);
        var cachedHashes = await fixture.RawStore.ReadSettingsAsync("perceptual-hashes");
        var serializedHashes = Encoding.UTF8.GetString(
            VaultCrypto.Decrypt(cachedHashes!, fixture.Session.Key, "perceptual-hashes:v1"));

        Assert.Equal((2, 2), progress.Snapshot()[0]);
        Assert.Contains("\"PngSha256\"", serializedHashes, StringComparison.Ordinal);
    }

    [Fact]
    public void KeeperSelection_WhenCurationAndResolutionDiffer_PrefersTheHighestPriorityRecord()
    {
        // Arrange
        using var fixture = new TestVault();
        var now = DateTimeOffset.UtcNow;
        var bigger = new ImageRecord { Id = "big", Width = 400, Height = 300, ImportedAt = now };
        var smaller = new ImageRecord { Id = "small", Width = 200, Height = 150, ImportedAt = now.AddDays(-1) };
        // Act
        var resolutionKeeper = fixture.Scope.Duplicates.PickDuplicateKeeper([smaller, bigger]).Id;
        smaller = smaller with { IsFavorite = true };
        var favoriteKeeper = fixture.Scope.Duplicates.PickDuplicateKeeper([smaller, bigger]).Id;
        bigger = bigger with { Rating = 3 };
        var ratingKeeper = fixture.Scope.Duplicates.PickDuplicateKeeper([smaller, bigger]).Id;
        bigger = bigger with { IsMarkedForDeletion = true };
        var unmarkedKeeper = fixture.Scope.Duplicates.PickDuplicateKeeper([smaller, bigger]).Id;
        var twin = new ImageRecord { Id = "twin", Width = 200, Height = 150, IsFavorite = true, ImportedAt = now.AddDays(-2) };
        var oldestKeeper = fixture.Scope.Duplicates.PickDuplicateKeeper([smaller, twin]).Id;

        // Assert
        Assert.Equal("big", resolutionKeeper);
        Assert.Equal("small", favoriteKeeper);
        Assert.Equal("big", ratingKeeper);
        Assert.Equal("small", unmarkedKeeper);
        Assert.Equal("twin", oldestKeeper);
    }

    // Exact pixels override shape differences; a perceptual match alone does not.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DuplicateScan_WhenShapesDiffer_ThenRequiresIdenticalPixels(bool identicalPixels)
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var wide = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(400, 100, 0)), "wide.png", "folder");
        var square = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(100, 100, 1)), "square.png", "folder");
        var arrangedSquare = identicalPixels ? square with { ContentSha256 = wide.ContentSha256 } : square;
        await DuplicateCacheArrangement.ArrangeAsync(fixture, [(wide, identicalPixels ? 0UL : 42UL), (arrangedSquare, identicalPixels ? ulong.MaxValue : 42UL)]);

        // Act
        var scan = await fixture.Scope.Duplicates.ScanDuplicatesAsync();

        // Assert - migrated catalog/cached hashes still enforce the shape and exact-pixel rule
        if (identicalPixels)
        {
            var group = Assert.Single(scan.DuplicateGroups);
            Assert.True(group.IsExact);
        }
        else
            Assert.Empty(scan.DuplicateGroups);
    }

    [Fact]
    public async Task Preferences_WhenSavedAndReloaded_RoundTripEncryptedAndNormalizeUnknownValues()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();

        // Act
        var initial = await fixture.Scope.Settings.LoadPreferencesAsync();
        var defaultDensity = initial.GridDensity;
        var defaultAutoLock = initial.AutoLockMinutes;
        await fixture.Scope.Settings.SavePreferencesAsync(new UiPreferences { GridDensity = "compact", AutoLockMinutes = 30 });
        var savedPreferences = await fixture.Scope.Settings.LoadPreferencesAsync();
        var storedPreferences = await fixture.RawStore.ReadSettingsAsync("ui-preferences");
        await fixture.Scope.Settings.SavePreferencesAsync(new UiPreferences { GridDensity = "gigantic", AutoLockMinutes = -5 });
        var invalidFallback = await fixture.Scope.Settings.LoadPreferencesAsync();
        await fixture.Scope.Settings.SavePreferencesAsync(new UiPreferences { GridDensity = "compact", AutoLockMinutes = 0 });
        var disabledAutoLock = await fixture.Scope.Settings.LoadPreferencesAsync();
        await fixture.Scope.Settings.SavePreferencesAsync(new UiPreferences { GridDensity = "large", AutoLockMinutes = 99999 });
        var clampedHigh = await fixture.Scope.Settings.LoadPreferencesAsync();

        // Assert
        Assert.Equal("detail", defaultDensity);
        Assert.Equal(15, defaultAutoLock);
        Assert.Equal("compact", savedPreferences.GridDensity);
        Assert.Equal(30, savedPreferences.AutoLockMinutes);
        Assert.DoesNotContain("compact", Encoding.UTF8.GetString(storedPreferences!));
        Assert.Equal("detail", invalidFallback.GridDensity);
        Assert.Equal(15, invalidFallback.AutoLockMinutes);
        Assert.Equal(0, disabledAutoLock.AutoLockMinutes);
        Assert.Equal(1440, clampedHigh.AutoLockMinutes);
        Assert.Equal("detail", clampedHigh.GridDensity);
    }

    [Theory]
    [InlineData("compact", "compact")]
    [InlineData("detail", "detail")]
    [InlineData("large", "detail")]
    [InlineData("comfortable", "detail")]
    public async Task Preferences_ViewNames_NormalizeToCompactOrDetail(string savedDensity, string expectedDensity)
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var legacyPreferences = new UiPreferences { GridDensity = savedDensity };
        await fixture.Store.SaveSettingsAsync(legacyPreferences, "ui-preferences",
            "ui-preferences:v1", fixture.Session.Key);

        Assert.Equal(expectedDensity, (await fixture.Scope.Settings.LoadPreferencesAsync()).GridDensity);
        Assert.Equal(new[] { "compact", "detail" }, UiPreferences.Densities.ToArray());
    }

    [Fact]
    public async Task Preferences_ActiveTool_RoundTripsAndNormalizesUnknownValues()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();

        // Act
        var initial = await fixture.Scope.Settings.LoadPreferencesAsync();
        await fixture.Scope.Settings.SavePreferencesAsync(new UiPreferences { ActiveTool = "trash" });
        var saved = await fixture.Scope.Settings.LoadPreferencesAsync();
        await fixture.Scope.Settings.SavePreferencesAsync(new UiPreferences { ActiveTool = "explore" });
        var normalized = await fixture.Scope.Settings.LoadPreferencesAsync();

        // Assert
        Assert.Equal("", initial.ActiveTool);
        Assert.Equal("trash", saved.ActiveTool);
        Assert.Equal("", normalized.ActiveTool);
    }

    [Fact]
    public async Task BulkUpdate_WhenSomeIdsAreMissing_UpdatesExistingImagesAndReportsFailedIds()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(40, 30, 0)), "a.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(40, 30, 1)), "b.png", "folder");

        // Act
        var failure = await Assert.ThrowsAsync<AggregateException>(() =>
            fixture.Scope.Records.UpdateManyAsync([first.Id, second.Id, "missing", first.Id], image =>
        {
            return image with { IsFavorite = true, Tags = fixture.Scope.Records.MergeTags(image.Tags, "batch") };
        }));

        // Assert
        var recordFailure = Assert.Single(failure.InnerExceptions);
        Assert.Contains("missing", recordFailure.Message);
        Assert.IsType<InvalidOperationException>(recordFailure.InnerException);
        var images = await fixture.Scope.Catalog.ListAsync();
        Assert.Equal(new[] { first.Id, second.Id }.Order(StringComparer.Ordinal),
            images.Select(image => image.Id).Order(StringComparer.Ordinal));
        Assert.All(images, image =>
        {
            Assert.True(image.IsFavorite);
            Assert.Equal("batch", image.Tags);
        });
    }

    [Fact]
    public void InitialKeepers_WhenSomeCopiesAreMarkedForDeletion_PreservesARecommendedKeeper()
    {
        // Arrange
        using var fixture = new TestVault();
        var big = new ImageRecord { Id = "big", Width = 400, Height = 300 };
        var small = new ImageRecord { Id = "small", Width = 200, Height = 150 };
        var tiny = new ImageRecord { Id = "tiny", Width = 100, Height = 75 };
        // Act
        var initialKeepers = fixture.Scope.Duplicates.InitialDuplicateKeepers([small, big, tiny]);
        tiny = tiny with { IsMarkedForDeletion = true };
        var partialDecisionKeepers = fixture.Scope.Duplicates.InitialDuplicateKeepers([big, small, tiny]);
        big = big with { IsMarkedForDeletion = true };
        small = small with { IsMarkedForDeletion = true };
        var allMarkedKeepers = fixture.Scope.Duplicates.InitialDuplicateKeepers([big, small, tiny]);

        // Assert
        Assert.Equal(["big"], initialKeepers);
        Assert.Equal(["big", "small"], partialDecisionKeepers.Order());
        Assert.Equal(["big"], allMarkedKeepers);
    }

    [Fact]
    public async Task DuplicateDecision_WhenKeepersAreChosen_UnmarksThemAndMarksTheRemainingCopies()
    {
        // Arrange
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var a = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(40, 30, 0)), "a.png", "folder");
        var b = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(40, 30, 1)), "b.png", "folder");
        var c = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(MakePattern(80, 60, 0)), "c.png", "folder");
        await fixture.Scope.Records.UpdateAsync(a.Id, image => image with { IsMarkedForDeletion = true });
        string[] group = [a.Id, b.Id, c.Id];

        // Act
        await fixture.Scope.Duplicates.ApplyDuplicateDecisionAsync(group, new HashSet<string> { a.Id, c.Id });
        var marks = (await fixture.Scope.Catalog.ListAsync()).ToDictionary(image => image.Id, image => image.IsMarkedForDeletion);
        var emptyKeepersError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Scope.Duplicates.ApplyDuplicateDecisionAsync(group, new HashSet<string>()));
        var outsideKeeperError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Scope.Duplicates.ApplyDuplicateDecisionAsync(group, new HashSet<string> { "elsewhere" }));
        var afterRejectedDecisions = await fixture.Scope.Catalog.ListAsync();

        // Assert
        Assert.False(marks[a.Id]);
        Assert.True(marks[b.Id]);
        Assert.False(marks[c.Id]);

        Assert.IsType<InvalidOperationException>(emptyKeepersError);
        Assert.IsType<InvalidOperationException>(outsideKeeperError);
        Assert.Contains("elsewhere", outsideKeeperError.Message, StringComparison.Ordinal);
        Assert.All(group, id => Assert.Contains(id, outsideKeeperError.Message, StringComparison.Ordinal));
        var unchanged = Assert.Single(afterRejectedDecisions, image => image.Id == b.Id);
        Assert.True(unchanged.IsMarkedForDeletion);
        Assert.All(afterRejectedDecisions, image => Assert.Equal(marks[image.Id], image.IsMarkedForDeletion));
    }

    [Fact]
    public async Task DuplicateDecision_WhenGroupUsesCaseInsensitiveIdentity_RejectsCaseMismatchBeforeUpdating()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("keeper-source")));
        var contentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("keeper-content")));
        var imageRecord = new ImageRecord
        {
            Id = "Keeper-A",
            Name = "keeper.png",
            StoredPath = Path.Combine(fixture.Root, "keeper.dpng"),
            Sha256 = sourceHash,
            ContentSha256 = contentHash
        };
        using var key = fixture.Session.AcquireUnlockedSession().Borrow();
        var thumbnail = GalleryTests.MakePng();
        var encryptedThumbnail = VaultCrypto.Encrypt(thumbnail, key.Bytes, $"thumbnail:{imageRecord.Id}");
        await fixture.Store.CommitImportsAsync([new ImportCatalogEntry(imageRecord, encryptedThumbnail)], key.Bytes);
        var groupImageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { imageRecord.Id };
        var keep = new HashSet<string>(StringComparer.Ordinal) { "keeper-a" };

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.Scope.Duplicates.ApplyDuplicateDecisionAsync(groupImageIds, keep));

        Assert.Contains("keeper-a", error.Message, StringComparison.Ordinal);
        Assert.False(Assert.Single(await fixture.Scope.Catalog.ListAsync()).IsMarkedForDeletion);
    }

    [Fact]
    public async Task DuplicateDecision_WhenKeeperWasRemoved_LeavesRemainingGroupUnchanged()
    {
        using var fixture = new TestVault();
        await fixture.InitializeAsync();
        var survivor = await fixture.Scope.Ingestion.ImportAsync(
            new MemoryStream(MakePattern(40, 30, 0)), "survivor.png", "folder");
        const string removedKeeperId = "removed-keeper";

        var error = await Assert.ThrowsAsync<AggregateException>(() =>
            fixture.Scope.Duplicates.ApplyDuplicateDecisionAsync(
                [removedKeeperId, survivor.Id], new HashSet<string> { removedKeeperId }));

        Assert.Contains(removedKeeperId, error.Message, StringComparison.Ordinal);
        Assert.False(Assert.Single(await fixture.Scope.Catalog.ListAsync()).IsMarkedForDeletion);
    }

    [Fact]
    public void DuplicateCandidateInputs_AreValidatedAtTheCapabilityBoundary()
    {
        using var fixture = new TestVault();

        var nullKeeperCandidates = Assert.Throws<ArgumentNullException>(() =>
            fixture.Scope.Duplicates.PickDuplicateKeeper(null!));
        var emptyKeeperCandidates = Assert.Throws<InvalidOperationException>(() =>
            fixture.Scope.Duplicates.PickDuplicateKeeper([]));
        var nullInitialKeepers = Assert.Throws<ArgumentNullException>(() =>
            fixture.Scope.Duplicates.InitialDuplicateKeepers(null!));
        var emptyInitialKeepers = Assert.Throws<InvalidOperationException>(() =>
            fixture.Scope.Duplicates.InitialDuplicateKeepers([]));

        Assert.Equal("candidates", nullKeeperCandidates.ParamName);
        Assert.Equal("candidates", nullInitialKeepers.ParamName);
        Assert.Contains("candidate count was 0", emptyKeeperCandidates.Message, StringComparison.Ordinal);
        Assert.Equal(emptyKeeperCandidates.Message, emptyInitialKeepers.Message);
    }

    // One recorder belongs to one awaited scan; Report completes capture synchronously.
    // ConcurrentQueue protects concurrent reports and snapshots never expose mutable capture state.
    private sealed class SynchronousProgress : IProgress<(int Completed, int Total)>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(int Completed, int Total)> observations = new();
        public void Report((int Completed, int Total) value) => observations.Enqueue(value);
        public System.Collections.Immutable.ImmutableArray<(int Completed, int Total)> Snapshot() => [.. observations.ToArray()];
    }
}
