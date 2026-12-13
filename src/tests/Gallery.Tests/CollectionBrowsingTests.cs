using System.Collections;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Gallery.Core.Models;
using Gallery.Web.Components.Features.Collections;
using Gallery.Web.Components.Features.Media;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class CollectionBrowsingTests
{
    private static readonly CollectionCatalog Catalog = new(
        [new("a", "First", DateTimeOffset.UtcNow), new("b", "Second", DateTimeOffset.UtcNow)],
        [new("s1", "a", "One", 1), new("s2", "a", "Two", 0), new("s3", "b", "Three", 0)]);

    [Fact]
    public void CountsAndMembershipEnumerateTheSourceOnceAndRespectTrash()
    {
        var source = new CountingImages([
            new() { Id = "one", SetId = "s1" }, new() { Id = "two", SetId = "s2" },
            new() { Id = "three", SetId = "s3", IsMarkedForDeletion = true }, new() { Id = "inbox" }
        ]);
        var index = CollectionBrowsingIndex.Create(Catalog, source, false);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(2, index.MediaByCollection["a"].Count());
            Assert.Empty(index.MediaByCollection["b"]);
            Assert.Single(index.MediaBySet[null]);
            Assert.Equal(new[] { "s2", "s1" }, index.SetsByCollection["a"].Select(set => set.Id));
        }
        Assert.Equal(1, source.Enumerations);
        var withTrash = CollectionBrowsingIndex.Create(Catalog, source, true);
        Assert.Single(withTrash.MediaByCollection["b"]);
    }

    [Fact]
    public void MediaProjectionReusesWorkAndInvalidatesForFiltersLocationAndSnapshots()
    {
        using var vault = new TestVault();
        var source = new CountingImages([
            new() { Id = "one", SetId = "s1", Rating = 5, IsFavorite = true, Name = "first", SetOrder = 1 },
            new() { Id = "two", SetId = "s1", Name = "second", SetOrder = 0 },
            new() { Id = "trash", SetId = "s1", Name = "deleted", IsMarkedForDeletion = true },
            new() { Id = "inbox", Name = "unorganized" }
        ]);
        var projection = new CollectionMediaProjection(vault.Scope.Catalog);
        var set = new CollectionLocation("a", "s1");
        var initial = projection.GetMedia(Catalog, source, set);
        Assert.Equal(new[] { "two", "one" }, initial.Select(image => image.Id));
        Assert.Same(initial, projection.GetMedia(Catalog, source, set));
        Assert.Equal(1, source.Enumerations);

        Assert.Equal("one", Assert.Single(projection.GetMedia(Catalog, source, set, favoritesOnly: true)).Id);
        Assert.Equal("one", Assert.Single(projection.GetMedia(Catalog, source, set, minRating: 5)).Id);
        Assert.Equal("two", Assert.Single(projection.GetMedia(Catalog, source, set, query: "second")).Id);
        Assert.Equal(1, source.Enumerations);
        Assert.Equal(3, projection.GetMedia(Catalog, source, set, includeTrash: true).Count);
        var inbox = new CollectionLocation(Unorganized: true);
        Assert.Equal("inbox", Assert.Single(projection.GetMedia(Catalog, source, inbox, includeTrash: true)).Id);
        Assert.Equal(4, projection.GetMedia(Catalog, source, inbox, choosingMedia: true, includeTrash: true).Count);
        Assert.Empty(projection.GetMedia(Catalog, source, new("a"), includeTrash: true));
        var all = new CollectionLocation("a", AllMedia: true);
        Assert.Equal(3, projection.GetMedia(Catalog, source, all, includeTrash: true).Count);
        var moved = Catalog with { Sets = [new("s1", "b", "Moved", 0)] };
        Assert.Empty(projection.GetMedia(moved, source, all, includeTrash: true));
        Assert.Equal("new", Assert.Single(projection.GetMedia(moved, [new ImageRecord { Id = "new" }], inbox)).Id);
    }

    [Fact]
    public async Task CurationUpdatesTheSnapshotWithoutReloadAndRefreshUsesOnlyTheParentSnapshot()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        var reloads = 0;
        ImageRecord? changed = null;
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var root = ui.Render<WorkspaceHost>(p => p.Add(c => c.Images, [image])
            .Add(c => c.Changed, value => changed = value)
            .Add(c => c.Reload, () =>
            {
                reloads++;
                return Task.FromResult<(CollectionCatalog, IReadOnlyList<ImageRecord>)>((Catalog, []));
            }));
        var workspace = root.FindComponent<CollectionsWorkspace>().Instance;
        await root.Find("button[aria-label='Rate 5 out of 5 stars']").ClickAsync();
        Assert.Equal(0, reloads);
        Assert.Equal(5, changed!.Rating);
        Assert.Equal(5, Assert.Single(workspace.Images).Rating);
        Assert.Equal(5, Assert.Single(await vault.Scope.Catalog.ListAsync()).Rating);
        await root.FindAll("button").Single(button => button.TextContent.Trim() == "Refresh").ClickAsync();
        Assert.Equal(1, reloads);
        Assert.Same(Catalog, workspace.Catalog);
        Assert.Empty(workspace.Images); // Must use the callback snapshot, rather than reread the nonempty vault.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpeningTheViewerHandsOffTheImagePreviewBeforeClosingDetails(bool isVideo)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var imported = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        var image = imported with { MediaType = isVideo ? "video" : "image" };
        using var presentation = new MediaPresentationState(vault.Scope.Vault, vault.Scope.Media,
            new ComponentRenderFixture.NoOpJsRuntime(), new(new(), (_, run) => run(), () => { }));
        await presentation.OpenAsync(image, [image]);
        var preview = presentation.Preview;
        Assert.NotEmpty(preview);

        presentation.OpenViewer([], image.Id);

        Assert.Null(presentation.Selected);
        Assert.Equal("", presentation.Preview);
        Assert.Equal(isVideo ? "" : preview, presentation.ViewerInitialPreview);
    }

    [Fact]
    public async Task ViewerUsesTheDetailPreviewWithoutOpeningTheOriginalAgain()
    {
        // No unlocked vault: loading the original would fail. The supplied preview should suffice.
        using var vault = new TestVault();
        var js = new PreviewJsRuntime();
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        ui.Services.AddSingleton<IJSRuntime>(js);
        var viewer = ui.Render<FullscreenViewer>(p => p.Add(c => c.Images, [new ImageRecord { Id = "image" }])
            .Add(c => c.InitialId, "image").Add(c => c.InitialPreview, "data:image/png;base64,aW1hZ2U="));
        Assert.Single(viewer.FindAll("img[src='blob:detail-preview']"));
        Assert.Empty(viewer.FindAll("[role=alert]"));
        await viewer.InvokeAsync(() => viewer.Instance.HandleKey("escape"));
        await ui.DisposeComponentsAsync();
        Assert.Equal("blob:detail-preview", Assert.Single(js.Released));
    }

    [Fact]
    public async Task ViewerCacheReleasesAUrlCreatedDuringPrefetchShutdown()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "prefetch.png", "folder");
        var url = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var js = new PreviewJsRuntime(url.Task);
        var cache = new ViewerMediaCache(vault.Scope.Media, js);
        var prefetch = cache.PrefetchAsync(image);
        Task? shutdown = null;
        try
        {
            await js.Creating.Task.WaitAsync(TimeSpan.FromSeconds(5));
            shutdown = cache.DisposeAsync().AsTask();
            Assert.False(shutdown.IsCompleted);
        }
        finally { url.SetResult("blob:prefetched"); }

        Assert.False(await prefetch.WaitAsync(TimeSpan.FromSeconds(5)));
        await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
        await cache.DisposeAsync();
        Assert.Equal("blob:prefetched", Assert.Single(js.Released));
        Assert.Equal("", await cache.LoadAsync(image, full: false));
    }

    private sealed class CountingImages(ImageRecord[] images) : IReadOnlyList<ImageRecord>
    {
        public int Enumerations { get; private set; }
        public int Count => images.Length;
        public ImageRecord this[int index] => images[index];
        public IEnumerator<ImageRecord> GetEnumerator() { Enumerations++; return ((IEnumerable<ImageRecord>)images).GetEnumerator(); }
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class WorkspaceHost : ComponentBase
    {
        [Parameter] public IReadOnlyList<ImageRecord> Images { get; set; } = [];
        [Parameter] public Action<ImageRecord>? Changed { get; set; }
        [Parameter] public Func<Task<(CollectionCatalog, IReadOnlyList<ImageRecord>)>> Reload { get; set; } = null!;
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<CollectionsWorkspace>(0);
            builder.AddAttribute(1, nameof(CollectionsWorkspace.Images), Images);
            builder.AddAttribute(2, nameof(CollectionsWorkspace.Location), new CollectionLocation(Unorganized: true));
            builder.AddAttribute(3, nameof(CollectionsWorkspace.Reload), Reload);
            builder.AddAttribute(4, nameof(CollectionsWorkspace.ImageChanged), EventCallback.Factory.Create<ImageRecord>(this, value =>
            {
                Images = Images.Select(image => image.Id == value.Id ? value : image).ToArray();
                Changed?.Invoke(value);
            }));
            builder.CloseComponent();
        }
    }

    private sealed class PreviewJsRuntime(Task<string>? pendingUrl = null) : IJSRuntime
    {
        public TaskCompletionSource Creating { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public List<string> Released { get; } = [];
        public async ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            if (identifier == "galleryViewer.createImageUrl")
            {
                Creating.TrySetResult();
                return (T)(object)(pendingUrl is null ? "blob:detail-preview" : await pendingUrl);
            }
            if (identifier == "galleryViewer.releaseImageUrls") Released.AddRange((string[])args![0]!);
            return default!;
        }
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<T>(identifier, args);
    }
}
