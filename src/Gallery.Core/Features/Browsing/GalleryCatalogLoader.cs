using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Browsing.Validators;
using Gallery.Core.Features.Browsing.Filtering;
using Gallery.Core.Features.Ingestion.Metadata;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Storage;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Core.Features.Browsing;

internal sealed class GalleryCatalogLoader(
    GalleryLifetime galleryLifetime, VaultSession vaultSession, MediaStorageIndex mediaStorageIndex, GalleryDriveQueue galleryDriveQueue) : IGalleryCatalog
{
    private const string GalleryLoadActivityName = "gallery.load";
    private const string GalleryLoadElapsedMetricName = "gallery.load.elapsed_ms";

    public async Task<GalleryCatalog> LoadInitialPageAsync(int pageSize = 49, bool markedOnly = false, CancellationToken cancellationToken = default)
    {
        GalleryCatalogValidator.ValidatePageSize(pageSize);
        return await ReadUnlockedAsync(async (galleryStore, _, key, token) =>
        {
            var galleryCatalog = await ReadInitialSnapshotAsync(galleryStore, pageSize, markedOnly, key, token);
            token.ThrowIfCancellationRequested();
            return CanCompleteBrowseCatalog(galleryCatalog) ? await CompleteBrowseCatalogAsync(galleryStore, galleryCatalog, key, token) : galleryCatalog;
        }, cancellationToken);
    }

    public async Task<GalleryCatalog> LoadCatalogAsync(CancellationToken cancellationToken = default) =>
        await ReadUnlockedAsync(async (galleryStore, unlockedVaultSession, key, token) =>
        {
            var galleryCatalog = await ReadSnapshotAsync(galleryStore, key, token);
            token.ThrowIfCancellationRequested();
            if (unlockedVaultSession.IsRevoked) throw new OperationCanceledException("The gallery session ended.");
            return galleryCatalog.IsCurrent ? await CompleteBrowseCatalogAsync(galleryStore, galleryCatalog, key, token) : galleryCatalog;
        }, cancellationToken);

    public async Task<List<ImageRecord>> ReloadRecordsAsync(IEnumerable<string> recordIds, CancellationToken cancellationToken = default)
    {
        var requestedRecordIds = recordIds.ToArray();
        return await ReadUnlockedAsync((galleryStore, _, key, token) => galleryStore.ReadBrowseRecordsAsync(requestedRecordIds, key, token),
            cancellationToken);
    }

    /// <summary>
    /// Runs one catalog read with a leased key and a token that also observes vault lock. Storage failures caused by that
    /// cancellation surface as <see cref="OperationCanceledException"/> so every entry point reports cancellation alike.
    /// </summary>
    /// <remarks>
    /// No <c>Task.Run</c>: the store dispatches its blocking driver work to dedicated catalog threads
    /// (<see cref="DatabaseThreadScheduler"/>), so awaiting it here does not block the caller's thread.
    /// </remarks>
    private async Task<T> ReadUnlockedAsync<T>(Func<IGalleryStore, UnlockedVaultSession, byte[], CancellationToken, Task<T>> read,
        CancellationToken cancellationToken)
    {
        var generation = vaultSession.AcquireUnlockedSession();
        using var lease = generation.Borrow();
        using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, generation.RevocationToken);
        var token = cancellationTokenSource.Token;
        try
        {
            var galleryStore = galleryLifetime.Current.GalleryStore;
            return await DatabaseThreadScheduler.Shared.RunAsync(
                () => read(galleryStore, generation, lease.Bytes, token), token);
        }
        catch (Exception exception) when (IsCanceledStorageFailure(exception, token))
        {
            throw new OperationCanceledException("The operation was canceled.", exception, token);
        }
    }

    private static async Task<GalleryCatalog> ReadInitialSnapshotAsync(
        IGalleryBrowseReader galleryBrowseReader, int pageSize, bool shouldLoadOnlyMarkedRecords, byte[] key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var mode = shouldLoadOnlyMarkedRecords ? InitialPageMode.Marked : InitialPageMode.Active;
        var page = await galleryBrowseReader.ReadInitialPageAsync(pageSize, mode, key, cancellationToken);
        // An invalidated index is rebuilt from one consistent snapshot.
        return page ?? await ReadSnapshotAsync(galleryBrowseReader, key, cancellationToken);
    }

    private static async Task<GalleryCatalog> ReadSnapshotAsync(IGalleryBrowseReader galleryBrowseReader, byte[] key, CancellationToken cancellationToken)
    {
        using var activity = VaultOpenTelemetry.ActivitySource.StartActivity(GalleryLoadActivityName);
        var started = VaultOpenTelemetry.Start(activity);
        try { return await galleryBrowseReader.ReadCatalogSnapshotAsync(key, cancellationToken); }
        finally { VaultOpenTelemetry.Record(activity, GalleryLoadElapsedMetricName, started); }
    }

    private async Task<GalleryCatalog> CompleteBrowseCatalogAsync(IGalleryStore galleryStore, GalleryCatalog galleryCatalog, byte[] key, CancellationToken cancellationToken)
    {
        // Normal catalogs take only the empty backfill/index checks. Legacy backfills retain the existing behavior.
        await galleryStore.Gate.WaitAsync(cancellationToken);
        try
        {
            if (await galleryStore.ReadStorageRevisionAsync(key, cancellationToken) != galleryCatalog.Revision) return galleryCatalog with { IsCurrent = false };
            await galleryStore.BackfillFingerprintsAsync(key, cancellationToken);
            galleryCatalog = await BackfillGenerationAsync(galleryStore, galleryCatalog, key, cancellationToken);
        }
        finally { galleryStore.Gate.Release(); }
        await mediaStorageIndex.ScheduleAsync(galleryCatalog.ImageRecords, key, cancellationToken);
        // Observing a previous drive failure only awaits that run; it is not cancellable work.
        await galleryDriveQueue.StartAfterObservingPreviousFailureAsync();
        cancellationToken.ThrowIfCancellationRequested();
        return galleryCatalog;
    }

    /// <summary>Counts catalog entries without reading or decoding media records.</summary>
    public async Task<long> CountRecordsAsync(CancellationToken cancellationToken = default) =>
        await ReadUnlockedAsync(async (galleryStore, _, key, token) =>
        {
            var count = await galleryStore.CountRecordsAsync(key, token);
            token.ThrowIfCancellationRequested();
            return count;
        }, cancellationToken);

    public async Task<List<ImageRecord>> ListAsync(CancellationToken cancellationToken = default) =>
        await ReadUnlockedAsync(async (galleryStore, _, key, token) =>
        {
            var records = await galleryStore.ReadRecordsAsync(key, token);
            token.ThrowIfCancellationRequested();
            return records;
        }, cancellationToken);

    public async Task<List<ImageRecord>> LoadAsync(CancellationToken cancellationToken = default) =>
        await ReadUnlockedAsync((galleryStore, _, key, token) => LoadGalleryWithKeyAsync(galleryStore, key, token), cancellationToken);

    private async Task<List<ImageRecord>> LoadGalleryWithKeyAsync(IGalleryStore galleryStore, byte[] key, CancellationToken token)
    {
        using var activity = VaultOpenTelemetry.ActivitySource.StartActivity(GalleryLoadActivityName);
        var started = VaultOpenTelemetry.Start(activity);
        List<ImageRecord> records;
        try
        {
            await galleryStore.Gate.WaitAsync(token);
            VaultOpenTelemetry.Record(activity, "gallery.load.gate_wait_ms", started);
            try
            {
                var revision = await galleryStore.ReadStorageRevisionAsync(key, token);
                records = await galleryStore.ReadRecordsAsync(key, token);
                token.ThrowIfCancellationRequested();
                var backfillStarted = VaultOpenTelemetry.Start(activity);
                await galleryStore.BackfillFingerprintsAsync(key, token);
                VaultOpenTelemetry.Record(activity, "gallery.load.backfill_fingerprint_ms", backfillStarted);
                backfillStarted = VaultOpenTelemetry.Start(activity);
                var galleryCatalog = new GalleryCatalog(records, revision, records.Count, IsComplete: true, IsCurrent: true, WasServedFromCache: false);
                records = (await BackfillGenerationAsync(galleryStore, galleryCatalog, key, token)).ImageRecords;
                VaultOpenTelemetry.Record(activity, "gallery.load.backfill_generation_ms", backfillStarted);
            }
            finally { galleryStore.Gate.Release(); }
            var scheduleStarted = VaultOpenTelemetry.Start(activity);
            await mediaStorageIndex.ScheduleAsync(records, key, token);
            token.ThrowIfCancellationRequested();
            VaultOpenTelemetry.Record(activity, "gallery.load.schedule_media_index_ms", scheduleStarted);
            galleryDriveQueue.Start();
            return records;
        }
        finally { VaultOpenTelemetry.Record(activity, GalleryLoadElapsedMetricName, started); }
    }

    /// <summary>Parses ComfyUI metadata once for records imported before (or with an older) parser.</summary>
    private static async Task<GalleryCatalog> BackfillGenerationAsync(IGalleryStore galleryStore, GalleryCatalog galleryCatalog,
        byte[] key, CancellationToken cancellationToken)
    {
        var indexedStaleRecords = SelectStaleRecords(galleryCatalog.ImageRecords);
        if (Activity.Current is { OperationName: GalleryLoadActivityName } activity)
            activity.SetTag("gallery.load.backfill_generation_count", indexedStaleRecords.Count);
        if (indexedStaleRecords.Count == 0) return galleryCatalog;

        var records = galleryCatalog.ImageRecords.ToList();
        var refreshedRecords = new List<ImageRecord>(indexedStaleRecords.Count);
        foreach (var (record, index) in indexedStaleRecords)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var imageWithRefreshedGenerationMetadata = RefreshGenerationMetadata(record);
                records[index] = imageWithRefreshedGenerationMetadata;
                refreshedRecords.Add(imageWithRefreshedGenerationMetadata);
            }
            catch (Exception exception) when (exception is InvalidOperationException or CryptographicException or StoredMetadataFormatException)
            {
                throw new InvalidOperationException($"Could not backfill generation metadata for media item '{record.Id}'.", exception);
            }
        }

        try
        {
            var committedRevision = await galleryStore.RefreshGenerationMetadataAsync(galleryCatalog, refreshedRecords, key, cancellationToken);
            return galleryCatalog with { ImageRecords = records, Revision = committedRevision };
        }
        catch (CatalogRevisionConflictException)
        {
            return galleryCatalog with { IsCurrent = false };
        }
    }

    private static List<(ImageRecord Record, int Index)> SelectStaleRecords(IReadOnlyList<ImageRecord> records) =>
        records.Select((imageRecord, index) => (Record: imageRecord, Index: index))
            .Where(item => item.Record.MetadataVersion < ComfyMetadata.Version).ToList();

    private static ImageRecord RefreshGenerationMetadata(ImageRecord imageRecord) => imageRecord with
    {
        Generation = ComfyMetadata.Extract(imageRecord.Metadata),
        MetadataVersion = ComfyMetadata.Version
    };

    private static bool CanCompleteBrowseCatalog(GalleryCatalog galleryCatalog) => galleryCatalog.IsComplete && galleryCatalog.IsCurrent;

    private static bool IsCanceledStorageFailure(Exception exception, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested && exception is (DbException or CatalogStorageException);

    public List<ImageRecord> Filter(IEnumerable<ImageRecord> records, GalleryFilter galleryFilter,
        IReadOnlySet<string>? awaitingApprovalIds = null)
    {
        GalleryCatalogValidator.ValidateFilterArguments(records, galleryFilter);
        return GalleryFilterProcessor.Filter(galleryFilter, records, awaitingApprovalIds).ToList();
    }

    public List<PromptGroup> GroupByPrompt(IEnumerable<ImageRecord> records)
    {
        GalleryCatalogValidator.ValidateRecords(records);
        return PromptRules.GroupByPrompt(records);
    }

    public List<DiffusionModelGroup> GroupByDiffusionModel(IEnumerable<ImageRecord> records)
    {
        GalleryCatalogValidator.ValidateRecords(records);
        return DiffusionModelRules.GroupByDiffusionModel(records);
    }
}
