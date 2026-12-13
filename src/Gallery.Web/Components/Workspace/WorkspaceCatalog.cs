using Gallery.Core.Models;
using Gallery.Core.Services;

namespace Gallery.Web.Components.Workspace;

// One instance belongs to one unlocked workspace. Background publications use
// its renderer dispatcher, and generations prevent old loads surviving a reload/lock.
public sealed class WorkspaceCatalog(IGalleryVault vault, IGalleryCatalog catalog, IGalleryCollections galleryCollections,
    IGalleryTags galleryTags, ILogger logger, Func<Func<Task>, Task> dispatch) : IDisposable, IAsyncDisposable
{
    public IReadOnlyList<ImageRecord> Images { get; private set; } = [];
    public IReadOnlyDictionary<string, ImageRecord> ImagesById { get; private set; } = new Dictionary<string, ImageRecord>();
    public CollectionCatalog Collections { get; private set; } = CollectionCatalog.Empty;
    public IReadOnlyList<string> Tags { get; private set; } = [];
    public IEnumerable<string> AllTags => Tags.Concat(Images.SelectMany(image => SplitTags(image.Tags)))
        .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);
    public bool IsPartial { get; private set; }
    public bool IsLoading { get; private set; }
    public string LoadError { get; private set; } = "";
    public event Func<Task>? Changed;
    internal event Func<IReadOnlyList<ImageRecord>, bool, Task>? RecordsChanged;

    private long generation;
    private CancellationTokenSource? cancellation;
    private Task load = Task.CompletedTask;
    private bool disposed;

    private static IEnumerable<string> SplitTags(string tags) =>
        tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    internal bool CanRead => !disposed && vault.IsUnlocked;
    private bool IsCurrent(long revision) => CanRead && revision == generation;
    private async Task NotifyAsync(long revision)
    {
        if (Changed is not { } handlers) return;
        foreach (Func<Task> handler in handlers.GetInvocationList())
        {
            if (!IsCurrent(revision)) return;
            await handler();
        }
    }

    public async Task OpenAsync(int pageSize, bool trash)
    {
        if (!CanRead) return;
        CancelLoad();
        var revision = generation;
        var initial = await catalog.LoadInitialPageAsync(pageSize, trash);
        if (!IsCurrent(revision)) return;
        await PublishAsync(initial.ImageRecords, revision, !initial.IsComplete || !initial.IsCurrent);
        if (IsCurrent(revision) && IsPartial) StartLoad();
    }

    public async Task ReloadAsync()
    {
        if (!CanRead) return;
        CancelLoad();
        var revision = generation;
        List<ImageRecord> records;
        var partial = IsPartial;
        if (partial) records = await catalog.ReloadRecordsAsync(Images.Select(image => image.Id));
        else
        {
            var snapshot = await catalog.LoadCatalogAsync();
            if (!IsCurrent(revision)) return;
            records = snapshot.ImageRecords;
            partial = !snapshot.IsCurrent;
        }
        if (!IsCurrent(revision)) return;
        await PublishAsync(records, revision, partial);
        if (IsCurrent(revision) && IsPartial) StartLoad();
    }

    private async Task PublishAsync(IReadOnlyList<ImageRecord> records, long revision, bool partial)
    {
        var collections = await galleryCollections.LoadCollectionCatalogAsync();
        var tags = await galleryTags.LoadTagNamesAsync();
        if (!IsCurrent(revision)) return;
        Images = records;
        ImagesById = records.ToDictionary(image => image.Id);
        Collections = collections;
        Tags = tags;
        IsPartial = partial;
        IsLoading = false;
        LoadError = "";
        await NotifyAsync(revision);
    }

    public Task UpdateAsync(ImageRecord updated) => UpdateAsync([updated], reloadThumbnails: false);

    public Task ApplyCollectionMutationAsync(CollectionMutation mutation) =>
        UpdateAsync(mutation.ChangedRecords, reloadThumbnails: false, collections: mutation.UpdatedCatalog);

    internal Task UpdateAsync(IReadOnlyList<ImageRecord> updated, bool reloadThumbnails) =>
        UpdateAsync(updated, reloadThumbnails, collections: null);

    private async Task UpdateAsync(IReadOnlyList<ImageRecord> updated, bool reloadThumbnails, CollectionCatalog? collections)
    {
        if (!CanRead || (updated.Count == 0 && collections is null)) return;
        if (updated.Count > 0) ApplyRecordUpdates(updated);
        if (collections is not null) Collections = collections;
        if (IsPartial) StartLoad();
        var revision = generation;
        if (collections is not null) await NotifyAsync(revision);
        if (updated.Count > 0) await NotifyRecordsAsync(updated, reloadThumbnails, revision);
    }

    private void ApplyRecordUpdates(IReadOnlyList<ImageRecord> updated)
    {
        Tags = AllTags.Concat(updated.SelectMany(image => SplitTags(image.Tags))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var edits = updated.ToDictionary(image => image.Id);
        Images = Images.Select(image => edits.GetValueOrDefault(image.Id, image)).ToArray();
        var updatedIndex = ImagesById.ToDictionary(pair => pair.Key, pair => pair.Value);
        foreach (var image in updated) updatedIndex[image.Id] = image;
        ImagesById = updatedIndex;
    }

    private async Task NotifyRecordsAsync(IReadOnlyList<ImageRecord> updated, bool reloadThumbnails, long revision)
    {
        if (RecordsChanged is not { } handlers) return;
        foreach (Func<IReadOnlyList<ImageRecord>, bool, Task> handler in handlers.GetInvocationList())
        {
            if (!IsCurrent(revision)) return;
            await handler(updated, reloadThumbnails);
        }
    }

    public void RetryLoad()
    {
        if (IsPartial && !IsLoading) StartLoad();
    }

    private void CancelLoad()
    {
        generation++;
        cancellation?.Cancel();
        IsLoading = false;
    }

    private void StartLoad()
    {
        var previous = load;
        CancelLoad();
        if (!CanRead) return;
        var next = new CancellationTokenSource();
        cancellation = next;
        var revision = generation;
        IsLoading = true;
        LoadError = "";
        load = FinishLoadAsync(previous, revision, next);
    }

    private async Task FinishLoadAsync(Task previous, long revision, CancellationTokenSource source)
    {
        try
        {
            await previous;
            // Prioritize the initial render and thumbnail requests.
            await Task.Delay(250, source.Token);
            var snapshot = await catalog.LoadCatalogAsync(source.Token);
            if (!IsCurrent(revision) || source.IsCancellationRequested) return;
            await dispatch(async () =>
            {
                if (!IsCurrent(revision) || source.IsCancellationRequested) return;
                if (!snapshot.IsCurrent) { StartLoad(); return; }
                await PublishAsync(snapshot.ImageRecords, revision, partial: false);
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!IsCurrent(revision)) return;
            await dispatch(async () =>
            {
                if (!IsCurrent(revision)) return;
                logger.LogError(exception, "Background catalog load failed");
                LoadError = "The rest of the library could not be loaded. The initial page is still available.";
                IsLoading = false;
                await NotifyAsync(revision);
            });
        }
        finally
        {
            if (ReferenceEquals(cancellation, source)) { cancellation = null; load = Task.CompletedTask; }
            source.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await load;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CancelLoad();
        Changed = null;
        RecordsChanged = null;
        Images = [];
        ImagesById = new Dictionary<string, ImageRecord>();
        Collections = CollectionCatalog.Empty;
        Tags = [];
        IsPartial = false;
        LoadError = "";
    }
}
