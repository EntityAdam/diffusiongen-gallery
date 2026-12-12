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

internal sealed class CollectionImporter(GalleryLifetime galleryLifetime, VaultSession vaultSession)
{
    internal async Task<CollectionImportPending?> ReadPendingAsync()
    {
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryLocation = galleryLifetime.Current;
        var collectionImportReceipt = await ReadReceiptAsync(galleryLocation.GalleryStore, key.Bytes, StorageFileSystem.ResolveDirectoryLinks(galleryLocation.VaultStore.Root));
        return collectionImportReceipt is null ? null : Pending(collectionImportReceipt);
    }

    internal Task<CollectionImportSource> InspectAsync(string directory, string credential, bool useRecovery) =>
        WithSourceAsync(directory, credential, useRecovery, async importAccess =>
        {
            var collectionImportReceipt = await ReadTargetReceiptAsync(importAccess);
            RequireMatchingSource(importAccess, collectionImportReceipt);
            var collectionCatalog = await CollectionOrganizer.ReadCollectionsAsync(importAccess.Source, importAccess.SourceKey);
            IReadOnlyList<CollectionDefinition> collections = collectionCatalog.Collections;
            if (collectionImportReceipt is not null)
            {
                // A crash can leave the receipt even after the source catalog transaction commits.
                var collectionDefinition = collectionCatalog.Collections.FirstOrDefault(collectionDefinition => collectionDefinition.Id == collectionImportReceipt.CollectionId);
                collections = [collectionDefinition ?? new(collectionImportReceipt.CollectionId, collectionImportReceipt.CollectionName, default)];
            }
            return new CollectionImportSource(importAccess.SourceVault.Root, importAccess.SourceVault.Name, collections,
                collectionImportReceipt is null ? null : Pending(collectionImportReceipt));
        });

    internal Task<CollectionImportPreview> PreviewAsync(string directory, string credential, bool useRecovery,
        string collectionId, CollectionImportMode mode) =>
        WithSourceAsync(directory, credential, useRecovery, async importAccess =>
        {
            var collectionImportReceipt = await ReadTargetReceiptAsync(importAccess);
            RequireMatchingSelection(importAccess, collectionImportReceipt, collectionId, mode);
            if (collectionImportReceipt is { DestinationCommitted: true }) return PreviewReceipt(collectionImportReceipt);
            var importPlan = await BuildPlanAsync(importAccess, collectionId, mode);
            return new CollectionImportPreview(importPlan.CollectionSnapshot.CollectionDefinition.Name, importPlan.PlanItems.Count(planItem => planItem.Duplicate is null),
                importPlan.PlanItems.Count(planItem => planItem.Duplicate is not null), DestinationCommitted: false, importPlan.Version);
        });

    internal Task<CollectionImportResult> ImportAsync(string directory, string credential, bool useRecovery,
        string collectionId, CollectionImportMode mode, string previewVersion, IProgress<CollectionImportProgress>? progress) =>
        WithSourceAsync(directory, credential, useRecovery, async importAccess =>
        {
            var receipt = await ReadTargetReceiptAsync(importAccess);
            RequireMatchingSelection(importAccess, receipt, collectionId, mode);
            if (receipt is { DestinationCommitted: true })
            {
                RequireCurrentPreview(previewVersion, PreviewReceipt(receipt).Version);
                return await ResumeSourceRemovalAsync(importAccess, receipt);
            }

            var importPlan = await BuildPlanAsync(importAccess, collectionId, mode);
            RequireCurrentPreview(previewVersion, importPlan.Version);
            if (receipt is not null)
                await DiscardPreparationAsync(importAccess, receipt);
            return await ExecuteImportAsync(importAccess, importPlan, mode, progress);
        });

    private async Task<CollectionImportResult> ExecuteImportAsync(ImportAccess access, ImportPlan plan,
        CollectionImportMode mode, IProgress<CollectionImportProgress>? progress)
    {
        var mediaRoot = await GallerySettings.ReadMediaDirectoryAsync(access.Target, access.TargetKey);
        var prepared = PrepareImport(access, plan, mode, mediaRoot);
        var target = access.Target.GalleryStore;
        await target.SaveSettingsAsync(prepared.CollectionImportReceipt, CollectionImportReceipt.SettingId, CollectionImportReceipt.Purpose, access.TargetKey);
        var committedReceipt = prepared.CollectionImportReceipt with { DestinationCommitted = true };
        try
        {
            await CopyAndVerifyMediaAsync(access, prepared, progress);
            access.CancellationToken.ThrowIfCancellationRequested();
            await target.CommitCollectionImportAsync(prepared.CollectionCatalog, prepared.TagCatalog, committedReceipt,
                ReadNewEntriesAsync(access, prepared.PreparedItems), ReadEditsAsync(access, prepared.PreparedItems, mode), access.TargetKey);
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
            sourceIds => RemoveSourceCollectionAsync(access, plan.CollectionSnapshot, sourceIds));
    }

    private async Task<T> WithSourceAsync<T>(string directory, string credential, bool useRecovery,
        Func<ImportAccess, Task<T>> action)
    {
        if (!Path.IsPathFullyQualified(directory.Trim()))
            throw new InvalidOperationException("Enter a full path to the source gallery folder.");
        var root = StorageFileSystem.ResolveDirectoryLinks(CatalogDirectoryRules.NormalizeVaultDirectory(directory));
        var generation = vaultSession.AcquireUnlockedSession();
        var cancellationToken = generation.RevocationToken;
        using var targetKey = generation.Borrow();
        var galleryLocation = galleryLifetime.Current;
        var targetDirectory = StorageFileSystem.ResolveDirectoryLinks(galleryLocation.VaultStore.Root);
        if (StorageFileSystem.PathEquals(root, targetDirectory))
            throw new InvalidOperationException("Select a source gallery other than the gallery you have open.");
        var vaultStore = new VaultStore(root);
        if (!vaultStore.Exists || !File.Exists(Path.Combine(root, GalleryStoreFactory.CatalogFileName)))
            throw new InvalidOperationException("Select a source gallery folder containing vault.json and gallery.db.");

        // The checkout excludes other app instances without changing the gallery selected in this session.
        using var checkout = VaultCheckout.Acquire(root);
        var sourceKey = useRecovery
            ? await vaultStore.UnlockWithRecoveryPhraseAsync(RecoveryPhraseValidator.Normalize(credential))
            : await vaultStore.UnlockWithPassphraseAsync(credential);
        try
        {
            var galleryStore = galleryLifetime.StoreFactory.Create(root);
            var sourceIdentity = Convert.ToHexString(VaultCrypto.ContentFingerprint(targetKey.Bytes, sourceKey));
            var importAccess = new ImportAccess(vaultStore, galleryStore, sourceKey, galleryLocation, targetDirectory, targetKey.Bytes, sourceIdentity, cancellationToken);
            await galleryLocation.GalleryStore.Gate.WaitAsync(cancellationToken);
            try
            {
                await using var sourceOperation = await galleryStore.OpenOperationAsync(sourceKey);
                await using var targetOperation = await galleryLocation.GalleryStore.OpenOperationAsync(targetKey.Bytes);
                return await action(importAccess);
            }
            finally { galleryLocation.GalleryStore.Gate.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(sourceKey); }
    }

    private static async Task<ImportPlan> BuildPlanAsync(ImportAccess importAccess, string collectionId, CollectionImportMode mode)
    {
        var collectionSnapshot = await ReadSnapshotAsync(importAccess, collectionId)
            ?? throw new InvalidOperationException("This collection no longer exists in the source gallery.");
        if (await ReadReceiptAsync(importAccess.Source, importAccess.SourceKey, importAccess.SourceVault.Root) is not null)
            throw new InvalidOperationException("Finish the pending import in the source gallery before consuming a collection from it.");
        var galleryStore = importAccess.Target.GalleryStore;
        var collectionCatalog = await CollectionOrganizer.ReadCollectionsAsync(galleryStore, importAccess.TargetKey);
        if (mode == CollectionImportMode.KeepSourceData && collectionCatalog.Collections.Any(collectionDefinition =>
            collectionDefinition.Name.Equals(collectionSnapshot.CollectionDefinition.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"The destination already has a collection named '{collectionSnapshot.CollectionDefinition.Name}'.");

        var targetRecords = await galleryStore.ReadRecordsAsync(importAccess.TargetKey);
        var targetRecordsBySha256 = targetRecords.ToLookup(imageRecord => imageRecord.Sha256, StringComparer.OrdinalIgnoreCase);
        var recordsById = targetRecords.ToDictionary(imageRecord => imageRecord.Id);
        var seenHashes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var planItems = new List<PlanItem>(collectionSnapshot.Records.Length);
        foreach (var record in collectionSnapshot.Records)
        {
            if (!seenHashes.Add(record.Sha256))
                throw new InvalidOperationException("The source collection has multiple records for the same media.");
            var imageRecords = targetRecordsBySha256[record.Sha256].Take(2).ToArray();
            if (imageRecords.Length > 1)
                throw new InvalidOperationException($"The destination has multiple matches for '{record.Name}'.");
            var duplicate = imageRecords.FirstOrDefault();
            if (duplicate is not null && mode == CollectionImportMode.KeepSourceData
                && !duplicate.ContentSha256.Equals(record.ContentSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"'{record.Name}' has different stored content in the destination. Use Media only to keep the destination version.");
            if (recordsById.TryGetValue(record.Id, out var targetRecordWithSameId) && SharesStoredPath(record, targetRecordWithSameId))
                throw new InvalidOperationException($"Both galleries reference the same encrypted file for '{record.Name}'.");
            planItems.Add(new(record, duplicate));
        }
        var version = Fingerprint(new { importAccess.SourceIdentity, importAccess.TargetDirectory, collectionSnapshot.Version, mode, collectionCatalog.Revision,
            Duplicates = planItems.Select(planItem => planItem.Duplicate) });
        var tagCatalog = mode == CollectionImportMode.KeepSourceData
            ? (await TagCatalogStore.ReadSnapshotAsync(galleryStore, importAccess.TargetKey, targetRecords)).Catalog : null;
        return new(collectionSnapshot, collectionCatalog, tagCatalog, planItems, version);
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

    private static PreparedImport PrepareImport(ImportAccess importAccess, ImportPlan importPlan, CollectionImportMode mode, string mediaRoot)
    {
        var keepsSourceData = mode == CollectionImportMode.KeepSourceData;
        var collectionDefinition = importPlan.CollectionSnapshot.CollectionDefinition with { Id = Guid.NewGuid().ToString("N") };
        var sets = importPlan.CollectionSnapshot.Sets.ToDictionary(mediaSet => mediaSet.Id,
            mediaSet => mediaSet with { Id = Guid.NewGuid().ToString("N"), CollectionId = collectionDefinition.Id });
        var collectionCatalog = keepsSourceData ? new CollectionCatalog(importPlan.CollectionCatalog.Collections.Add(collectionDefinition),
            importPlan.CollectionCatalog.Sets.AddRange(sets.Values), checked(importPlan.CollectionCatalog.Revision + 1)) : null;
        var tagCatalog = keepsSourceData ? new TagCatalog(TagCatalogStore.NormalizeTagNames(
            importPlan.TagCatalog!.Names.Concat(importPlan.CollectionSnapshot.Records.SelectMany(TagCatalogStore.TagsOf)))) : null;
        var importedAt = DateTimeOffset.UtcNow;
        var preparedItems = importPlan.PlanItems.Select(planItem =>
        {
            var imageRecord = keepsSourceData
                ? planItem.Source with { SetId = sets[planItem.Source.SetId!].Id, Collections = [collectionDefinition.Name] }
                : NewUnorganizedRecord(planItem.Source, importedAt);
            imageRecord = imageRecord with { Id = planItem.Duplicate?.Id ?? Guid.NewGuid().ToString("N") };
            imageRecord = imageRecord with { StoredPath = planItem.Duplicate?.StoredPath ?? Path.Combine(mediaRoot, StoredMediaProcessor.RelativePath(imageRecord)) };
            return new PreparedItem(planItem.Source, planItem.Duplicate, imageRecord);
        }).ToArray();
        var collectionImportReceipt = new CollectionImportReceipt(importAccess.TargetDirectory, importAccess.SourceVault.Root, importAccess.SourceIdentity,
            importPlan.CollectionSnapshot.CollectionDefinition.Id, collectionDefinition.Name, mode, importPlan.CollectionSnapshot.Version, preparedItems.Select(preparedItem => preparedItem.Counterpart).ToImmutableArray(),
            DestinationCommitted: false);
        return new(collectionCatalog, tagCatalog, preparedItems, collectionImportReceipt);
    }

    private static ImageRecord NewUnorganizedRecord(ImageRecord imageRecord, DateTimeOffset importedAt) => imageRecord with
    {
        Name = imageRecord.OriginalName.Length == 0 ? imageRecord.Name : Path.GetFileNameWithoutExtension(imageRecord.OriginalName),
        ImportedAt = importedAt,
        Description = "", UserDescription = "", Tags = "", AnalysisModel = "", VisionFacts = null,
        IsFavorite = false, IsMarkedForDeletion = false, IsReviewed = false, Rating = 0,
        SetId = null, SetOrder = 0, Collections = [], LegacyCollections = []
    };

    private async Task CopyAndVerifyMediaAsync(ImportAccess importAccess, PreparedImport preparedImport, IProgress<CollectionImportProgress>? progress)
    {
        for (var index = 0; index < preparedImport.PreparedItems.Length; index++)
        {
            vaultSession.RecordActivity();
            importAccess.CancellationToken.ThrowIfCancellationRequested();
            var preparedItem = preparedImport.PreparedItems[index];
            if (preparedItem.Duplicate is { } imageRecord)
            {
                await StoredMediaProcessor.VerifyContentAsync(preparedItem.Source, importAccess.SourceKey);
                await StoredMediaProcessor.VerifyContentAsync(imageRecord, importAccess.TargetKey);
            }
            else
            {
                var stagedPath = preparedItem.Counterpart.StagingPath!;
                await StoredMediaProcessor.CopyEncryptedAsync(preparedItem.Source, preparedItem.Target.Id, stagedPath,
                    importAccess.SourceKey, importAccess.TargetKey);
                File.Move(stagedPath, preparedItem.Target.StoredPath, overwrite: false);
            }
            if ((index + 1) % 25 == 0 || index + 1 == preparedImport.PreparedItems.Length)
                progress?.Report(new(index + 1, preparedImport.PreparedItems.Length));
        }
    }

    private static async IAsyncEnumerable<ImportCatalogEntry> ReadNewEntriesAsync(ImportAccess importAccess, PreparedItem[] preparedItems)
    {
        foreach (var item in preparedItems.Where(preparedItem => preparedItem.Duplicate is null))
        {
            importAccess.CancellationToken.ThrowIfCancellationRequested();
            using var thumbnail = await importAccess.Source.ReadThumbnailAsync(item.Source.Id, importAccess.SourceKey);
            yield return new(item.Target, VaultCrypto.Encrypt(thumbnail.Content.Span, importAccess.TargetKey, $"thumbnail:{item.Target.Id}"));
        }
    }

    private static async IAsyncEnumerable<CollectionImportEdit> ReadEditsAsync(ImportAccess importAccess, PreparedItem[] preparedItems,
        CollectionImportMode mode)
    {
        if (mode != CollectionImportMode.KeepSourceData) yield break;
        foreach (var preparedItem in preparedItems)
        {
            importAccess.CancellationToken.ThrowIfCancellationRequested();
            var analysis = await importAccess.Source.ReadVisionAnalysisAsync(preparedItem.Source.Id, importAccess.SourceKey);
            if (analysis is not null || preparedItem.Duplicate is not null)
                yield return new(preparedItem.Target, analysis, preparedItem.Duplicate is not null);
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
        var remaining = new CollectionCatalog(snapshot.CollectionCatalog.Collections.Remove(snapshot.CollectionDefinition),
            snapshot.CollectionCatalog.Sets.RemoveRange(snapshot.Sets), checked(snapshot.CollectionCatalog.Revision + 1));
        var deletions = snapshot.Records.Select(record => DriveOperationProcessor.Create(
            DriveOperationKind.DeleteFile, record.StoredPath, record.Id, access.SourceKey)).ToArray();
        return access.Source.CommitCollectionRemovalAsync(remaining, [.. sourceIds], deletions, access.SourceKey);
    }

    private static async Task<CollectionImportResult> FinishImportAsync(ImportAccess importAccess,
        CollectionImportReceipt collectionImportReceipt, Func<IReadOnlySet<string>, Task> removeSource)
    {
        var newMedia = collectionImportReceipt.Counterparts.Count(collectionImportCounterpart => collectionImportCounterpart.NewPath is not null);
        var duplicates = collectionImportReceipt.Counterparts.Length - newMedia;
        var sourceMediaIdsToRemove = collectionImportReceipt.Counterparts.Select(item => item.SourceId).ToHashSet();
        try { await removeSource(sourceMediaIdsToRemove); }
        catch (Exception exception)
        {
            return new(newMedia, duplicates, SourceConsumed: false,
                $"The destination import committed. Reopen Import collection to resume source cleanup. {exception.Message}");
        }

        var warning = await CompleteReceiptAsync(importAccess, sourceMediaIdsToRemove);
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

    private static async Task VerifyCommittedMediaAsync(ImportAccess importAccess, CollectionImportReceipt collectionImportReceipt)
    {
        foreach (var collectionImportCounterpart in collectionImportReceipt.Counterparts)
        {
            var imageRecord = await importAccess.Target.GalleryStore.TryReadRecordAsync(collectionImportCounterpart.TargetId, importAccess.TargetKey);
            if (imageRecord is null || !imageRecord.ContentSha256.Equals(collectionImportCounterpart.ContentHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Imported media changed before source cleanup. The remaining source media was preserved.");
            await StoredMediaProcessor.VerifyContentAsync(imageRecord, importAccess.TargetKey);
        }
    }

    private static async Task DiscardPreparationAsync(ImportAccess importAccess, CollectionImportReceipt collectionImportReceipt)
    {
        var galleryStore = importAccess.Target.GalleryStore;
        foreach (var collectionImportCounterpart in collectionImportReceipt.Counterparts)
        {
            if (collectionImportCounterpart.NewPath is not { } path) continue;
            if (await galleryStore.TryReadRecordAsync(collectionImportCounterpart.TargetId, importAccess.TargetKey) is not null)
                throw new InvalidOperationException("The interrupted import references a live destination record.");
            if (File.Exists(collectionImportCounterpart.StagingPath)) File.Delete(collectionImportCounterpart.StagingPath);
            if (!File.Exists(path)) continue;
            await StoredMediaProcessor.VerifyCiphertextAsync(path, collectionImportCounterpart.TargetId, importAccess.TargetKey);
            File.Delete(path);
        }
        await galleryStore.DeleteSettingsAsync(importAccess.TargetKey, CollectionImportReceipt.SettingId);
    }

    private static async Task<CollectionSnapshot?> ReadSnapshotAsync(ImportAccess importAccess, string collectionId)
    {
        var collectionCatalog = await CollectionOrganizer.ReadCollectionsAsync(importAccess.Source, importAccess.SourceKey);
        var collectionDefinition = collectionCatalog.Collections.FirstOrDefault(collectionDefinition => collectionDefinition.Id == collectionId);
        if (collectionDefinition is null) return null;
        var sets = collectionCatalog.Sets.Where(mediaSet => mediaSet.CollectionId == collectionId).OrderBy(mediaSet => mediaSet.Order).ThenBy(set => set.Id).ToArray();
        var setIds = sets.Select(set => set.Id).ToHashSet();
        var records = (await importAccess.Source.ReadRecordsAsync(importAccess.SourceKey))
            .Where(imageRecord => imageRecord.SetId is { } setId && setIds.Contains(setId)).OrderBy(record => record.Id).ToArray();
        return new(collectionCatalog, collectionDefinition, sets, records, Fingerprint(new { collectionDefinition, sets, records }, CollectionSourceFingerprint.V1));
    }

    private static Task<CollectionImportReceipt?> ReadTargetReceiptAsync(ImportAccess importAccess) =>
        ReadReceiptAsync(importAccess.Target.GalleryStore, importAccess.TargetKey, importAccess.TargetDirectory);

    internal static async Task RelocateReceiptAsync(IGalleryStore stagedStore, byte[] key,
        string previousDirectory, string destinationDirectory)
    {
        var receipt = await ReadReceiptAsync(stagedStore, key, StorageFileSystem.ResolveDirectoryLinks(previousDirectory));
        if (receipt is null) return;

        // Catalog-only relocation keeps the staged and published media paths in place.
        var relocated = receipt with { TargetDirectory = StorageFileSystem.ResolveDirectoryLinks(destinationDirectory) };
        await stagedStore.SaveSettingsAsync(relocated, CollectionImportReceipt.SettingId, CollectionImportReceipt.Purpose, key);
    }

    private static async Task<CollectionImportReceipt?> ReadReceiptAsync(IGalleryStore galleryStore, byte[] key, string directory)
    {
        var collectionImportReceipt = await galleryStore.ReadSettingsAsync<CollectionImportReceipt>(CollectionImportReceipt.SettingId, CollectionImportReceipt.Purpose, key);
        // A backup can contain a receipt. Only its original gallery location owns the staged paths and cleanup.
        return collectionImportReceipt is not null && StorageFileSystem.PathEquals(collectionImportReceipt.TargetDirectory, directory) ? collectionImportReceipt : null;
    }

    private static CollectionImportPending Pending(CollectionImportReceipt collectionImportReceipt) =>
        new(collectionImportReceipt.SourceDirectory, collectionImportReceipt.CollectionName, collectionImportReceipt.Mode, collectionImportReceipt.DestinationCommitted);

    private static CollectionImportPreview PreviewReceipt(CollectionImportReceipt collectionImportReceipt) => new(collectionImportReceipt.CollectionName,
        collectionImportReceipt.Counterparts.Count(collectionImportCounterpart => collectionImportCounterpart.NewPath is not null), collectionImportReceipt.Counterparts.Count(item => item.NewPath is null),
        DestinationCommitted: true, Fingerprint(collectionImportReceipt));

    private static string Fingerprint<T>(T value, JsonSerializerOptions? options = null)
    {
        using var sha256 = SHA256.Create();
        using var cryptoStream = new CryptoStream(Stream.Null, sha256, CryptoStreamMode.Write);
        JsonSerializer.Serialize(cryptoStream, value, options);
        cryptoStream.FlushFinalBlock();
        return Convert.ToHexString(sha256.Hash!);
    }

    private static void RequireCurrentPreview(string expected, string actual)
    {
        if (expected != actual)
            throw new InvalidOperationException("The import changed after preview. Review the import again.");
    }

    private static void RequireMatchingSource(ImportAccess importAccess, CollectionImportReceipt? collectionImportReceipt)
    {
        if (collectionImportReceipt is not null && (collectionImportReceipt.SourceIdentity != importAccess.SourceIdentity
            || !StorageFileSystem.PathEquals(collectionImportReceipt.SourceDirectory, importAccess.SourceVault.Root)))
            throw new InvalidOperationException("Resume the interrupted collection import from its original source gallery first.");
    }

    private static void RequireMatchingSelection(ImportAccess importAccess, CollectionImportReceipt? collectionImportReceipt, string collectionId,
        CollectionImportMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        RequireMatchingSource(importAccess, collectionImportReceipt);
        if (collectionImportReceipt is not null && (collectionImportReceipt.CollectionId != collectionId || collectionImportReceipt.Mode != mode))
            throw new InvalidOperationException("Resume the interrupted collection import using its original collection and mode.");
    }

    private sealed record ImportAccess(VaultStore SourceVault, IGalleryStore Source, byte[] SourceKey,
        GalleryLocation Target, string TargetDirectory, byte[] TargetKey, string SourceIdentity, CancellationToken CancellationToken);
    private sealed record CollectionSnapshot(CollectionCatalog CollectionCatalog, CollectionDefinition CollectionDefinition,
        MediaSet[] Sets, ImageRecord[] Records, string Version);
    private sealed record PlanItem(ImageRecord Source, ImageRecord? Duplicate);
    private sealed record ImportPlan(CollectionSnapshot CollectionSnapshot, CollectionCatalog CollectionCatalog, TagCatalog? TagCatalog,
        IReadOnlyList<PlanItem> PlanItems, string Version);
    private sealed record PreparedItem(ImageRecord Source, ImageRecord? Duplicate, ImageRecord Target)
    {
        public CollectionImportCounterpart Counterpart => new(Source.Id, Target.Id, (Duplicate ?? Target).ContentSha256,
            Duplicate is null ? Target.StoredPath : null);
    }
    private sealed record PreparedImport(CollectionCatalog? CollectionCatalog, TagCatalog? TagCatalog, PreparedItem[] PreparedItems, CollectionImportReceipt CollectionImportReceipt);
}
