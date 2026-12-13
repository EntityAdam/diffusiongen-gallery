using Bunit;
using Gallery.Core.Models;
using Gallery.Web.Components.Features.Collections;
using Gallery.Web.Components.Pages;
using Gallery.Web.Components.Workspace;
using Gallery.Web.Components.Features.Media;
using Microsoft.AspNetCore.Components;

namespace Gallery.Tests;

internal static class GalleryInteractions
{
    internal static async Task<(IRenderedComponent<Home> Root, WorkspaceSession Session)> RenderHomeAsync(
        BunitContext ui, string? route = null)
    {
        var root = ui.Render<Home>(p => p.Add(c => c.Route, route));
        await root.WaitForElementAsync(".workspace-sidebar", TimeSpan.FromSeconds(5));
        return (root, root.FindComponent<GalleryWorkspace>().Instance.Session);
    }

    internal static async Task OpenNotesAsync(IRenderedComponent<Home> root, WorkspaceSession session,
        ImageRecord image, string draft)
    {
        await root.InvokeAsync(session.Catalog.ReloadAsync);
        await root.InvokeAsync(() => session.Presentation.OpenAsync(image));
        await root.WaitForElementAsync("#description", TimeSpan.FromSeconds(5));
        await root.Find("#description").InputAsync(draft);
        Assert.True(root.FindComponent<MediaDetailDialog>().Instance.NotesDirty);
    }

    internal static Task ChooseAsync(IRenderedComponent<Home> root, string choice) =>
        root.FindComponent<UnsavedChangesDialog>().FindAll("button")
            .Single(button => button.TextContent.Trim() == choice).ClickAsync();

    internal static async Task CreateDestinationAsync(IRenderedComponent<CollectionDestinationDialog> dialog)
    {
        await dialog.WaitForElementAsync("#destination-collection:not([disabled])", TimeSpan.FromSeconds(5));
        async Task CreateAsync(string id, string name)
        {
            await dialog.Find("#" + id).ClickAsync();
            await dialog.Find(".is-open input").InputAsync(name);
            await dialog.Find(".is-open .advanced-select-create-button").ClickAsync();
        }
        await CreateAsync("destination-collection", "New collection");
        await CreateAsync("destination-set", "New set");
    }

    internal static async Task SelectDestinationAsync<T>(IRenderedComponent<T> root, string collection, string set)
        where T : IComponent
    {
        await root.WaitForElementAsync("#destination-collection:not([disabled])", TimeSpan.FromSeconds(5));
        await root.Find("#destination-collection").ClickAsync();
        await ChooseAsync(collection);
        await root.Find("#destination-set").ClickAsync();
        await ChooseAsync(set);

        Task ChooseAsync(string label) => root.FindAll(".is-open [role=option]")
            .Single(option => option.QuerySelector(".advanced-select-option-label")?.TextContent == label).ClickAsync();
    }

    internal static IRenderedComponent<FullscreenViewer> RenderViewer(BunitContext ui, ImageRecord[] images,
        bool reviewMode, Action<ImageRecord> changed, string initialId = "")
    {
        ui.JSInterop.Setup<string>("galleryViewer.createImageUrl", _ => true).SetResult("blob:test-image");
        return ui.Render<FullscreenViewer>(p => p.Add(c => c.Images, images)
            .Add(c => c.InitialId, initialId)
            .Add(c => c.InitialPreview, "test-preview")
            .Add(c => c.ReviewMode, reviewMode)
            .Add(c => c.OnImageChanged, changed)
            .Add(c => c.OnCollectionChanged, (CollectionMutation mutation) =>
            {
                foreach (var record in mutation.ChangedRecords) changed(record);
            }));
    }
}
