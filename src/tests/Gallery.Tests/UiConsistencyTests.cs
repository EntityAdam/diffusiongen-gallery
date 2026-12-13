using Bunit;
using System.IO.Compression;
using Gallery.Core.Services;
using static Gallery.Tests.GalleryInteractions;
using Microsoft.Extensions.DependencyInjection;
using Sonner = ShadCn.Blazor.Components.Sonner;
using AngleSharp.Dom;
using System.Text;
using Gallery.Core.Models;
using Gallery.Web.Components.Features.Browsing;
using Gallery.Web.Components.Features.Collections;
using Gallery.Web.Components.Features.Curation;
using Gallery.Web.Components.Features.Media;
using Gallery.Web.Components.Features.Settings;
using Gallery.Web.Components.Features.Tags;
using Gallery.Web.Components.Features.Vision;
using Gallery.Web.Components.Pages;
using Gallery.Web.Components.Shared;
using Gallery.Web.Components.Workspace;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class UiConsistencyTests
{

    private static IElement Button<T>(IRenderedComponent<T> root, string text) where T : IComponent =>
        root.FindAll("button").Single(button => button.TextContent.Trim() == text);

    private static async Task UnlockAsync(IRenderedComponent<Home> root)
    {
        await root.Find("#unlock-credential").InputAsync(TestVault.Passphrase);
        await root.Find(".gallery-unlock-form").SubmitAsync();
        await root.WaitForElementAsync(".workspace-sidebar", TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task SettingsDeepLink_RequiresUnlockAndThenOpensRequestedTab()
    {
        using var vault = new TestVault();
        await vault.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        vault.Scope.Vault.LockVault();
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var root = ui.Render<Home>(p => p.Add(c => c.Route, "settings/security"));
        Assert.Single(root.FindAll("#unlock-credential"));
        Assert.Empty(root.FindAll("#new-confirm"));
        await UnlockAsync(root);
        await root.WaitForElementAsync("#new-confirm");
    }

    [Fact]
    public async Task EndpointDeepLinkLoadsSavedSettingsAndCatalogReloadPreservesItsDraft()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Vision.SaveSettingsAsync(new VisionSettings { Model = "saved-model" });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, "settings/endpoints");
        await root.WaitForElementAsync("#model-select");
        var settings = root.FindComponent<SettingsWorkspace>().Instance;
        var endpoints = root.FindComponent<LlmEndpointSettings>().Instance;
        Assert.Equal("saved-model", endpoints.SavedSettings.Model);
        Assert.False(settings.HasUnsavedChanges);
        await root.Find("#model-select").InputAsync("unsaved-model");

        await root.InvokeAsync(session.Catalog.ReloadAsync);

        Assert.True(settings.HasUnsavedChanges);
        Assert.Same(endpoints, root.FindComponent<LlmEndpointSettings>().Instance);
        Assert.Equal("unsaved-model", root.Find("#model-select").GetAttribute("value"));
        Assert.Equal("saved-model", (await vault.Scope.Vision.LoadSettingsAsync()).Model);
    }

    [Fact]
    public async Task SidebarNavigationUsesTheSameNotesGuardAsClosingDetails()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui);
        await OpenNotesAsync(root, session, image, "unsaved notes");
        await root.Find("[aria-label='Close media details']").ClickAsync();
        await root.InvokeAsync(() => session.Navigation.SwitchWorkflowAsync("settings"));
        Assert.True(session.Guard.IsPending);
        Assert.Single(root.FindAll("#unsaved-notes-title"));
        await ChooseAsync(root, "Keep editing");

        await root.Find("button[aria-label=Settings]").ClickAsync();
        Assert.Equal("gallery", session.Navigation.Section);
        await ChooseAsync(root, "Discard changes");
        Assert.Equal("settings", session.Navigation.Section);
        Assert.Null(session.Presentation.Selected);
        Assert.Empty(Assert.Single(await vault.Scope.Catalog.ListAsync()).UserDescription);
    }

    [Fact]
    public async Task OpenTrashWaitsForTheDraftDecisionBeforeChangingTheBrowser()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "image.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, "duplicates");
        await OpenNotesAsync(root, session, image, "draft");
        await root.InvokeAsync(session.Navigation.OpenTrashAsync);
        Assert.True(session.Guard.IsPending);
        session.Guard.KeepEditing();
        Assert.Equal("duplicates", session.Navigation.Section);
        Assert.False(session.Browser.TrashActive);
        Assert.Equal(image.Id, session.Presentation.Selected?.Id);
        await root.InvokeAsync(session.Navigation.OpenTrashAsync);
        await root.InvokeAsync(session.Guard.DiscardAsync);
        Assert.Equal("gallery", session.Navigation.Section);
        Assert.True(session.Browser.TrashActive);
        Assert.Null(session.Presentation.Selected);
    }

    [Fact]
    public async Task Sidebar_KeyboardShortcutsOpensAndClosesWithoutNavigating()
    {
        using var vault = new TestVault();
        await vault.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, "settings");
        var shortcuts = root.Markup.IndexOf("aria-label=\"Keyboard shortcuts\"", StringComparison.Ordinal);
        var settings = root.Markup.IndexOf("aria-label=\"Settings\"", StringComparison.Ordinal);
        Assert.True(shortcuts >= 0 && shortcuts < settings);
        Assert.Empty(root.FindAll("#keyboard-shortcuts-title"));

        await root.Find("[aria-label='Keyboard shortcuts']").ClickAsync();
        Assert.Single(root.FindAll("[aria-labelledby=keyboard-shortcuts-title]"));
        Assert.Contains("Duplicate review", root.Markup);
        Assert.Contains("<kbd>Shift+X</kbd>", root.Markup);
        Assert.Contains("<kbd>Ctrl+Shift+L</kbd>", root.Markup);
        await root.Find("[aria-label='Close keyboard shortcuts']").ClickAsync();
        Assert.Empty(root.FindAll("#keyboard-shortcuts-title"));
        Assert.Equal("settings", session.Navigation.Section);
    }

    [Fact]
    public async Task QuickFilters_SaveAnEncryptedSnapshotAndClearOnLock()
    {
        await using var vault = new TestVault();
        await vault.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui);
        var savedFilter = new GalleryFilter { CommaSeparatedTagNames = "cat, dog", MinRating = 4 };
        await root.InvokeAsync(() => session.Browser.ApplyFilterAsync(savedFilter));
        await root.Find("button[aria-label=Filters]").ClickAsync();
        await Button(root, "Save quick filter").ClickAsync();
        await root.Find("dialog form").SubmitAsync();
        Assert.Empty(await vault.Scope.Settings.LoadViewsAsync());
        await root.Find("#quick-filter-name").InputAsync("Portraits");
        await root.InvokeAsync(() => session.Browser.ApplyFilterAsync(new GalleryFilter()));
        await root.Find("dialog form").SubmitAsync();
        var saved = Assert.Single(await vault.Scope.Settings.LoadViewsAsync());
        Assert.Equal("Portraits", saved.Name);
        Assert.Equal(savedFilter, saved.GalleryFilter);
        Assert.Single(session.Browser.QuickFilters);
        await root.Instance.TriggerAutoLock();
        Assert.False(root.HasComponent<GalleryWorkspace>());
        Assert.Empty(session.Browser.QuickFilters);
        Assert.DoesNotContain("Portraits", root.Markup);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Tagging_CancelDiscardsBothAdditionsAndRemovals(bool removeAll)
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        TagEdit? saved = null;
        var cancelled = false;
        var dialog = ui.Render<Tagging>(p => p
            .Add(c => c.Images, [new ImageRecord { Tags = "cat, dog" }])
            .Add(c => c.Save, (TagEdit edit) => saved = edit)
            .Add(c => c.Cancel, () => cancelled = true));

        await dialog.Find("[aria-label='Remove tag cat']").ClickAsync();
        if (removeAll) await dialog.Find("[aria-label='Remove tag dog']").ClickAsync();
        else
        {
            await dialog.Find(".advanced-select-value").ClickAsync();
            await dialog.Find("input[role=combobox]").InputAsync("bird");
            await dialog.Find(".advanced-select-create-button").ClickAsync();
        }

        Assert.Null(saved);
        Assert.Empty(dialog.FindAll("[aria-label='Remove tag cat']"));
        Assert.False(dialog.Find("button[type=submit]").HasAttribute("disabled"));
        await dialog.FindAll("button").Single(button => button.TextContent.Trim() == "Cancel").ClickAsync();
        Assert.True(cancelled);
        Assert.Null(saved);
        Assert.Single(dialog.FindAll("[aria-label='Remove tag cat']"));
        Assert.Single(dialog.FindAll("[aria-label='Remove tag dog']"));
        Assert.Empty(dialog.FindAll("[aria-label='Remove tag bird']"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GallerySizeKeys_ChangeTheActiveViewWithoutACard(bool infiniteScroll)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Settings.SavePreferencesAsync(new()
        {
            ExperimentalFeatures = new UiPreferences().ExperimentalFeatures.SetItem(ExperimentalFeatures.InfiniteScroll.Id, infiniteScroll)
        });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, _) = await RenderHomeAsync(ui);
        var shortcuts = root.FindComponent<GalleryGridShortcuts>().Instance;
        Task Key(string key) => root.InvokeAsync(() => shortcuts.HandleGridKey(key, "", false));

        await Key("-");
        var smaller = await vault.Scope.Settings.LoadPreferencesAsync();
        Assert.Equal(infiniteScroll ? 95 : 100, smaller.ThumbnailScale);
        Assert.Equal(infiniteScroll ? "detail" : "compact", smaller.GridDensity);

        await Key("+");
        var restored = await vault.Scope.Settings.LoadPreferencesAsync();
        Assert.Equal(100, restored.ThumbnailScale);
        Assert.Equal("detail", restored.GridDensity);
    }

    [Fact]
    public async Task GalleryExport_DownloadsOnlySelectedMediaAsOneFileOrAZip()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var first = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var second = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4, 4)), "second.png", "folder");
        var other = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(5, 5)), "other.png", "folder");
        var js = new DownloadRuntime();
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        ui.Services.AddSingleton<IJSRuntime>(js);
        var (root, _) = await RenderHomeAsync(ui);
        var shortcuts = root.FindComponent<GalleryGridShortcuts>().Instance;
        Task Key(string key, string id) => root.InvokeAsync(() => shortcuts.HandleGridKey(key, id, false));

        await Key("e", other.Id);
        Assert.Null(js.FileName);
        await Key("x", first.Id);
        await Key("e", other.Id);
        Assert.Equal("first.png", js.FileName);
        Assert.Equal("image/png", js.ContentType);
        Assert.StartsWith("89504E470D0A1A0A", Convert.ToHexString(js.Content));

        await Key("x", second.Id);
        await Key("e", other.Id);
        Assert.EndsWith(".zip", js.FileName);
        Assert.Equal("application/zip", js.ContentType);
        using var archive = new ZipArchive(new MemoryStream(js.Content));
        Assert.Equal(["first.png", "second.png"], archive.Entries.Select(entry => entry.FullName).Order());
    }

    [Fact]
    public async Task Organize_ChangingSelectionDiscardsDraftEvenWhenTheNewItemHasTheSameTags()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var first = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var second = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4, 4)), "second.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, _) = await RenderHomeAsync(ui);
        await root.Find("button[aria-label=Organize]").ClickAsync();
        await root.Find($"[data-image-id='{first.Id}'] button[aria-label^='Select ']").ClickAsync();
        var editor = root.FindComponent<Tagging>();
        await editor.Find(".advanced-select-value").ClickAsync();
        await editor.Find("input[role=combobox]").InputAsync("draft");
        await editor.Find(".advanced-select-create-button").ClickAsync();
        Assert.Single(root.FindAll("[aria-label='Remove tag draft']"));
        await root.Find($"[data-image-id='{second.Id}'] button[aria-label^='Select ']").ClickAsync();
        Assert.Empty(root.FindAll("[aria-label='Remove tag draft']"));
        Assert.All(await vault.Scope.Catalog.ListAsync(), image => Assert.Empty(image.Tags));
    }

    [Fact]
    public async Task BulkTags_SaveAppliesOnlyChangedAssignments()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var first = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var second = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4, 4)), "second.png", "folder");
        first = await vault.Scope.Records.UpdateAsync(first.Id, image => image with { Tags = "cat, shared" });
        second = await vault.Scope.Records.UpdateAsync(second.Id, image => image with { Tags = "dog, shared" });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var toasts = ui.Render<Sonner>();
        var root = ui.Render<CollectionsWorkspace>(p => p.Add(c => c.Images, [first, second])
            .Add(c => c.Reload, async () => (await vault.Scope.Collections.LoadCollectionCatalogAsync(),
                await vault.Scope.Catalog.ListAsync()))
            .Add(c => c.Location, new CollectionLocation(Unorganized: true)));
        await Button(root, "Select all").ClickAsync();
        await Button(root, "Edit tags").ClickAsync();
        var editor = root.FindComponent<Tagging>();
        Assert.Contains("1 of 2 selected", editor.Markup);
        Assert.Contains("2 of 2 selected", editor.Markup);
        await editor.Find("[aria-label='Remove tag cat']").ClickAsync();
        await editor.Find(".advanced-select-value").ClickAsync();
        await editor.Find("input[role=combobox]").InputAsync("bird");
        await editor.Find(".advanced-select-create-button").ClickAsync();
        await editor.Find("form").SubmitAsync();
        var saved = await vault.Scope.Catalog.ListAsync();
        Assert.Equal("shared, bird", saved.Single(image => image.Id == first.Id).Tags);
        Assert.Equal("dog, shared, bird", saved.Single(image => image.Id == second.Id).Tags);
        Assert.Contains("Tags saved for 2 media item(s).", toasts.Markup);
    }

    [Theory]
    [InlineData("unorganized")]
    [InlineData("set")]
    [InlineData("all")]
    public async Task Collections_HideTrashByDefaultAndResetIncludeTrashWithOtherFilters(string scope)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var collection = await vault.Scope.Collections.CreateCollectionAsync("Series");
        var set = await vault.Scope.Collections.CreateSetAsync(collection.Id, "Set");
        var location = scope == "unorganized" ? new CollectionLocation(Unorganized: true)
            : scope == "set" ? new CollectionLocation(collection.Id, set.Id)
            : new CollectionLocation(collection.Id, AllMedia: true);
        var active = new ImageRecord { Id = "active", Name = "Active", SetId = scope == "unorganized" ? null : set.Id };
        var trashed = active with { Id = "trashed", Name = "Trashed", IsMarkedForDeletion = true };
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var catalog = await vault.Scope.Collections.LoadCollectionCatalogAsync();
        var root = ui.Render<CollectionsWorkspace>(p => p.Add(c => c.Catalog, catalog)
            .Add(c => c.Images, [active, trashed]).Add(c => c.Location, location));
        Assert.Empty(root.FindAll("[data-image-id=trashed]"));
        await root.FindAll(".collection-favorite-filter input").Last().ChangeAsync(true);
        Assert.Single(root.FindAll("[data-image-id=trashed]"));
        await Button(root, "Select all").ClickAsync();
        Assert.Equal(2, root.FindAll(".image-card.selected").Count);
        await root.Find("select[aria-label='Minimum rating']").ChangeAsync("5");
        await Button(root, "Clear filters").ClickAsync();
        Assert.Empty(root.FindAll(".image-card.selected"));
        Assert.Empty(root.FindAll("[data-image-id=trashed]"));
        Assert.Single(root.FindAll("[data-image-id=active]"));
    }

    [Theory]
    [InlineData("gallery", false)]
    [InlineData("collections", false)]
    [InlineData("fullscreen", false)]
    [InlineData("gallery", true)]
    [InlineData("collections", true)]
    public async Task OrganizationUndoSurvivesChangingScreens(string origin, bool undoInViewer)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, origin == "collections" ? "unorganized" : null);
        await root.InvokeAsync(session.Catalog.ReloadAsync);
        if (origin == "fullscreen")
        {
            var viewer = RenderViewer(ui, [image], false, _ => { });
            await viewer.InvokeAsync(() => viewer.Instance.HandleKey("c"));
            var dialog = viewer.FindComponent<CollectionDestinationDialog>();
            await CreateDestinationAsync(dialog);
            await dialog.Find("form").SubmitAsync();
            await viewer.InvokeAsync(() => viewer.Instance.HandleKey("escape"));
        }
        else
        {
            if (origin == "gallery") await root.Find("button[aria-label=Organize]").ClickAsync();
            await root.Find("button[aria-label='Select sample']").ClickAsync();
            await Button(root, "Move to set").ClickAsync();
            var dialog = root.FindComponent<CollectionDestinationDialog>();
            await CreateDestinationAsync(dialog);
            await dialog.Find("form").SubmitAsync();
        }
        await vault.Scope.Records.UpdateAsync(image.Id, edit => edit with { Tags = "preserved", Rating = 4 });
        await root.Find("button[aria-label=Settings]").ClickAsync();
        Assert.Equal("settings", session.Navigation.Section);
        Assert.Contains("Undo organization change", root.Markup);
        if (undoInViewer)
        {
            var viewer = RenderViewer(ui, (await vault.Scope.Catalog.ListAsync()).ToArray(), false, _ => { });
            await Button(viewer, "Undo organization change").ClickAsync();
        }
        else await Button(root, "Undo organization change").ClickAsync();
        var restored = Assert.Single(await vault.Scope.Catalog.ListAsync());
        Assert.Null(restored.SetId);
        Assert.Equal("preserved", restored.Tags);
        Assert.Equal(4, restored.Rating);
        Assert.Empty((await vault.Scope.Collections.LoadCollectionCatalogAsync()).Collections);
        Assert.DoesNotContain("Undo organization change", root.Markup);
    }

    [Fact]
    public async Task Collections_BlockViewAndSelectionChangesDuringRefreshAndReleaseAfterFailure()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var toasts = ui.Render<Sonner>();
        var images = Enumerable.Range(0, 13).Select(i => new ImageRecord { Id = $"image-{i}", Name = $"Image {i}" }).ToArray();
        var busyStates = new List<bool>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var root = ui.Render<CollectionsWorkspace>(p => p.Add(c => c.Images, images)
            .Add(c => c.Location, new CollectionLocation(Unorganized: true))
            .Add(c => c.BusyChanged, busyStates.Add)
            .Add(c => c.Reload, async () => { await release.Task; throw new IOException("Save failed"); }));
        await root.Find(".image-card button[aria-label^='Select ']").ClickAsync();
        var refresh = Button(root, "Refresh").ClickAsync();
        try
        {
            await root.WaitForElementAsync("[aria-busy=true]");
            var controls = root.FindAll("input,select,button");
            Assert.NotEmpty(controls);
            Assert.All(controls, control => Assert.True(control.HasAttribute("disabled")));
            await Button(root, "Clear selection").ClickAsync();
            await root.Find("select[aria-label=Sort]").ChangeAsync("name");
            await root.FindAll(".collection-favorite-filter input").Last().ChangeAsync(true);
            await Button(root, "Next").ClickAsync();
            Assert.Single(root.FindAll(".image-card.selected"));
            Assert.Equal("newest", root.Find("select[aria-label=Sort]").GetAttribute("value"));
            Assert.False(root.FindAll(".collection-favorite-filter input").Last().HasAttribute("checked"));
            Assert.Contains("Page 1 of 2", root.Markup);
        }
        finally { release.TrySetResult(); await refresh; }
        Assert.Equal(new[] { true, false }, busyStates);
        Assert.Single(root.FindAll("[aria-busy=false]"));
        Assert.Contains("Save failed", toasts.Markup);
        await root.Find("select[aria-label=Sort]").ChangeAsync("name");
        Assert.Equal("name", root.Find("select[aria-label=Sort]").GetAttribute("value"));
        Assert.Empty(root.FindAll(".image-card.selected"));
    }

    [Fact]
    public async Task WorkspaceNavigationWaitsForCollectionSaveAndLockClearsSharedUndo()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui);
        var moved = await vault.Scope.Collections.MoveMediaToDestinationAsync([image.Id], "Collection", "Set");
        await root.InvokeAsync(() => ui.Services.GetRequiredService<OrganizationHistory>().Record(moved.UndoState));
        Assert.True(session.CanUndo);
        await root.InvokeAsync(() => session.Navigation.SwitchWorkflowAsync("unorganized"));
        session.Collections.IsBusy = true;
        await root.InvokeAsync(() => session.Navigation.SwitchWorkflowAsync("settings"));
        await root.InvokeAsync(() => session.Navigation.NavigateCollectionsAsync(new(moved.UpdatedCatalog.Collections[0].Id)));
        root.Render();
        Assert.Equal("unorganized", session.Navigation.Section);
        Assert.True(session.Collections.Location.Unorganized);
        Assert.True(root.Find("button[aria-label=Settings]").HasAttribute("disabled"));
        await root.Instance.TriggerAutoLock();
        await UnlockAsync(root);
        Assert.DoesNotContain("Undo organization change", root.Markup);
        await vault.Scope.DriveOperations.WaitForDriveOperationsAsync();
    }

    [Fact]
    public async Task UndoFromNewDestinationReturnsToExistingCollectionNavigation()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui);
        var moved = await vault.Scope.Collections.MoveMediaToDestinationAsync([image.Id], "New collection", "New set");
        await root.InvokeAsync(() => ui.Services.GetRequiredService<OrganizationHistory>().Record(moved.UndoState));
        await root.InvokeAsync(() => session.Navigation.NavigateCollectionsAsync(
            new(moved.UpdatedCatalog.Collections[0].Id, moved.UpdatedCatalog.Sets[0].Id)));
        await root.InvokeAsync(session.UndoOrganizationAsync);
        Assert.Equal(new CollectionLocation(), session.Collections.Location);
        Assert.Null(Assert.Single(await vault.Scope.Catalog.ListAsync()).SetId);
    }

    [Fact]
    public async Task Viewer_RepeatedStarClickClearsButRepeatedShortcutSetsAndZeroClears()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        image = await vault.Scope.Records.UpdateAsync(image.Id, record => vault.Scope.Records.SetCuration(record, 3, null));
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var viewer = RenderViewer(ui, [image], false, _ => { });
        Task Key(string key) => viewer.InvokeAsync(() => viewer.Instance.HandleKey(key));
        await Key("3");
        Assert.Equal(3, Assert.Single(await vault.Scope.Catalog.ListAsync()).Rating);
        await viewer.Find("[aria-label='Clear rating']").ClickAsync();
        Assert.Equal(0, Assert.Single(await vault.Scope.Catalog.ListAsync()).Rating);
        await Key("5");
        await Key("0");
        var saved = Assert.Single(await vault.Scope.Catalog.ListAsync());
        Assert.Equal(0, saved.Rating);
        Assert.True(saved.IsReviewed);
    }

    [Fact]
    public async Task DestinationCreation_IsStagedAndDiscardedWhenMoveIsCancelled()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var cancelled = false;
        var dialog = ui.Render<CollectionDestinationDialog>(p => p.Add(c => c.Cancel, () => cancelled = true));
        await CreateDestinationAsync(dialog);
        Assert.Contains("Destination: New collection / New set", dialog.Markup);
        Assert.Contains("Cancel discards this destination", dialog.Markup);
        await Button(dialog, "Cancel").ClickAsync();
        Assert.True(cancelled);
        var catalog = await vault.Scope.Collections.LoadCollectionCatalogAsync();
        Assert.Empty(catalog.Collections);
        Assert.Empty(catalog.Sets);
    }

    [Fact]
    public async Task DestinationCountsIncludeTrashAndAreScopedToTheSelectedCollection()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var scope = vault.Scope;
        var active = await scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "active.png", "folder");
        var trash = await scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(17, 19)), "trash.png", "folder");
        var other = await scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(21, 23)), "other.png", "folder");
        var first = await scope.Collections.CreateCollectionAsync("First");
        var second = await scope.Collections.CreateCollectionAsync("Second");
        var firstSet = await scope.Collections.CreateSetAsync(first.Id, "Shared name");
        var secondSet = await scope.Collections.CreateSetAsync(second.Id, "Shared name");
        await scope.Collections.CreateSetAsync(first.Id, "Empty");
        await scope.Collections.MoveMediaToSetAsync([active.Id, trash.Id], firstSet.Id);
        await scope.Collections.MoveMediaToSetAsync([other.Id], secondSet.Id);
        await scope.Records.UpdateAsync(trash.Id, edit => edit with { IsMarkedForDeletion = true });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var dialog = ui.Render<CollectionDestinationDialog>(p => p.Add(c => c.InitialCollectionId, first.Id));
        await dialog.WaitForElementAsync("#destination-collection:not([disabled])");
        var picks = dialog.FindComponents<AdvancedSelect>();
        var counts = picks[0].Instance.Counts!;
        var setSelect = picks[1].Instance;
        Assert.Equal(2, counts["First"]);
        Assert.Equal(1, counts["Second"]);
        Assert.Equal(2, setSelect.Counts!["Shared name"]);
        Assert.Equal(0, setSelect.Counts["Empty"]);
        await dialog.InvokeAsync(() => picks[0].Instance.ValueChanged.InvokeAsync("Second"));
        Assert.Equal(1, Assert.Single(setSelect.Counts!).Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Modal_EscapeClosesOnlyWhenIdle(bool busy)
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        var closed = false;
        var root = ui.Render<ModalDialog>(p => p.Add(c => c.LabelledBy, "dialog-title")
            .Add(c => c.Busy, busy).Add(c => c.Close, () => closed = true));
        await root.Find("dialog[aria-labelledby=dialog-title]").TriggerEventAsync("oncancel", EventArgs.Empty);
        Assert.Equal(!busy, closed);
    }

    [Fact]
    public async Task ViewingManagedTagFromTrash_OpensFilterDrawerAndResetsTheBrowser()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var matching = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "matching.png", "folder");
        var marked = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(5, 5)), "marked.png", "folder");
        await vault.Scope.Records.UpdateAsync(matching.Id, image => image with { Tags = "cat" });
        await vault.Scope.Records.UpdateAsync(marked.Id, image => image with { Tags = "cat", IsMarkedForDeletion = true });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var records = (await vault.Scope.Catalog.ListAsync()).ToList();
        records.AddRange(Enumerable.Range(0, 50).Select(i =>
            new ImageRecord { Id = $"trash-{i}", Name = $"Trash {i}", IsMarkedForDeletion = true }));
        ui.Services.AddSingleton<IGalleryCatalog>(new BrowsingWorkspaceFixture.BrowsingCatalogSource(vault.Scope.Catalog, records));
        var (root, session) = await RenderHomeAsync(ui);
        var browser = session.Browser;
        browser.SelectCard(matching.Id, range: false);
        await root.InvokeAsync(() => browser.ApplyFilterAsync(new GalleryFilter { Search = "no match", Sort = "name" }));
        await root.InvokeAsync(() => session.Navigation.SetActiveToolAsync("trash"));
        await root.InvokeAsync(() => browser.GoToPageAsync(1));
        Assert.Equal(1, browser.Page);
        browser.SelectCard(marked.Id, range: false);
        Assert.Contains(marked.Id, browser.RemovalSelection);
        await root.InvokeAsync(() => session.Navigation.SwitchWorkflowAsync("tags"));
        root.Render();
        var revision = browser.FilterInputRevision;
        var view = await root.WaitForElementAsync("[aria-label='View media tagged cat']");
        await view.ClickAsync();

        Assert.Equal("gallery", session.Navigation.Section);
        Assert.Equal(new GalleryFilter { CommaSeparatedTagNames = "cat" }, browser.Filter);
        Assert.Null(browser.BrowsingFilter);
        Assert.Equal("filters", browser.ActiveTool);
        Assert.Single(root.FindAll("[aria-label='Close filters']"));
        Assert.Equal(0, browser.Page);
        Assert.True(browser.FilterInputRevision > revision);
        Assert.Empty(browser.LibrarySelection);
        Assert.Empty(browser.RemovalSelection);
        Assert.Null(browser.SelectionAnchor);
        Assert.Equal(matching.Id, Assert.Single(browser.Filtered).Id);
    }

    [Theory]
    [InlineData("", "cat", 1)]
    [InlineData("trash", "Unused tag", 0)]
    public async Task ViewingManagedTag_ShowsItsMatches(string initialTool, string tag, int matches)
    {
        using var vault = new TestVault();
        using var home = await BrowsingWorkspaceFixture.OpenSessionAsync(vault, [new ImageRecord { Id = "cat-photo", Tags = "cat" }]);
        await home.Browser.SetActiveToolAsync(initialTool);
        await home.Navigation.SwitchWorkflowAsync("tags");

        await home.Navigation.ViewTagAsync(tag);

        Assert.Equal("gallery", home.Navigation.Section);
        Assert.Equal(tag, home.Browser.Filter.CommaSeparatedTagNames);
        Assert.Equal(matches, home.Browser.Filtered.Count);
    }

    [Fact]
    public void RangeSelection_IncludesBothEndpointsAndTheIdsBetweenThem()
    {
        var selection = new HashSet<string> { "first" };
        MediaRangeSelection.Select(selection, ["first", "middle", "last", "outside"], "first", "last", range: true);

        Assert.True(selection.SetEquals(["first", "middle", "last"]));
    }

    [Fact]
    public void RangeSelection_ClickingASelectedIdRemovesOnlyThatId()
    {
        var selection = new HashSet<string> { "first", "middle", "last" };
        MediaRangeSelection.Select(selection, ["first", "middle", "last"], "last", "middle", range: false);

        Assert.True(selection.SetEquals(["first", "last"]));
    }

    [Fact]
    public void RangeSelection_WhenTargetHasLeftTheResults_KeepsSelectionAndAnchor()
    {
        var selection = new HashSet<string> { "last" };

        var anchor = MediaRangeSelection.Select(selection, ["first", "middle", "last"], "last", "stale", range: true);

        Assert.Equal("last", anchor);
        Assert.Equal("last", Assert.Single(selection));
    }

    [Fact]
    public async Task Collections_SortingClearsSelectionAndRangeAnchor()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var images = BrowsingWorkspaceFixture.CreateImages(3);
        var root = ui.Render<CollectionsWorkspace>(p => p.Add(c => c.Images, images)
            .Add(c => c.Location, new CollectionLocation(Unorganized: true)));
        await root.Find("[aria-label='Select 00']").ClickAsync();
        Assert.Single(root.FindAll(".image-card.selected"));
        await root.Find("select[aria-label=Sort]").ChangeAsync("name");
        Assert.Empty(root.FindAll(".image-card.selected"));
        await root.Find("[aria-label='Select 02']").ClickAsync(new() { ShiftKey = true });
        Assert.Single(root.FindAll(".image-card.selected"));
    }

    [Fact]
    public async Task CollectionThumbnailOpensDetailsAndFullscreenKeepsItsOriginatingPage()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var first = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var second = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4, 4)), "second.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        ui.JSInterop.Setup<string>("galleryViewer.createImageUrl", _ => true).SetResult("blob:viewer");
        var (root, session) = await RenderHomeAsync(ui, "unorganized");
        await root.InvokeAsync(() => root.Find($"[data-image-id='{first.Id}'] .image-open").ClickAsync());
        var presentation = session.Presentation;
        Assert.Equal(first.Id, presentation.Selected?.Id);
        Assert.Empty(presentation.ViewerImages);
        var detail = root.FindComponent<MediaDetailDialog>();
        await detail.InvokeAsync(() => detail.Instance.Favorite.InvokeAsync());
        await detail.Find("[aria-label='Full screen view']").ClickAsync();
        Assert.True(presentation.ViewerImages.Single(image => image.Id == first.Id).IsFavorite);
        Assert.Null(presentation.Selected);
        Assert.Equal(new[] { second.Id, first.Id }, presentation.ViewerImages.Select(image => image.Id));
        Assert.Equal(first.Id, presentation.ViewerInitialId);
    }

    [Fact]
    public async Task CollectionShortcutsCurateSelectRangesAndClearSelectionThroughHome()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var first = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "first.png", "folder");
        var second = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(4, 4)), "second.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, "unorganized");
        await root.InvokeAsync(session.Catalog.ReloadAsync);
        Task Key(string key, string id, bool shift = false) =>
            root.InvokeAsync(() => root.FindComponent<GalleryGridShortcuts>().Instance.HandleGridKey(key, id, shift));
        foreach (var key in new[] { "3", "3", "0", "f", "d" }) await Key(key, first.Id);
        var saved = (await vault.Scope.Catalog.ListAsync()).Single(image => image.Id == first.Id);
        Assert.Equal(0, saved.Rating);
        Assert.True(saved.IsFavorite);
        Assert.True(saved.IsMarkedForDeletion);
        Assert.True(saved.IsReviewed);
        await root.FindAll(".collection-favorite-filter input").Last().ChangeAsync(true);
        await Key("d", first.Id);
        await Key("x", first.Id);
        await Key("x", second.Id, true);
        Assert.Equal(2, root.FindAll(".image-card.selected").Count);
        await Key("escape", "");
        Assert.Empty(root.FindAll(".image-card.selected"));
        await Key("x", first.Id, true);
        Assert.Single(root.FindAll(".image-card.selected"));
    }

    [Theory]
    [InlineData("original-name")]
    [InlineData("metadata-value")]
    [InlineData("vision-notes")]
    [InlineData("user-notes")]
    [InlineData("shared-tag")]
    public async Task CollectionSearchUsesGalleryMatchingWithinItsScope(string query)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var collection = await vault.Scope.Collections.CreateCollectionAsync("Series");
        var set = await vault.Scope.Collections.CreateSetAsync(collection.Id, "Set");
        var image = new ImageRecord { Id = "in-scope", OriginalName = "original-name.png", Metadata = "metadata-value",
            Description = "vision-notes", UserDescription = "user-notes", Tags = "shared-tag", SetId = set.Id };
        var outside = image with { Id = "out-of-scope", SetId = null };
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var catalog = await vault.Scope.Collections.LoadCollectionCatalogAsync();
        var root = ui.Render<CollectionsWorkspace>(p => p.Add(c => c.Catalog, catalog)
            .Add(c => c.Images, [image, outside]).Add(c => c.Location, new CollectionLocation(collection.Id, set.Id)));
        var search = root.FindComponent<DebouncedFilterInput>().Instance;
        Assert.Equal("collection-search", search.Id);
        await root.InvokeAsync(() => search.ValueChanged.InvokeAsync(query.ToUpperInvariant()));
        Assert.Equal("in-scope", Assert.Single(root.FindAll("[data-image-id]")).GetAttribute("data-image-id"));
        var previousRevision = search.ResetVersion;
        await root.InvokeAsync(() => search.ValueChanged.InvokeAsync("not a match"));
        await Button(root, "Clear filters").ClickAsync();
        Assert.True(search.ResetVersion > previousRevision);
    }

    [Fact]
    public async Task DragAndButtonReorderingBothOfferUndoAndToastFeedback()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var collection = await vault.Scope.Collections.CreateCollectionAsync("Series");
        var first = await vault.Scope.Collections.CreateSetAsync(collection.Id, "First");
        var second = await vault.Scope.Collections.CreateSetAsync(collection.Id, "Second");
        var third = await vault.Scope.Collections.CreateSetAsync(collection.Id, "Third");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui);
        await root.InvokeAsync(session.Catalog.ReloadAsync);
        await root.InvokeAsync(() => session.Navigation.NavigateCollectionsAsync(new(collection.Id)));
        root.Render();
        await root.FindAll(".collection-container-card")[0].DragStartAsync();
        await root.FindAll(".collection-container-card")[2].DropAsync();
        Assert.Equal(new[] { second.Id, third.Id, first.Id }, (await vault.Scope.Collections.LoadCollectionCatalogAsync()).Sets.OrderBy(item => item.Order).Select(item => item.Id));
        Assert.Contains("Undo organization change", root.Markup);
        Assert.DoesNotContain("collection-notice", root.Markup);
        await Button(root, "Undo organization change").ClickAsync();
        Assert.Equal(new[] { first.Id, second.Id, third.Id }, (await vault.Scope.Collections.LoadCollectionCatalogAsync()).Sets.OrderBy(item => item.Order).Select(item => item.Id));
        await root.FindAll(".collection-container-card button").First(b => b.TextContent.Trim() == "Move down").ClickAsync();
        await Button(root, "Undo organization change").ClickAsync();
        Assert.Equal(new[] { first.Id, second.Id, third.Id }, (await vault.Scope.Collections.LoadCollectionCatalogAsync()).Sets.OrderBy(item => item.Order).Select(item => item.Id));
    }

    [Fact]
    public async Task TagCsvSettings_ImportRefreshesCatalogAndExportsAllDefinitions()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Tags.AddTagAsync("Unused");
        var js = new DownloadRuntime();
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        ui.Services.AddSingleton<IJSRuntime>(js);
        var toasts = ui.Render<Sonner>();
        var changes = 0;
        var root = ui.Render<TagCsvSettings>(p => p.Add(c => c.Changed, () => changes++));
        Task SelectFile(string content) => root.InvokeAsync(() => root.FindComponent<InputFile>().Instance.OnChange
            .InvokeAsync(new InputFileChangeEventArgs([new CsvBrowserFile(content)])));
        await SelectFile("tag\nAdded\nADDED\n");
        Assert.Equal(new[] { "Unused" }, await vault.Scope.Tags.LoadTagNamesAsync());
        await Button(root, "Import CSV").ClickAsync();
        Assert.Equal(1, changes);
        Assert.Equal(new[] { "Added", "Unused" }, await vault.Scope.Tags.LoadTagNamesAsync());
        Assert.True(Button(root, "Import CSV").HasAttribute("disabled"));
        Assert.Contains("Imported 1 tag(s); skipped 1 duplicate(s).", toasts.Markup);
        await Button(root, "Export CSV").ClickAsync();
        Assert.Equal("tags.csv", js.FileName);
        Assert.Equal("\uFEFFtag\r\n\"Added\"\r\n\"Unused\"\r\n", Encoding.UTF8.GetString(js.Content));

        await SelectFile("tag\nGood\nbad,columns\n");
        await Button(root, "Import CSV").ClickAsync();
        Assert.Equal(1, changes);
        Assert.Equal(new[] { "Added", "Unused" }, await vault.Scope.Tags.LoadTagNamesAsync());
        Assert.Contains("exactly one", toasts.Markup);
    }

    [Fact]
    public async Task TagManagementAndCsvSettings_AreSeparateDestinations()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Tags.AddTagAsync("Unused");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, "tags");
        await root.WaitForElementAsync("[aria-label='View media tagged Unused']");
        Assert.Equal("tags", session.Navigation.Section);
        Assert.Contains("Manage tags", root.Markup);
        Assert.DoesNotContain("Import CSV", root.Markup);
        Assert.DoesNotContain("Export CSV", root.Markup);

        await root.InvokeAsync(() => session.Navigation.SwitchWorkflowAsync("settings"));
        await root.InvokeAsync(() => session.Navigation.SwitchSettingsTabAsync("tags"));
        root.Render();
        await root.WaitForElementAsync("#tag-csv-file");
        Assert.Contains("Import CSV", root.Markup);
        Assert.Contains("Export CSV", root.Markup);
        Assert.DoesNotContain("Manage tags", root.Markup);
        Assert.Empty(root.FindAll("[aria-label='Tag catalog']"));
    }

    private sealed class CsvBrowserFile(string content) : IBrowserFile
    {
        public string Name => "tags.csv";
        public DateTimeOffset LastModified => DateTimeOffset.UtcNow;
        public long Size => Encoding.UTF8.GetByteCount(content);
        public string ContentType => "text/csv";
        public Stream OpenReadStream(long maxAllowedSize = 512000, CancellationToken cancellationToken = default)
        {
            if (Size > maxAllowedSize) throw new IOException("File exceeds the upload limit.");
            return new MemoryStream(Encoding.UTF8.GetBytes(content));
        }
    }

    private sealed class DownloadRuntime : IJSRuntime
    {
        public string? FileName { get; private set; }
        public string? ContentType { get; private set; }
        public byte[] Content { get; private set; } = [];
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) => InvokeAsync<TValue>(identifier, default, args);
        public async ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
        {
            if (identifier == "galleryMedia.download")
            {
                FileName = (string)args![1]!;
                ContentType = (string)args[2]!;
                var reference = (DotNetStreamReference)args[0]!;
                using var bytes = new MemoryStream();
                await reference.Stream.CopyToAsync(bytes, cancellationToken);
                Content = bytes.ToArray();
            }
            return default!;
        }
    }
}
