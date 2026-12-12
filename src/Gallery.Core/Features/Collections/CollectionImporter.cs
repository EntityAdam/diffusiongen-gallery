using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Features.Files.Processors;
using Gallery.Core.Features.Media.Processors;
using Gallery.Core.Features.Settings;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Tags.CatalogStores;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Features.Vaults.Security;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using GalleryLocation = Gallery.Core.Features.Vaults.Session.GalleryLocation;

namespace Gallery.Core.Features.Collections;

internal sealed class CollectionImporter(GalleryLifetime lifetime, VaultSession session)
{
    internal async Task<CollectionImportPending?> ReadPendingAsync()
    {
        using var key = session.AcquireUnlockedSession().Borrow();
        var target = lifetime.Current;
        var receipt = await ReadReceiptAsync(target.GalleryStore, key.Bytes, StorageFileSystem.ResolveDirectoryLinks(target.VaultStore.Root));
        return receipt is null ? null : Pending(receipt);
    }

    internal Task<CollectionImportSource> InspectAsync(string directory, string credential, bool useRecovery) =>
        WithSourceAsync(directory, credential, useRecovery, async access =>
        {
            var receipt = await ReadTargetReceiptAsync(access);
            RequireMatchingSource(access, receipt);
            var catalog = await CollectionOrganizer.ReadCollectionsAsync(access.Source, access.SourceKey);
            IReadOnlyList<CollectionDefinition> collections = catalog.Collections;
            if (receipt is not null)
            {
                // A crash can leave the receipt even after the source catalog transaction commits.
                var pending = catalog.Collections.FirstOrDefault(item => item.Id == receipt.CollectionId);
                collections = [pending ?? new(receipt.CollectionId, receipt.CollectionName, default)];
            }
            return new CollectionImportSource(access.SourceVault.Root, access.SourceVault.Name, collections,
                receipt is null ? null : Pending(receipt));
        });

    internal Task<CollectionImportPreview> PreviewAsync(string directory, string credential, bool useRecovery,
        string collectionId, CollectionImportMode mode) =>
        WithSourceAsync(directory, credential, useRecovery, async access =>
        {
            var receipt = await ReadTargetReceiptAsync(access);
            RequireMatchingSelection(access, receipt, collectionId, mode);
            if (receipt is { DestinationCommitted: true }) return PreviewReceipt(receipt);
            var plan = await BuildPlanAsync(access, collectionId, mode);
            return new CollectionImportPreview(plan.Snapshot.Collection.Name, plan.Items.Count(item => item.Duplicate is null),
                plan.Items.Count(item => item.Duplicate is not null), DestinationCommitted: false, plan.Version);
        });

    internal Task<CollectionImportResult> ImportAsync(string directory, string credential, bool useRecovery,
        string collectionId, CollectionImportMode mode, string previewVersion, IProgress<CollectionImportProgress>? progress) =>
        WithSourceAsync(directory, credential, useRecovery, async access =>
        {
            var receipt = await ReadTargetReceiptAsync(access);
            RequireMatchingSelection(access, receipt, collectionId, mode);
            if (receipt is { DestinationCommitted: true })
            {
                RequireCurrentPreview(previewVersion, PreviewReceipt(receipt).Version);
                return await ResumeSourceRemovalAsync(access, receipt);
            }

            var plan = await BuildPlanAsync(access, collectionId, mode);
            RequireCurrentPreview(previewVersion, plan.Version);
            if (receipt is not null)
                await DiscardPreparationAsync(access, receipt);
            return await ExecuteImportAsync(access, plan, mode, progress);
        });

    private async Task<CollectionImportResult> ExecuteImportAsync(ImportAccess access, ImportPlan plan,
        CollectionImportMode mode, IProgress<CollectionImportProgress>? progress)
    {
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(access.Target, access.TargetKey);
        var prepared = PrepareImport(access, plan, mode, mediaRoot);
        var target = access.Target.GalleryStore;
        await target.SaveSettingsAsync(prepared.Receipt, CollectionImportReceipt.SettingId, CollectionImportReceipt.Purpose, access.TargetKey);
        var committedReceipt = prepared.Receipt with { DestinationCommitted = true };
        try
        {
            await CopyAndVerifyMediaAsync(access, prepared, progress);
            access.Token.ThrowIfCancellationRequested();
            await target.CommitCollectionImportAsync(prepared.Catalog, prepared.Tags, committedReceipt,
                ReadNewEntriesAsync(access, prepared.Items), ReadEditsAsync(access, prepared.Items, mode), access.TargetKey);
        }
        catch
        {
            // The receipt and destination records commit together even if the caller never observes success.
            var saved = await ReadTargetReceiptAsync(access);
            if (saved is { DestinationCommitted: true })
                return await ResumeSourceRemovalAsync(access, saved);
            if (saved is not null)
                await DiscardPreparationAsync(access, saved);
            throw;
        }

        return await FinishImportAsync(access, committedReceipt,
            sourceIds => RemoveSourceCollectionAsync(access, plan.Snapshot, sourceIds));
    }

    private async Task<T> WithSourceAsync<T>(string directory, string credential, bool useRecovery,
        Func<ImportAccess, Task<T>> action)
    {
        if (!Path.IsPathFullyQualified(directory.Trim()))
            throw new InvalidOperationException("Enter a full path to the source gallery folder.");
        var root = StorageFileSystem.ResolveDirectoryLinks(CatalogDirectoryRules.NormalizeVaultDirectory(directory));
        var generation = session.AcquireUnlockedSession();
        var token = generation.RevocationToken;
        using var targetKey = generation.Borrow();
        var target = lifetime.Current;
        var targetDirectory = StorageFileSystem.ResolveDirectoryLinks(target.VaultStore.Root);
        if (StorageFileSystem.PathEquals(root, targetDirectory))
            throw new InvalidOperationException("Select a source gallery other than the gallery you have open.");
        var sourceVault = new VaultStore(root);
        if (!sourceVault.Exists || !File.Exists(Path.Combine(root, GalleryStoreFactory.CatalogFileName)))
            throw new InvalidOperationException("Select a source gallery folder containing vault.json and gallery.db.");

        // The checkout excludes other app instances without changing the gallery selected in this session.
        using var checkout = VaultCheckout.Acquire(root);
        var sourceKey = useRecovery
            ? await sourceVault.UnlockWithRecoveryPhraseAsync(RecoveryPhraseValidator.Normalize(credential))
            : await sourceVault.UnlockWithPassphraseAsync(credential);
        try
        {
            var source = lifetime.StoreFactory.Create(root);
            var sourceIdentity = Convert.ToHexString(VaultCrypto.ContentFingerprint(targetKey.Bytes, sourceKey));
            var access = new ImportAccess(sourceVault, source, sourceKey, target, targetDirectory, targetKey.Bytes, sourceIdentity, token);
            await target.GalleryStore.Gate.WaitAsync(token);
            try
            {
                await using var sourceOperation = await source.OpenOperationAsync(sourceKey);
                await using var targetOperation = await target.GalleryStore.OpenOperationAsync(targetKey.Bytes);
                return await action(access);
            }
            finally { target.GalleryStore.Gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(sourceKey); }
    }

    private static async Task<ImportPlan> BuildPlanAsync(ImportAccess access, string collectionId, CollectionImportMode mode)
    {
        var snapshot = await ReadSnapshotAsync(access, collectionId)
            ?? throw new InvalidOperationException("This collection no longer exists in the source gallery.");
        if (await ReadReceiptAsync(access.Source, access.SourceKey, access.SourceVault.Root) is not null)
            throw new InvalidOperationException("Finish the pending import in the source gallery before consuming a collection from it.");
        var target = access.Target.GalleryStore;
        var targetCatalog = await CollectionOrganizer.ReadCollectionsAsync(target, access.TargetKey);
        if (mode == CollectionImportMode.KeepSourceData && targetCatalog.Collections.Any(collection =>
            collection.Name.Equals(snapshot.Collection.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"The destination already has a collection named '{snapshot.Collection.Name}'.");

        var targetRecords = await target.ReadRecordsAsync(access.TargetKey);
        var targetRecordsBySha256 = targetRecords.ToLookup(record => record.Sha256, StringComparer.OrdinalIgnoreCase);
        var recordsById = targetRecords.ToDictionary(record => record.Id);
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new List<PlanItem>(snapshot.Records.Length);
        foreach (var record in snapshot.Records)
        {
            if (!seenHashes.Add(record.Sha256))
                throw new InvalidOperationException("The source collection has multiple records for the same media.");
            var matches = targetRecordsBySha256[record.Sha256].Take(2).ToArray();
            if (matches.Length > 1)
                throw new InvalidOperationException($"The destination has multiple matches for '{record.Name}'.");
            var duplicate = matches.FirstOrDefault();
            if (duplicate is not null && mode == CollectionImportMode.KeepSourceData
                && !duplicate.ContentSha256.Equals(record.ContentSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"'{record.Name}' has different stored content in the destination. Use Media only to keep the destination version.");
            if (recordsById.TryGetValue(record.Id, out var targetRecordWithSameId) && SharesStoredPath(record, targetRecordWithSameId))
                throw new InvalidOperationException($"Both galleries reference the same encrypted file for '{record.Name}'.");
            items.Add(new(record, duplicate));
        }
        var version = Fingerprint(new { access.SourceIdentity, access.TargetDirectory, snapshot.Version, mode, targetCatalog.Revision,
            Duplicates = items.Select(item => item.Duplicate) });
        var tags = mode == CollectionImportMode.KeepSourceData
            ? (await TagCatalogStore.ReadSnapshotAsync(target, access.TargetKey, targetRecords)).Catalog : null;
        return new(snapshot, targetCatalog, tags, items, version);
    }

    private static bool SharesStoredPath(ImageRecord first, ImageRecord second)
    {
        static string Resolve(string file)
        {
            var path = Path.GetFullPath(file);
            return Path.Combine(StorageFileSystem.ResolveDirectoryLinks(Path.GetDirectoryName(path)!), Path.GetFileName(path));
        }
        var comparison = OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(Resolve(first.StoredPath), Resolve(second.StoredPath), comparison);
    }

    private static PreparedImport PrepareImport(ImportAccess access, ImportPlan plan, CollectionImportMode mode, string mediaRoot)
    {
        var keepsSourceData = mode == CollectionImportMode.KeepSourceData;
        var collection = plan.Snapshot.Collection with { Id = Guid.NewGuid().ToString("N") };
        var sets = plan.Snapshot.Sets.ToDictionary(set => set.Id,
            set => set with { Id = Guid.NewGuid().ToString("N"), CollectionId = collection.Id });
        var catalog = keepsSourceData ? new CollectionCatalog(plan.TargetCatalog.Collections.Add(collection),
            plan.TargetCatalog.Sets.AddRange(sets.Values), checked(plan.TargetCatalog.Revision + 1)) : null;
        var tags = keepsSourceData ? new TagCatalog(TagCatalogStore.NormalizeTagNames(
            plan.TargetTags!.Names.Concat(plan.Snapshot.Records.SelectMany(TagCatalogStore.TagsOf)))) : null;
        var importedAt = DateTimeOffset.UtcNow;
        var items = plan.Items.Select(item =>
        {
            var target = keepsSourceData
                ? item.Source with { SetId = sets[item.Source.SetId!].Id, Collections = [collection.Name] }
                : NewUnorganizedRecord(item.Source, importedAt);
            target = target with { Id = item.Duplicate?.Id ?? Guid.NewGuid().ToString("N") };
            target = target with { StoredPath = item.Duplicate?.StoredPath ?? Path.Combine(mediaRoot, StoredMediaProcessor.RelativePath(target)) };
            return new PreparedItem(item.Source, item.Duplicate, target);
        }).ToArray();
        var receipt = new CollectionImportReceipt(access.TargetDirectory, access.SourceVault.Root, access.SourceIdentity,
            plan.Snapshot.Collection.Id, collection.Name, mode, plan.Snapshot.Version, items.Select(item => item.Counterpart).ToImmutableArray(),
            DestinationCommitted: false);
        return new(catalog, tags, items, receipt);
    }

    private static ImageRecord NewUnorganizedRecord(ImageRecord record, DateTimeOffset importedAt) => record with
    {
        Name = record.OriginalName.Length == 0 ? record.Name : Path.GetFileNameWithoutExtension(record.OriginalName),
        ImportedAt = importedAt,
        Description = "", UserDescription = "", Tags = "", AnalysisModel = "", VisionFacts = null,
        IsFavorite = false, IsMarkedForDeletion = false, IsReviewed = false, Rating = 0,
        SetId = null, SetOrder = 0, Collections = [], LegacyCollections = []
    };

    private async Task CopyAndVerifyMediaAsync(ImportAccess access, PreparedImport prepared, IProgress<CollectionImportProgress>? progress)
    {
        for (var index = 0; index < prepared.Items.Length; index++)
        {
            session.RecordActivity();
            access.Token.ThrowIfCancellationRequested();
            var item = prepared.Items[index];
            if (item.Duplicate is { } duplicate)
            {
                await StoredMediaProcessor.VerifyContentAsync(item.Source, access.SourceKey);
                await StoredMediaProcessor.VerifyContentAsync(duplicate, access.TargetKey);
            }
            else
            {
                var stagedPath = item.Counterpart.StagingPath!;
                await StoredMediaProcessor.CopyEncryptedAsync(item.Source, item.Target.Id, stagedPath,
                    access.SourceKey, access.TargetKey);
                File.Move(stagedPath, item.Target.StoredPath, overwrite: false);
            }
            if ((index + 1) % 25 == 0 || index + 1 == prepared.Items.Length)
                progress?.Report(new(index + 1, prepared.Items.Length));
        }
    }

    private static async IAsyncEnumerable<ImportCatalogEntry> ReadNewEntriesAsync(ImportAccess access, PreparedItem[] items)
    {
        foreach (var item in items.Where(item => item.Duplicate is null))
        {
            access.Token.ThrowIfCancellationRequested();
            using var thumbnail = await access.Source.ReadThumbnailAsync(item.Source.Id, access.SourceKey);
            yield return new(item.Target, VaultCrypto.Encrypt(thumbnail.Content.Span, access.TargetKey, $"thumbnail:{item.Target.Id}"));
        }
    }

    private static async IAsyncEnumerable<CollectionImportEdit> ReadEditsAsync(ImportAccess access, PreparedItem[] items,
        CollectionImportMode mode)
    {
        if (mode != CollectionImportMode.KeepSourceData) yield break;
        foreach (var item in items)
        {
            access.Token.ThrowIfCancellationRequested();
            var analysis = await access.Source.ReadVisionAnalysisAsync(item.Source.Id, access.SourceKey);
            if (analysis is not null || item.Duplicate is not null)
                yield return new(item.Target, analysis, item.Duplicate is not null);
        }
    }

    private static Task<CollectionImportResult> ResumeSourceRemovalAsync(ImportAccess access, CollectionImportReceipt receipt) =>
        FinishImportAsync(access, receipt, async sourceIds =>
        {
            var snapshot = await ReadSnapshotAsync(access, receipt.CollectionId);
            if (snapshot is null)
            {
                // Source removal may have committed before the destination receipt could be cleared.
                if ((await access.Source.ReadRecordsAsync(access.SourceKey)).Any(record => sourceIds.Contains(record.Id)))
                    throw new InvalidOperationException("The source collection was removed while its media remained in the source gallery.");
                return;
            }

            if (snapshot.Version != receipt.SourceVersion)
                throw new InvalidOperationException("The source collection changed after import. Its remaining media was preserved.");
            await VerifyCommittedMediaAsync(access, receipt);
            await RemoveSourceCollectionAsync(access, snapshot, sourceIds);
        });

    private static Task RemoveSourceCollectionAsync(ImportAccess access, CollectionSnapshot snapshot, IReadOnlySet<string> sourceIds)
    {
        var remaining = new CollectionCatalog(snapshot.Catalog.Collections.Remove(snapshot.Collection),
            snapshot.Catalog.Sets.RemoveRange(snapshot.Sets), checked(snapshot.Catalog.Revision + 1));
        var deletions = snapshot.Records.Select(record => DriveOperationProcessor.Create(
            DriveOperationKind.DeleteFile, record.StoredPath, record.Id, access.SourceKey)).ToArray();
        return access.Source.CommitCollectionRemovalAsync(remaining, [.. sourceIds], deletions, access.SourceKey);
    }

    private static async Task<CollectionImportResult> FinishImportAsync(ImportAccess access,
        CollectionImportReceipt receipt, Func<IReadOnlySet<string>, Task> removeSource)
    {
        var newMedia = receipt.Counterparts.Count(item => item.NewPath is not null);
        var duplicates = receipt.Counterparts.Length - newMedia;
        var sourceIds = receipt.Counterparts.Select(item => item.SourceId).ToHashSet();
        try { await removeSource(sourceIds); }
        catch (Exception exception)
        {
            return new(newMedia, duplicates, SourceConsumed: false,
                $"The destination import committed. Reopen Import collection to resume source cleanup. {exception.Message}");
        }

        var warning = await CompleteReceiptAsync(access, sourceIds);
        return new(newMedia, duplicates, SourceConsumed: true, warning);
    }

    private static async Task<string?> CompleteReceiptAsync(ImportAccess access, IReadOnlySet<string> sourceIds)
    {
        string? warning = null;
        try
        {
            if (sourceIds.Count > 0)
                await QueuedFileDeletion.ReconcileOutstandingDeletesAsync(access.Source, access.SourceKey, sourceIds);
        }
        catch (Exception exception)
        {
            warning = $"Open the source gallery to resume queued file cleanup. {exception.Message}";
        }
        try { await access.Target.GalleryStore.DeleteSettingsAsync(access.TargetKey, CollectionImportReceipt.SettingId); }
        catch (Exception exception)
        {
            warning = $"Reopen Import collection to clear the completed import receipt. {exception.Message} {warning}".TrimEnd();
        }
        return warning;
    }

    private static async Task VerifyCommittedMediaAsync(ImportAccess access, CollectionImportReceipt receipt)
    {
        foreach (var item in receipt.Counterparts)
        {
            var target = await access.Target.GalleryStore.TryReadRecordAsync(item.TargetId, access.TargetKey);
            if (target is null || !target.ContentSha256.Equals(item.ContentHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Imported media changed before source cleanup. The remaining source media was preserved.");
            await StoredMediaProcessor.VerifyContentAsync(target, access.TargetKey);
        }
    }

    private static async Task DiscardPreparationAsync(ImportAccess access, CollectionImportReceipt receipt)
    {
        var target = access.Target.GalleryStore;
        foreach (var item in receipt.Counterparts)
        {
            if (item.NewPath is not { } path) continue;
            if (await target.TryReadRecordAsync(item.TargetId, access.TargetKey) is not null)
                throw new InvalidOperationException("The interrupted import references a live destination record.");
            if (File.Exists(item.StagingPath)) File.Delete(item.StagingPath);
            if (!File.Exists(path)) continue;
            await StoredMediaProcessor.VerifyCiphertextAsync(path, item.TargetId, access.TargetKey);
            File.Delete(path);
        }
        await target.DeleteSettingsAsync(access.TargetKey, CollectionImportReceipt.SettingId);
    }

    private static async Task<CollectionSnapshot?> ReadSnapshotAsync(ImportAccess access, string collectionId)
    {
        var catalog = await CollectionOrganizer.ReadCollectionsAsync(access.Source, access.SourceKey);
        var collection = catalog.Collections.FirstOrDefault(item => item.Id == collectionId);
        if (collection is null) return null;
        var sets = catalog.Sets.Where(set => set.CollectionId == collectionId).OrderBy(set => set.Order).ThenBy(set => set.Id).ToArray();
        var setIds = sets.Select(set => set.Id).ToHashSet();
        var records = (await access.Source.ReadRecordsAsync(access.SourceKey))
            .Where(record => record.SetId is { } setId && setIds.Contains(setId)).OrderBy(record => record.Id).ToArray();
        return new(catalog, collection, sets, records, Fingerprint(new { collection, sets, records }, CollectionSourceFingerprint.V1));
    }

    private static Task<CollectionImportReceipt?> ReadTargetReceiptAsync(ImportAccess access) =>
        ReadReceiptAsync(access.Target.GalleryStore, access.TargetKey, access.TargetDirectory);

    internal static async Task RelocateReceiptAsync(IGalleryStore stagedStore, byte[] key,
        string previousDirectory, string destinationDirectory)
    {
        var receipt = await ReadReceiptAsync(stagedStore, key, StorageFileSystem.ResolveDirectoryLinks(previousDirectory));
        if (receipt is null) return;

        // Catalog-only relocation keeps the staged and published media paths in place.
        var relocated = receipt with { TargetDirectory = StorageFileSystem.ResolveDirectoryLinks(destinationDirectory) };
        await stagedStore.SaveSettingsAsync(relocated, CollectionImportReceipt.SettingId, CollectionImportReceipt.Purpose, key);
    }

    private static async Task<CollectionImportReceipt?> ReadReceiptAsync(IGalleryStore store, byte[] key, string directory)
    {
        var receipt = await store.ReadSettingsAsync<CollectionImportReceipt>(CollectionImportReceipt.SettingId, CollectionImportReceipt.Purpose, key);
        // A backup can contain a receipt. Only its original gallery location owns the staged paths and cleanup.
        return receipt is not null && StorageFileSystem.PathEquals(receipt.TargetDirectory, directory) ? receipt : null;
    }

    private static CollectionImportPending Pending(CollectionImportReceipt receipt) =>
        new(receipt.SourceDirectory, receipt.CollectionName, receipt.Mode, receipt.DestinationCommitted);

    private static CollectionImportPreview PreviewReceipt(CollectionImportReceipt receipt) => new(receipt.CollectionName,
        receipt.Counterparts.Count(item => item.NewPath is not null), receipt.Counterparts.Count(item => item.NewPath is null),
        DestinationCommitted: true, Fingerprint(receipt));

    private static string Fingerprint<T>(T value, JsonSerializerOptions? options = null)
    {
        using var hash = SHA256.Create();
        using var stream = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
        JsonSerializer.Serialize(stream, value, options);
        stream.FlushFinalBlock();
        return Convert.ToHexString(hash.Hash!);
    }

    private static void RequireCurrentPreview(string expected, string actual)
    {
        if (expected != actual)
            throw new InvalidOperationException("The import changed after preview. Review the import again.");
    }

    private static void RequireMatchingSource(ImportAccess access, CollectionImportReceipt? receipt)
    {
        if (receipt is not null && (receipt.SourceIdentity != access.SourceIdentity
            || !StorageFileSystem.PathEquals(receipt.SourceDirectory, access.SourceVault.Root)))
            throw new InvalidOperationException("Resume the interrupted collection import from its original source gallery first.");
    }

    private static void RequireMatchingSelection(ImportAccess access, CollectionImportReceipt? receipt, string collectionId,
        CollectionImportMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        RequireMatchingSource(access, receipt);
        if (receipt is not null && (receipt.CollectionId != collectionId || receipt.Mode != mode))
            throw new InvalidOperationException("Resume the interrupted collection import using its original collection and mode.");
    }

    private sealed record ImportAccess(VaultStore SourceVault, IGalleryStore Source, byte[] SourceKey,
        GalleryLocation Target, string TargetDirectory, byte[] TargetKey, string SourceIdentity, CancellationToken Token);
    private sealed record CollectionSnapshot(CollectionCatalog Catalog, CollectionDefinition Collection,
        MediaSet[] Sets, ImageRecord[] Records, string Version);
    private sealed record PlanItem(ImageRecord Source, ImageRecord? Duplicate);
    private sealed record ImportPlan(CollectionSnapshot Snapshot, CollectionCatalog TargetCatalog, TagCatalog? TargetTags,
        IReadOnlyList<PlanItem> Items, string Version);
    private sealed record PreparedItem(ImageRecord Source, ImageRecord? Duplicate, ImageRecord Target)
    {
        public CollectionImportCounterpart Counterpart => new(Source.Id, Target.Id, (Duplicate ?? Target).ContentSha256,
            Duplicate is null ? Target.StoredPath : null);
    }
    private sealed record PreparedImport(CollectionCatalog? Catalog, TagCatalog? Tags, PreparedItem[] Items, CollectionImportReceipt Receipt);
}
