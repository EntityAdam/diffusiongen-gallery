using System.Net;
using Bunit;
using static Gallery.Tests.GalleryInteractions;
using Gallery.Core.Features.Vision.Endpoints;
using Gallery.Core.Models;
using Gallery.Web.Components.Features.Backups;
using Gallery.Web.Components.Features.Collections;
using Gallery.Web.Components.Features.Curation;
using Gallery.Web.Components.Features.Media;
using Gallery.Web.Components.Features.Settings;
using Gallery.Web.Components.Features.Vision;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class UiSaveBehaviorTests
{
    [Fact]
    public async Task DestinationCancelDiscardsNewCollectionAndSet_AndMoveCommitsBoth()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var canceled = false;
        CollectionMutation? saved = null;
        IRenderedComponent<CollectionDestinationDialog> OpenDialog() => ui.Render<CollectionDestinationDialog>(p => p.Add(c => c.Images, [image])
            .Add(c => c.Cancel, () => canceled = true)
            .Add(c => c.Saved, (CollectionMutation result) => saved = result));
        var dialog = OpenDialog();
        await CreateDestinationAsync(dialog);
        await dialog.FindAll("button").Single(button => button.TextContent.Trim() == "Cancel").ClickAsync();
        Assert.True(canceled);
        var catalog = await vault.Scope.Collections.LoadCollectionCatalogAsync();
        Assert.Empty(catalog.Collections);
        Assert.Empty(catalog.Sets);
        Assert.Null(Assert.Single(await vault.Scope.Catalog.ListAsync()).SetId);

        dialog = OpenDialog();
        await CreateDestinationAsync(dialog);
        await dialog.Find("form").SubmitAsync();
        Assert.NotNull(saved);
        Assert.Equal("New collection", Assert.Single(saved.UpdatedCatalog.Collections).Name);
        Assert.Equal("New set", Assert.Single(saved.UpdatedCatalog.Sets).Name);
        Assert.Equal(saved.UpdatedCatalog.Sets[0].Id, Assert.Single(await vault.Scope.Catalog.ListAsync()).SetId);
        await vault.Scope.Collections.UndoCollectionChangeAsync(saved.UndoState);
        Assert.Empty((await vault.Scope.Collections.LoadCollectionCatalogAsync()).Collections);
        Assert.Null(Assert.Single(await vault.Scope.Catalog.ListAsync()).SetId);
    }

    [Theory]
    [InlineData("Keep editing", false, false)]
    [InlineData("Discard changes", true, false)]
    [InlineData("Save changes", true, true)]
    public async Task LeavingDetailsOffersKeepDiscardOrSave(string choice, bool closes, bool saves)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        image = await vault.Scope.Records.UpdateAsync(image.Id, edit => edit with { UserDescription = "original" });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui);
        await OpenNotesAsync(root, session, image, "edited");
        await root.Find("[aria-label='Close media details']").ClickAsync();
        Assert.True(session.Guard.IsPending);
        Assert.NotNull(session.Presentation.Selected);
        await ChooseAsync(root, choice);
        Assert.Empty(session.Activity.Error);
        Assert.Equal(closes, session.Presentation.Selected is null);
        Assert.Equal(saves ? "edited" : "original", Assert.Single(await vault.Scope.Catalog.ListAsync()).UserDescription);
        if (!closes) Assert.Equal("edited", root.FindComponent<ImageDetailFields>().Instance.UserDescription);
        Assert.False(session.Guard.IsPending);
    }

    [Fact]
    public async Task FailedNoteSaveKeepsDraftAndPendingNavigation()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui);
        await OpenNotesAsync(root, session, image, "draft");
        await vault.Store.DeleteAsync(image.Id, vault.Session.Key);
        await root.Find("[aria-label='Close media details']").ClickAsync();
        await ChooseAsync(root, "Save changes");
        Assert.NotNull(session.Presentation.Selected);
        Assert.Equal("draft", root.FindComponent<ImageDetailFields>().Instance.UserDescription);
        Assert.True(session.Guard.IsPending);
        Assert.NotEmpty(session.Activity.Error);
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
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui);
        await OpenNotesAsync(root, session, image, "unsaved draft");
        var fields = root.FindComponent<ImageDetailFields>();
        await fields.FindAll("button").Single(b => b.TextContent.Trim() == "Analyze locally").ClickAsync();
        Assert.Empty(session.Activity.Error);
        Assert.True(root.HasComponent<LibraryWorkbench>());
        var unchanged = Assert.Single(await vault.Scope.Catalog.ListAsync());
        Assert.Equal("old analysis", unchanged.Description);
        Assert.Equal("existing", unchanged.Tags);
        Assert.Equal("my notes", unchanged.UserDescription);
        Assert.Single(session.Browser.Suggestions);
        Assert.True(fields.FindAll("button").Single(b => b.TextContent.Trim() == "Approve & save").HasAttribute("disabled"));
        await fields.InvokeAsync(() => fields.Instance.Approve.InvokeAsync());
        Assert.Equal("old analysis", Assert.Single(await vault.Scope.Catalog.ListAsync()).Description);
        await fields.FindAll("button").Single(b => b.TextContent.Trim() == "Discard changes").ClickAsync();
        await fields.FindAll("button").Single(b => b.TextContent.Trim() == "Approve & save").ClickAsync();
        var approved = Assert.Single(await vault.Scope.Catalog.ListAsync());
        Assert.Equal("new analysis", approved.Description);
        Assert.Equal("existing, suggested", approved.Tags);
        Assert.Equal("my notes", approved.UserDescription);
        Assert.Equal("vision", approved.AnalysisModel);
        Assert.Empty(session.Browser.Suggestions);
        Assert.Equal("new analysis", fields.Instance.Description);
    }

    [Fact]
    public async Task LlmSettingsRemainDraftUntilSaveAndReportTheirState()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var original = new VisionSettings { Model = "original" };
        await vault.Scope.Vision.SaveSettingsAsync(original);
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var component = ui.Render<LlmEndpointSettings>(p => p.Add(c => c.SavedSettings, original));
        Assert.False(component.Instance.HasUnsavedChanges);
        await component.Find("#model-select").InputAsync("changed");
        Assert.True(component.Instance.HasUnsavedChanges);
        Assert.Equal("original", (await vault.Scope.Vision.LoadSettingsAsync()).Model);
        await component.Find("form").SubmitAsync();
        Assert.Equal("changed", (await vault.Scope.Vision.LoadSettingsAsync()).Model);
        Assert.False(component.Instance.HasUnsavedChanges);
    }

    [Fact]
    public async Task IngestionAndBackupChangesAreDraftsUntilSaved()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, "settings/backups");
        var ingestion = session.Activity.Ingestion;
        ingestion.Workers = 2;
        Assert.True(ingestion.SettingsDirty);
        Assert.NotEqual(2, (await vault.Scope.Settings.LoadIngestionOptionsAsync()).Workers);
        await ingestion.SaveOptionsAsync(vault.Scope.Settings);
        Assert.Equal(2, (await vault.Scope.Settings.LoadIngestionOptionsAsync()).Workers);
        Assert.False(ingestion.SettingsDirty);

        var backup = root.FindComponent<BackupWorkspace>().Instance.Draft;
        backup.LocalDirectory = vault.Root + "-backups";
        Assert.True(backup.HasChanges);
        Assert.False(backup.Ready);
        await backup.SaveAsync(vault.Scope.Backup);
        Assert.False(backup.HasChanges);
        Assert.True(backup.Ready);
    }

    [Theory]
    [InlineData("Keep editing", false, false)]
    [InlineData("Discard changes", true, false)]
    [InlineData("Save changes", true, true)]
    public async Task LeavingLlmSettingsOffersKeepDiscardOrSave(string choice, bool leaves, bool saves)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Vision.SaveSettingsAsync(new VisionSettings { Model = "original" });
        var checkpoint = await vault.Scope.Vision.OpenVisionCheckpointAsync();
        await checkpoint.UpdateAsync(state => state with { AutoAcceptVisionAnalysis = true });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, "settings/endpoints");
        var component = root.FindComponent<LlmEndpointSettings>().Instance;
        await root.Find("#model-select").InputAsync("edited");
        await root.InvokeAsync(() => session.Navigation.SwitchSettingsTabAsync("overview"));
        root.Render();
        Assert.True(session.Guard.IsPending);
        Assert.Equal("endpoints", session.Navigation.SettingsTab);
        await ChooseAsync(root, choice);
        Assert.Equal(leaves ? "overview" : "endpoints", session.Navigation.SettingsTab);
        var settings = await vault.Scope.Vision.LoadSettingsAsync();
        Assert.Equal(saves ? "edited" : "original", settings.Model);
        if (saves) Assert.True(Assert.Single(settings.Lanes).AutoAccept);
        Assert.False(session.Guard.IsPending);
        Assert.Equal(!leaves, component.HasUnsavedChanges);
    }

    [Fact]
    public async Task InvalidLlmSaveKeepsDraftAndPendingNavigation()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Vision.SaveSettingsAsync(new VisionSettings { Model = "original" });
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, "settings/endpoints");
        var component = root.FindComponent<LlmEndpointSettings>().Instance;
        await root.Find("#endpoint-url").InputAsync("invalid-url");
        await root.InvokeAsync(() => session.Navigation.SwitchWorkflowAsync("gallery"));
        root.Render();
        await ChooseAsync(root, "Save changes");
        Assert.Equal("settings", session.Navigation.Section);
        Assert.Equal("endpoints", session.Navigation.SettingsTab);
        Assert.True(session.Guard.IsPending);
        Assert.True(component.HasUnsavedChanges);
        Assert.Equal("invalid-url", root.Find("#endpoint-url").GetAttribute("value"));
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
        await using var ui = GalleryCapabilityTestSetup.CreateContext(vault);
        var (root, session) = await RenderHomeAsync(ui, section == "ingest" ? "ingest" : "settings/backups");
        if (section == "ingest") session.Activity.Ingestion.Workers = 2;
        else root.FindComponent<BackupWorkspace>().Instance.Draft.LocalDirectory = vault.Root + "-backups";
        await root.InvokeAsync(() => session.Navigation.SwitchWorkflowAsync("gallery"));
        root.Render();
        Assert.True(session.Guard.IsPending);
        Assert.NotEqual("gallery", session.Navigation.Section);
        await ChooseAsync(root, save ? "Save changes" : "Discard changes");
        Assert.Equal("gallery", session.Navigation.Section);
        Assert.False(session.Guard.IsPending);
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
}
