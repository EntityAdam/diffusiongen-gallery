using System.Net;
using System.Reflection;
using Gallery.Core.Features.Vision.Endpoints;
using Gallery.Core.Models;
using Gallery.Web.Components.Features.Backups;
using Gallery.Web.Components.Features.Collections;
using Gallery.Web.Components.Features.Curation;
using Gallery.Web.Components.Features.Media;
using Gallery.Web.Components.Features.Settings;
using Gallery.Web.Components.Features.Vision;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class UiSaveBehaviorTests
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private static void Set(object target, string field, object value) => ComponentTestAccess.Set(target, field, value);
    private static T Get<T>(object target, string field) => ComponentTestAccess.Get<T>(target, field);
    private static object? Call(object target, string method, params object[] args) => ComponentTestAccess.Call(target, method, args);
    private static Task Invoke(object target, string method, params object[] args) => (Task)Call(target, method, args)!;

    [Fact]
    public async Task DestinationCancelDiscardsNewCollectionAndSet_AndMoveCommitsBoth()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        CollectionDestinationDialog dialog = null!;
        var canceled = false;
        CollectionMutation? saved = null;
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(() => fixture.HtmlRenderer.RenderComponentAsync<CaptureHost<CollectionDestinationDialog>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Capture"] = (Action<CollectionDestinationDialog>)(value => dialog = value),
                ["Parameters"] = new Dictionary<string, object?>
                {
                    ["Images"] = new[] { image },
                    ["Cancel"] = EventCallback.Factory.Create(this, () => canceled = true),
                    ["Saved"] = EventCallback.Factory.Create<CollectionMutation>(this, value => saved = value)
                }
            })));
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(dialog, "SelectCollectionAsync", "New collection");
            await Invoke(dialog, "SelectSetAsync", "New set");
            await Invoke(dialog, "CancelAsync");
        });
        Assert.True(canceled);
        var catalog = await vault.Scope.Collections.LoadCollectionCatalogAsync();
        Assert.Empty(catalog.Collections);
        Assert.Empty(catalog.Sets);
        Assert.Null(Assert.Single(await vault.Scope.Catalog.ListAsync()).SetId);

        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(() => Invoke(dialog, "MoveAsync"));
        Assert.NotNull(saved);
        Assert.Equal("New collection", Assert.Single(saved.UpdatedCatalog.Collections).Name);
        Assert.Equal("New set", Assert.Single(saved.UpdatedCatalog.Sets).Name);
        Assert.Equal(saved.UpdatedCatalog.Sets[0].Id, Assert.Single(await vault.Scope.Catalog.ListAsync()).SetId);
        await vault.Scope.Collections.UndoCollectionChangeAsync(saved.UndoState);
        Assert.Empty((await vault.Scope.Collections.LoadCollectionCatalogAsync()).Collections);
        Assert.Null(Assert.Single(await vault.Scope.Catalog.ListAsync()).SetId);
    }

    [Theory]
    [InlineData("Guard.KeepEditing", false, false)]
    [InlineData("Guard.DiscardAsync", true, false)]
    [InlineData("Guard.SaveAsync", true, true)]
    public async Task LeavingDetailsOffersKeepDiscardOrSave(string choice, bool closes, bool saves)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        image = await vault.Scope.Records.UpdateAsync(image.Id, edit => edit with { UserDescription = "original" });
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        var (home, _) = await fixture.RenderWorkspaceAsync();
        MediaDetailDialog detail = null!;
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(home, "Catalog.ReloadAsync");
            await Invoke(home, "Presentation.OpenAsync", image, null!);
            Call(home, "StateHasChanged");
            detail = fixture.LatestComponent<MediaDetailDialog>();
            Set(detail, "editUserDescription", "edited");
            await Invoke(detail, "RequestCloseDetailAsync");
            Assert.True(Get<bool>(detail, "Guard.IsPending"));
            Assert.NotNull(Get<ImageRecord?>(home, "Presentation.Selected"));
            if (Call(detail, choice) is Task task) await task;
        });
        Assert.Equal(closes, Get<ImageRecord?>(home, "Presentation.Selected") is null);
        Assert.Equal(saves ? "edited" : "original", Assert.Single(await vault.Scope.Catalog.ListAsync()).UserDescription);
        if (!closes) Assert.Equal("edited", Get<string>(detail, "editUserDescription"));
        Assert.False(Get<bool>(detail, "Guard.IsPending"));
    }

    [Fact]
    public async Task FailedNoteSaveKeepsDraftAndPendingNavigation()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        var (home, _) = await fixture.RenderWorkspaceAsync();
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            Set(home, "Presentation.Selected", new ImageRecord { Id = "missing" });
            Call(home, "StateHasChanged");
            var detail = fixture.LatestComponent<MediaDetailDialog>();
            Set(detail, "editUserDescription", "draft");
            var left = false;
            await detail.RequestDetailActionAsync(() => { left = true; return Task.CompletedTask; });
            await Invoke(detail, "Guard.SaveAsync");
            Assert.False(left);
            Assert.Equal("draft", Get<string>(detail, "editUserDescription"));
            Assert.True(Get<bool>(detail, "Guard.IsPending"));
            Assert.NotEmpty(home.Session.Activity.Error);
        });
    }

    [Fact]
    public async Task DetailAnalysisStagesUntilApproval_AndApprovalMergesTagsWithoutSavingDraftDescription()
    {
        using var client = new HttpClient(new AnalysisHandler());
        using var vault = new TestVault(vision: new VisionManager(client));
        await vault.InitializeAsync();
        await vault.Scope.Vision.SaveSettingsAsync(new VisionSettings { Model = "vision" });
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        image = await vault.Scope.Records.UpdateAsync(image.Id, edit => edit with
        { Description = "old analysis", UserDescription = "my notes", Tags = "existing" });
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        var (home, _) = await fixture.RenderWorkspaceAsync();
        MediaDetailDialog detail = null!;
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(home, "Catalog.ReloadAsync");
            await Invoke(home, "Presentation.OpenAsync", image, null!);
            Call(home, "StateHasChanged");
            detail = fixture.LatestComponent<MediaDetailDialog>();
            Set(detail, "editUserDescription", "unsaved draft");
            await detail.Analyze.InvokeAsync();
        });
        Assert.Empty(home.Session.Activity.Error);
        Assert.NotNull(fixture.LatestComponent<LibraryWorkbench>());
        var unchanged = Assert.Single(await vault.Scope.Catalog.ListAsync());
        Assert.Equal("old analysis", unchanged.Description);
        Assert.Equal("existing", unchanged.Tags);
        Assert.Equal("my notes", unchanged.UserDescription);
        Assert.Single(Get<IReadOnlyDictionary<string, OrganizationSuggestion>>(home, "Browser.Suggestions"));
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(() => Invoke(detail, "ApproveDetailSuggestionAsync"));
        Assert.Equal("old analysis", Assert.Single(await vault.Scope.Catalog.ListAsync()).Description);
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            Call(detail, "DiscardNotes");
            await Invoke(detail, "ApproveDetailSuggestionAsync");
        });
        var approved = Assert.Single(await vault.Scope.Catalog.ListAsync());
        Assert.Equal("new analysis", approved.Description);
        Assert.Equal("existing, suggested", approved.Tags);
        Assert.Equal("my notes", approved.UserDescription);
        Assert.Equal("vision", approved.AnalysisModel);
        Assert.Empty(Get<IReadOnlyDictionary<string, OrganizationSuggestion>>(home, "Browser.Suggestions"));
        Assert.Equal("new analysis", Get<string>(detail, "editDescription"));
    }

    [Fact]
    public async Task LlmSettingsRemainDraftUntilSaveAndReportTheirState()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var original = new VisionSettings { Model = "original" };
        await vault.Scope.Vision.SaveSettingsAsync(original);
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        LlmEndpointSettings component = null!;
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(() => fixture.HtmlRenderer.RenderComponentAsync<CaptureHost<LlmEndpointSettings>>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                ["Capture"] = (Action<LlmEndpointSettings>)(value => component = value),
                ["Parameters"] = new Dictionary<string, object?> { ["SavedSettings"] = original }
            })));
        var dirty = typeof(LlmEndpointSettings).GetProperty("HasUnsavedChanges", Flags)!;
        Assert.False((bool)dirty.GetValue(component)!);
        Call(component, "SetLaneModel", "changed");
        Assert.True((bool)dirty.GetValue(component)!);
        Assert.Equal("original", (await vault.Scope.Vision.LoadSettingsAsync()).Model);
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(() => Invoke(component, "SaveAsync"));
        Assert.Equal("changed", (await vault.Scope.Vision.LoadSettingsAsync()).Model);
        Assert.False((bool)dirty.GetValue(component)!);
    }

    [Fact]
    public async Task IngestionAndBackupChangesAreDraftsUntilSaved()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        var (home, _) = await fixture.RenderWorkspaceAsync();
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(home, "Catalog.ReloadAsync");
            home.Session.Activity.Ingestion.Workers = 2;
            Assert.True(home.Session.Activity.Ingestion.SettingsDirty);
            Assert.NotEqual(2, (await vault.Scope.Settings.LoadIngestionOptionsAsync()).Workers);
            await home.Session.Activity.Ingestion.SaveOptionsAsync(vault.Scope.Settings);
            Assert.Equal(2, (await vault.Scope.Settings.LoadIngestionOptionsAsync()).Workers);
            Assert.False(home.Session.Activity.Ingestion.SettingsDirty);
            await Invoke(home, "Navigation.SwitchWorkflowAsync", "settings");
            await Invoke(home, "Navigation.SwitchSettingsTabAsync", "backups");
            Call(home, "StateHasChanged");
            Get<BackupDraft>(fixture.LatestComponent<SettingsWorkspace>(), "backup").LocalDirectory = vault.Root + "-backups";
            Assert.True(Get<BackupDraft>(fixture.LatestComponent<SettingsWorkspace>(), "backup").HasChanges);
            Assert.False(Get<BackupDraft>(fixture.LatestComponent<SettingsWorkspace>(), "backup").Ready);
            await Get<BackupDraft>(fixture.LatestComponent<SettingsWorkspace>(), "backup").SaveAsync(vault.Scope.Backup);
            Assert.False(Get<BackupDraft>(fixture.LatestComponent<SettingsWorkspace>(), "backup").HasChanges);
            Assert.True(Get<BackupDraft>(fixture.LatestComponent<SettingsWorkspace>(), "backup").Ready);
        });
    }

    [Theory]
    [InlineData("Guard.KeepEditing", false, false)]
    [InlineData("Guard.DiscardAsync", true, false)]
    [InlineData("Guard.SaveAsync", true, true)]
    public async Task LeavingLlmSettingsOffersKeepDiscardOrSave(string choice, bool leaves, bool saves)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Vision.SaveSettingsAsync(new VisionSettings { Model = "original" });
        var checkpoint = await vault.Scope.Vision.OpenVisionCheckpointAsync();
        await checkpoint.UpdateAsync(state => state with { AutoAcceptVisionAnalysis = true });
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        var (home, _) = await fixture.RenderWorkspaceAsync();
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(home, "Navigation.SwitchWorkflowAsync", "settings");
            await Invoke(home, "Navigation.SwitchSettingsTabAsync", "endpoints");
            Call(home, "StateHasChanged");
        });
        var component = fixture.LatestComponent<LlmEndpointSettings>();
        Call(component, "SetLaneModel", "edited");
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(home, "Navigation.SwitchSettingsTabAsync", "overview");
            Assert.True(Get<bool>(home, "Session.Guard.IsPending"));
            Assert.Equal("endpoints", Get<string>(home, "Navigation.SettingsTab"));
            if (Call(home, "Session." + choice) is Task task) await task;
            Call(home, "StateHasChanged");
        });
        Assert.Equal(leaves ? "overview" : "endpoints", Get<string>(home, "Navigation.SettingsTab"));
        var settings = await vault.Scope.Vision.LoadSettingsAsync();
        Assert.Equal(saves ? "edited" : "original", settings.Model);
        if (saves) Assert.True(Assert.Single(settings.Lanes).AutoAccept);
        Assert.False(Get<bool>(home, "Session.Guard.IsPending"));
        Assert.Equal(!leaves, component.HasUnsavedChanges);
    }

    [Fact]
    public async Task InvalidLlmSaveKeepsDraftAndPendingNavigation()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Vision.SaveSettingsAsync(new VisionSettings { Model = "original" });
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        var (home, _) = await fixture.RenderWorkspaceAsync();
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(home, "Navigation.SwitchWorkflowAsync", "settings");
            await Invoke(home, "Navigation.SwitchSettingsTabAsync", "endpoints");
            Call(home, "StateHasChanged");
        });
        var component = fixture.LatestComponent<LlmEndpointSettings>();
        Call(component, "SetLaneEndpoint", "invalid-url");
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(home, "Navigation.SwitchWorkflowAsync", "gallery");
            await Invoke(home, "Session.Guard.SaveAsync");
        });
        Assert.Equal("settings", Get<string>(home, "Navigation.Section"));
        Assert.Equal("endpoints", Get<string>(home, "Navigation.SettingsTab"));
        Assert.True(Get<bool>(home, "Session.Guard.IsPending"));
        Assert.True(component.HasUnsavedChanges);
        Assert.Equal("invalid-url", Get<VisionEndpointLane>(component, "Lane").Endpoint);
        Assert.Equal("original", (await vault.Scope.Vision.LoadSettingsAsync()).Model);
    }

    [Theory]
    [InlineData("ingest", false)]
    [InlineData("ingest", true)]
    [InlineData("backups", false)]
    [InlineData("backups", true)]
    public async Task LeavingIngestionOrBackupsProtectsDrafts(string section, bool save)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await using var fixture = ComponentRenderFixture.Create(vault.Scope);
        var (home, _) = await fixture.RenderWorkspaceAsync();
        await fixture.HtmlRenderer.Dispatcher.InvokeAsync(async () =>
        {
            await Invoke(home, "Catalog.ReloadAsync");
            if (section == "ingest")
            {
                await Invoke(home, "Navigation.SwitchWorkflowAsync", "ingest");
                home.Session.Activity.Ingestion.Workers = 2;
            }
            else
            {
                await Invoke(home, "Navigation.SwitchWorkflowAsync", "settings");
                await Invoke(home, "Navigation.SwitchSettingsTabAsync", "backups");
                Call(home, "StateHasChanged");
                Get<BackupDraft>(fixture.LatestComponent<SettingsWorkspace>(), "backup").LocalDirectory = vault.Root + "-backups";
            }
            await Invoke(home, "Navigation.SwitchWorkflowAsync", "gallery");
            Assert.True(Get<bool>(home, "Session.Guard.IsPending"));
            Assert.NotEqual("gallery", Get<string>(home, "Navigation.Section"));
            await Invoke(home, save ? "Session.Guard.SaveAsync" : "Session.Guard.DiscardAsync");
        });
        Assert.Equal("gallery", Get<string>(home, "Navigation.Section"));
        Assert.False(Get<bool>(home, "Session.Guard.IsPending"));
        if (section == "ingest") Assert.Equal(save, (await vault.Scope.Settings.LoadIngestionOptionsAsync()).Workers == 2);
        else Assert.Equal(save ? vault.Root + "-backups" : "", (await vault.Scope.Backup.LoadBackupOptionsAsync()).LocalDirectory);
    }

    private sealed class AnalysisHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"{\"description\":\"new analysis\",\"tags\":[\"suggested\"]}"}}]}""")
            });
    }

    private sealed class CaptureHost<T> : ComponentBase where T : IComponent
    {
        [Parameter] public Action<T>? Capture { get; set; }
        [Parameter] public Dictionary<string, object?> Parameters { get; set; } = [];
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<T>(0);
            builder.AddMultipleAttributes(1, Parameters!);
            builder.AddComponentReferenceCapture(2, instance => Capture?.Invoke((T)instance));
            builder.CloseComponent();
        }
    }
}
