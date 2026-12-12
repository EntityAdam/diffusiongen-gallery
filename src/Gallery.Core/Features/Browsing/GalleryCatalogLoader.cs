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
    GalleryLifetime galleryLifetime, VaultSession vaultSession, MediaStorageIndex mediaStorageIndex, GalleryDriveQueue driveQueue) : IGalleryCatalog
{
    private const string GalleryLoadActivityName = "gallery.load";
    private const string GalleryLoadElapsedMetricName = "gallery.load.elapsed_ms";

    public async Task<GalleryCatalog> LoadInitialPageAsync(int pageSize = 49, bool markedOnly = false, CancellationToken cancellationToken = default)
    {
        GalleryCatalogValidator.ValidatePageSize(pageSize);
        return await ReadUnlockedAsync(async (store, _, key, token) =>
        {
            var snapshot = await ReadInitialSnapshotAsync(store, pageSize, markedOnly, key, token);
            token.ThrowIfCancellationRequested();
            return CanCompleteBrowseCatalog(snapshot) ? await CompleteBrowseCatalogAsync(store, snapshot, key, token) : snapshot;
        }, cancellationToken);
    }

    public async Task<GalleryCatalog> LoadCatalogAsync(CancellationToken cancellationToken = default) =>
        await ReadUnlockedAsync(async (store, generation, key, token) =>
        {
            var snapshot = await ReadSnapshotAsync(store, key, token);
            token.ThrowIfCancellationRequested();
            if (generation.IsRevoked) throw new OperationCanceledException("The gallery session ended.");
            return snapshot.IsCurrent ? await CompleteBrowseCatalogAsync(store, snapshot, key, token) : snapshot;
        }, cancellationToken);

    public async Task<List<ImageRecord>> ReloadRecordsAsync(IEnumerable<string> ids, CancellationToken cancellationToken = default)
    {
        var capturedIds = ids.ToArray();
        return await ReadUnlockedAsync((store, _, key, token) => store.ReadBrowseRecordsAsync(capturedIds, key, token),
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
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, generation.RevocationToken);
        var token = linked.Token;
        try
        {
            var store = galleryLifetime.Current.GalleryStore;
            return await DatabaseThreadScheduler.Shared.RunAsync(
                () => read(store, generation, lease.Bytes, token), token);
        }
        catch (Exception error) when (IsCanceledStorageFailure(error, token))
        {
            throw new OperationCanceledException("The operation was canceled.", error, token);
        }
    }

    private static async Task<GalleryCatalog> ReadInitialSnapshotAsync(
        IGalleryBrowseReader reader, int pageSize, bool markedOnly, byte[] key, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var mode = markedOnly ? InitialPageMode.Marked : InitialPageMode.Active;
        var page = await reader.ReadInitialPageAsync(pageSize, mode, key, token);
        // An invalidated index is rebuilt from one consistent snapshot.
        return page ?? await ReadSnapshotAsync(reader, key, token);
    }

    private static async Task<GalleryCatalog> ReadSnapshotAsync(IGalleryBrowseReader reader, byte[] key, CancellationToken token)
    {
        using var activity = VaultOpenTelemetry.Source.StartActivity(GalleryLoadActivityName);
        var started = VaultOpenTelemetry.Start(activity);
        try { return await reader.ReadCatalogSnapshotAsync(key, token); }
        finally { VaultOpenTelemetry.Record(activity, GalleryLoadElapsedMetricName, started); }
    }

    private async Task<GalleryCatalog> CompleteBrowseCatalogAsync(IGalleryStore store, GalleryCatalog snapshot, byte[] key, CancellationToken token)
    {
        // Normal catalogs take only the empty backfill/index checks. Legacy backfills retain the existing behavior.
        await store.Gate.WaitAsync(token);
        try
        {
            if (await store.ReadStorageRevisionAsync(key, token) != snapshot.Revision) return snapshot with { IsCurrent = false };
            await store.BackfillFingerprintsAsync(key, token);
            snapshot = await BackfillGenerationAsync(store, snapshot, key, token);
        }
        finally { store.Gate.Release(); }
        await mediaStorageIndex.ScheduleAsync(snapshot.Records, key, token);
        // Observing a previous drive failure only awaits that run; it is not cancellable work.
        await driveQueue.StartAfterObservingPreviousFailureAsync();
        token.ThrowIfCancellationRequested();
        return snapshot;
    }

    /// <summary>Counts catalog entries without reading or decoding media records.</summary>
    public async Task<long> CountRecordsAsync(CancellationToken cancellationToken = default) =>
        await ReadUnlockedAsync(async (store, _, key, token) =>
        {
            var count = await store.CountRecordsAsync(key, token);
            token.ThrowIfCancellationRequested();
            return count;
        }, cancellationToken);

    public async Task<List<ImageRecord>> ListAsync(CancellationToken cancellationToken = default) =>
        await ReadUnlockedAsync(async (store, _, key, token) =>
        {
            var records = await store.ReadRecordsAsync(key, token);
            token.ThrowIfCancellationRequested();
            return records;
        }, cancellationToken);

    public async Task<List<ImageRecord>> LoadAsync(CancellationToken cancellationToken = default) =>
        await ReadUnlockedAsync((store, _, key, token) => LoadGalleryWithKeyAsync(store, key, token), cancellationToken);

    private async Task<List<ImageRecord>> LoadGalleryWithKeyAsync(IGalleryStore store, byte[] key, CancellationToken token)
    {
        using var activity = VaultOpenTelemetry.Source.StartActivity(GalleryLoadActivityName);
        var started = VaultOpenTelemetry.Start(activity);
        List<ImageRecord> records;
        try
        {
            await store.Gate.WaitAsync(token);
            VaultOpenTelemetry.Record(activity, "gallery.load.gate_wait_ms", started);
            try
            {
                var revision = await store.ReadStorageRevisionAsync(key, token);
                records = await store.ReadRecordsAsync(key, token);
                token.ThrowIfCancellationRequested();
                var backfillStarted = VaultOpenTelemetry.Start(activity);
                await store.BackfillFingerprintsAsync(key, token);
                VaultOpenTelemetry.Record(activity, "gallery.load.backfill_fingerprint_ms", backfillStarted);
                backfillStarted = VaultOpenTelemetry.Start(activity);
                var snapshot = new GalleryCatalog(records, revision, records.Count, IsComplete: true, IsCurrent: true, CacheHit: false);
                records = (await BackfillGenerationAsync(store, snapshot, key, token)).Records;
                VaultOpenTelemetry.Record(activity, "gallery.load.backfill_generation_ms", backfillStarted);
            }
            finally { store.Gate.Release(); }
            var scheduleStarted = VaultOpenTelemetry.Start(activity);
            await mediaStorageIndex.ScheduleAsync(records, key, token);
            token.ThrowIfCancellationRequested();
            VaultOpenTelemetry.Record(activity, "gallery.load.schedule_media_index_ms", scheduleStarted);
            driveQueue.Start();
            return records;
        }
        finally { VaultOpenTelemetry.Record(activity, GalleryLoadElapsedMetricName, started); }
    }

    /// <summary>Parses ComfyUI metadata once for records imported before (or with an older) parser.</summary>
    private static async Task<GalleryCatalog> BackfillGenerationAsync(IGalleryStore store, GalleryCatalog snapshot,
        byte[] key, CancellationToken token)
    {
        var staleRecords = SelectStaleRecords(snapshot.Records);
        if (Activity.Current is { OperationName: GalleryLoadActivityName } activity)
            activity.SetTag("gallery.load.backfill_generation_count", staleRecords.Count);
        if (staleRecords.Count == 0) return snapshot;

        var records = snapshot.Records.ToList();
        var refreshed = new List<ImageRecord>(staleRecords.Count);
        foreach (var (record, index) in staleRecords)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var imageWithRefreshedGenerationMetadata = RefreshGenerationMetadata(record);
                records[index] = imageWithRefreshedGenerationMetadata;
                refreshed.Add(imageWithRefreshedGenerationMetadata);
            }
            catch (Exception exception) when (exception is InvalidOperationException or CryptographicException or StoredMetadataFormatException)
            {
                throw new InvalidOperationException($"Could not backfill generation metadata for media item '{record.Id}'.", exception);
            }
        }

        try
        {
            var committedRevision = await store.RefreshGenerationMetadataAsync(snapshot, refreshed, key, token);
            return snapshot with { Records = records, Revision = committedRevision };
        }
        catch (CatalogRevisionConflictException)
        {
            return snapshot with { IsCurrent = false };
        }
    }

    private static List<(ImageRecord Record, int Index)> SelectStaleRecords(IReadOnlyList<ImageRecord> records) =>
        records.Select((record, index) => (Record: record, Index: index))
            .Where(item => item.Record.MetadataVersion < ComfyMetadata.Version).ToList();

    private static ImageRecord RefreshGenerationMetadata(ImageRecord record) => record with
    {
        Generation = ComfyMetadata.Extract(record.Metadata),
        MetadataVersion = ComfyMetadata.Version
    };

    private static bool CanCompleteBrowseCatalog(GalleryCatalog snapshot) => snapshot.IsComplete && snapshot.IsCurrent;

    private static bool IsCanceledStorageFailure(Exception error, CancellationToken cancellationToken) =>
        cancellationToken.IsCancellationRequested && error is (DbException or CatalogStorageException);

    public List<ImageRecord> Filter(IEnumerable<ImageRecord> records, GalleryFilter filter,
        IReadOnlySet<string>? awaitingApprovalIds = null)
    {
        GalleryCatalogValidator.ValidateFilterArguments(records, filter);
        return GalleryFilterProcessor.Filter(filter, records, awaitingApprovalIds).ToList();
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
