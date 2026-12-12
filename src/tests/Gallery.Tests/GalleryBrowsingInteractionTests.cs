using AngleSharp.Dom;
using Bunit;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Web.Components.Features.Browsing;
using Gallery.Web.Components.Features.Collections;
using Gallery.Web.Components.Features.Media;
using Gallery.Web.Components.Features.Settings;
using Gallery.Web.Components.Pages;
using Gallery.Web.Components.Shared;
using Gallery.Web.Components.Workspace;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using ShadCn.Blazor.Components;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class GalleryBrowsingInteractionTests
{
    [Fact]
    public async Task Card_controls_update_selection_rating_and_favorite()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await using var ui = CreateContext(vault);
        var gallery = await RenderGalleryAsync(ui);

        await gallery.Find("button[aria-label='Select sample']").ClickAsync();
        Assert.Equal("true", gallery.Find("button[aria-label='Select sample']").GetAttribute("aria-pressed"));
        await gallery.Find("button[aria-label='Rate 3 out of 5 stars']").ClickAsync();
        Assert.NotNull(gallery.Find("[role=group][aria-label='Rating for sample: 3 out of 5 stars']"));
        await gallery.Find("button[aria-label='Favorite']").ClickAsync();
        Assert.Equal("true", gallery.Find("button[aria-label='Remove favorite']").GetAttribute("aria-pressed"));
        await gallery.Find("button[aria-label='Clear rating']").ClickAsync();
        var saved = Assert.Single(await vault.Scope.Catalog.ListAsync());
        Assert.Equal(0, saved.Rating);
        Assert.True(saved.IsFavorite);
    }

    [Fact]
    public async Task Card_shows_original_filename_dimensions_size_and_generation_metadata()
    {
        await using var ui = CreateContext();
        var card = ui.Render<GalleryImageCard>(p => p.Add(c => c.Image, new ImageRecord
        {
            Name = "display name", OriginalName = "original.png", Width = 1536, Height = 1024, OriginalBytes = 2516582,
            IsReviewed = true, Generation = new() { Model = @"models\cat.safetensors", Prompt = "a cat in sunlight" }
        }));

        Assert.Equal("original.png", card.Find("h3").TextContent);
        var text = string.Concat(card.Nodes.Select(node => node.TextContent));
        Assert.Contains("1536 × 1024", text);
        Assert.Contains("2.4 MiB", text);
        Assert.Contains("Model: cat", text);
        Assert.DoesNotContain("cat.safetensors", text);
        Assert.Contains("a cat in sunlight", text);
        var labels = card.FindAll("[role=img]").Select(icon => icon.GetAttribute("aria-label")).ToArray();
        Assert.Contains("Image", labels);
        Assert.Contains("Reviewed", labels);
        Assert.Contains("AI generated: ComfyUI metadata detected", labels);
    }

    [Theory]
    [InlineData(false, false, "Not analyzed")]
    [InlineData(true, false, "Vision analysis accepted")]
    [InlineData(false, true, "Vision analysis awaiting acceptance")]
    [InlineData(true, true, "Vision analysis awaiting acceptance")]
    public async Task Card_announces_pending_suggestions_before_accepted_analysis(bool analyzed, bool pending, string expected)
    {
        await using var ui = CreateContext();
        var card = ui.Render<GalleryImageCard>(p => p
            .Add(c => c.Image, new ImageRecord { Description = analyzed ? "vision result" : "" })
            .Add(c => c.HasSuggestion, pending));

        Assert.NotNull(card.Find($"[role=img][aria-label='{expected}']"));
    }

    [Fact]
    public async Task Card_labels_unreviewed_video_without_generation_metadata()
    {
        await using var ui = CreateContext();
        var card = ui.Render<GalleryImageCard>(p => p.Add(c => c.Image, new ImageRecord { MediaType = "video" }));

        var labels = card.FindAll("[role=img]").Select(icon => icon.GetAttribute("aria-label")).ToArray();
        Assert.Contains("Video", labels);
        Assert.Contains("Not reviewed", labels);
        Assert.DoesNotContain("AI generated: ComfyUI metadata detected", labels);
    }

    [Theory]
    [InlineData("Review statuses")]
    [InlineData("Deletion statuses")]
    [InlineData("Media types")]
    [InlineData("Orientations")]
    [InlineData("Analysis statuses")]
    [InlineData("Ratings")]
    [InlineData("Tags")]
    public async Task Clear_filter_changes_only_the_chosen_criterion(string label)
    {
        await using var ui = CreateContext();
        var filter = new GalleryFilter
        {
            Review = "reviewed", Deletion = "marked", Media = "video", Orientation = "portrait",
            Analysis = "analyzed", MinRating = 4, CommaSeparatedTagNames = "cat, dog", Vision = new() { Subject = "cat" }
        };
        GalleryFilter? changed = null;
        var panel = ui.Render<GalleryFilterPanel>(p => p.Add(c => c.Filter, filter)
            .Add(c => c.Changed, (GalleryFilter update) => changed = update));
        if (label == "Tags")
        {
            await panel.Find("button[aria-label='Remove tag cat']").ClickAsync();
            Assert.Equal(filter with { CommaSeparatedTagNames = "dog" }, changed);
        }
        await panel.Find($"button[aria-label='Clear {label}']").ClickAsync();
        Assert.Equal(label switch
        {
            "Review statuses" => filter with { Review = GalleryFilter.AnyValue },
            "Deletion statuses" => filter with { Deletion = GalleryFilter.AnyValue },
            "Media types" => filter with { Media = GalleryFilter.AnyValue },
            "Orientations" => filter with { Orientation = GalleryFilter.AnyValue },
            "Analysis statuses" => filter with { Analysis = GalleryFilter.AnyValue },
            "Ratings" => filter with { MinRating = 0 },
            "Tags" => filter with { CommaSeparatedTagNames = "" },
            _ => throw new ArgumentOutOfRangeException(nameof(label))
        }, changed);
    }

    [Fact]
    public async Task Removing_search_chip_rejects_pending_browser_edits_and_preserves_other_filters()
    {
        await using var ui = CreateContext();
        var filter = new GalleryFilter { Search = "portrait", CommaSeparatedTagNames = "cat, dog", MinRating = 4 };
        var changes = new List<GalleryFilter>();
        var panel = ui.Render<GalleryFilterPanel>(p => p.Add(c => c.Filter, filter)
            .Add(c => c.Changed, changes.Add));
        var (folder, revision) = ui.JSInterop.Invocations["galleryFilterInput.attach"].Select(call =>
            (Input: ((DotNetObjectReference<DebouncedFilterInput>)call.Arguments[1]!).Value, Revision: (long)call.Arguments[3]!))
            .Single(client => client.Input.Id == "folder");
        const string remove = "[aria-label='Active filters'] button[aria-label='Remove Search: portrait']";
        Assert.DoesNotContain(panel.FindAll("button"), button => button.TextContent.Trim() == "Reset filters");
        await panel.Find(remove).ClickAsync();
        var cleared = Assert.Single(changes);
        Assert.Equal(filter with { Search = "" }, cleared);
        panel.Render(p => p.Add(c => c.Filter, cleared));
        Assert.Empty(panel.FindAll(remove));

        // Folder's bound value did not change; only the panel reset can invalidate its pending edit.
        Assert.False(await panel.InvokeAsync(() => folder.CommitAsync("stale folder", revision)));
        Assert.Single(changes);
    }

    [Fact]
    public async Task Filter_panel_renders_inline_and_expands_only_sections_with_active_filters()
    {
        await using var ui = CreateContext();
        var filter = new GalleryFilter { Deletion = GalleryFilter.AnyValue, Orientation = "portrait" };
        var panel = ui.Render<GalleryFilterPanel>(p => p.Add(c => c.Filter, filter)
            .Add(c => c.Images, [new ImageRecord(), new ImageRecord()]).Add(c => c.ResultCount, 1));

        Assert.Empty(panel.FindAll("dialog, [role=dialog], [aria-modal], select, datalist"));
        Assert.Equal("1 of 2 media items match", panel.Find("[aria-live=polite]").TextContent.Trim());
        var mediaOptions = panel.FindAll("[role=listbox][aria-label='Media types'] [role=option]");
        foreach (var label in new[] { "All media", "Images only", "Videos only" })
            Assert.Contains(mediaOptions, option => option.TextContent.Contains(label));
        Assert.Contains(panel.FindAll("[role=listbox][aria-label='Analysis statuses'] [role=option]"),
            option => option.TextContent.Contains("Awaiting approval"));
        Assert.Equal(1, GalleryFilterPanel.CountActive(filter));
        Assert.Equal(0, GalleryFilterPanel.CountChanged(new GalleryFilter()));
        Assert.Equal(2, GalleryFilterPanel.CountChanged(filter));

        foreach (var (title, expanded, field) in new[] {
            ("Media & dimensions", true, "Media type"), ("Organization", false, "Collection"),
            ("Vision analysis", false, "Analysis status"), ("Imported date", false, "From") })
        {
            var toggle = Assert.Single(panel.FindAll("button[aria-controls]"), b => b.TextContent.Trim().StartsWith(title));
            Assert.Equal(expanded ? "true" : "false", toggle.GetAttribute("aria-expanded"));
            var section = panel.Find($"[id='{toggle.GetAttribute("aria-controls")}']");
            Assert.Equal(!expanded, section.HasAttribute("hidden"));
            Assert.Contains(section.QuerySelectorAll("label"), label => label.TextContent.Trim() == field);
        }
    }

    [Fact]
    public async Task Initial_cards_remain_browsable_while_the_next_page_loads()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var records = BrowsingWorkspaceFixture.CreateImages(15).Select((r, i) =>
            r with { ImportedAt = DateTimeOffset.UnixEpoch.AddDays(-i) }).ToList();
        await using var ui = CreateContext(vault);
        ui.Services.AddSingleton<IGalleryCatalog>(new BrowsingWorkspaceFixture.BrowsingCatalogSource(vault.Scope.Catalog, records, release.Task));
        ui.Services.AddSingleton<IGalleryMedia>(new BrowsingWorkspaceFixture.ThumbnailMedia());
        var gallery = await RenderGalleryAsync(ui);
        Assert.Contains("initial page", gallery.Find("section[aria-label='Gallery'] [role=status]").TextContent);
        string[] Filenames() => gallery.FindAll("section[aria-label='Gallery'] h3").Select(e => e.TextContent).ToArray();
        IElement Next() => gallery.FindAll("button").Single(e => e.TextContent.Trim() == "Next");
        try
        {
            Assert.Equal(records.Take(12).Select(r => r.Name), Filenames());
            Assert.True(Next().HasAttribute("disabled"));
            await gallery.Find("button[aria-label='Select 00']").ClickAsync();
        }
        finally { release.TrySetResult(); }

        await gallery.WaitForAssertionAsync(() => Assert.False(Next().HasAttribute("disabled")));
        Assert.Empty(gallery.FindAll("section[aria-label='Gallery'] [role=status]"));
        Assert.Equal("true", gallery.Find("button[aria-label='Select 00']").GetAttribute("aria-pressed"));
        await Next().ClickAsync();
        Assert.Equal(records.Skip(12).Select(r => r.Name), Filenames());
    }

    [Fact]
    public async Task Sidebar_lists_workflows_in_navigation_order()
    {
        await using var ui = CreateContext();
        var nav = ui.Render<WorkspaceNavigation>(p => p.Add(c => c.ItemDisabled, _ => false));
        Assert.Equal(["Gallery", "Change view", "Filters", "Organize", "Review", "AI analysis", "Collections",
            "Tags", "Duplicates", "Import media", "Trash"],
            nav.FindAll("nav :is(a,button)").Select(e => e.GetAttribute("aria-label")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Collection_grouping_renders_in_both_gallery_modes(bool infiniteScroll)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var collection = await vault.Scope.Collections.CreateCollectionAsync("Alpine");
        var set = await vault.Scope.Collections.CreateSetAsync(collection.Id, "Hikes");
        var records = BrowsingWorkspaceFixture.CreateImages(14).Select((record, index) =>
            index < 13 ? record with { SetId = set.Id } : record).ToList();
        if (infiniteScroll)
        {
            await vault.Scope.Settings.SavePreferencesAsync(new()
            {
                ExperimentalFeatures = new UiPreferences().ExperimentalFeatures.SetItem(ExperimentalFeatures.InfiniteScroll.Id, true)
            });
        }
        await using var ui = CreateContext(vault);
        ui.JSInterop.Setup<string>("galleryMedia.createStreamUrl", _ => true).SetResult("blob:test-media");
        ui.Services.AddSingleton<IGalleryCatalog>(new BrowsingWorkspaceFixture.BrowsingCatalogSource(vault.Scope.Catalog, records));
        ui.Services.AddSingleton<IGalleryMedia>(new BrowsingWorkspaceFixture.ThumbnailMedia());
        var gallery = await RenderGalleryAsync(ui);

        await gallery.Find("nav button[aria-label='Change view']").ClickAsync();
        await gallery.Find("#view-grouping").ChangeAsync("collection");

        if (infiniteScroll)
        {
            var grid = gallery.FindComponent<VirtualGalleryGrid>();
            await grid.InvokeAsync(() => grid.Instance.ViewportChanged(new(0, 4, 1010, 2400, 0, [])));
            Assert.Equal(["Alpine (13)", "Unorganized (1)"], Headers());
        }
        else
        {
            Assert.Equal(["Alpine (13)"], Headers());
            await gallery.FindAll("button[data-gallery-page-navigation]").Last().ClickAsync();
            Assert.Equal(["Alpine (13) (continued)", "Unorganized (1)"], Headers());
        }

        string[] Headers() => gallery.FindAll("section[aria-label=Gallery] .col-span-full > strong")
            .Select(header => header.TextContent.Trim()).ToArray();
    }

    [Theory]
    [InlineData("Change view", "Change view")]
    [InlineData("Filters", "Filters")]
    [InlineData("Review", "Guided review")]
    [InlineData("AI analysis", "AI analysis")]
    [InlineData("Organize", "Organize")]
    public async Task Sidebar_tool_toggles_its_drawer(string label, string title)
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        await using var ui = CreateContext(vault);
        var gallery = await RenderGalleryAsync(ui);
        var selector = $"nav button[aria-label='{label}']";
        await gallery.Find(selector).ClickAsync();
        Assert.Equal(title, gallery.Find("aside:not([hidden]) h2").TextContent);
        Assert.Equal("page", gallery.Find(selector).GetAttribute("aria-current"));
        await gallery.Find(selector).ClickAsync();
        Assert.Empty(gallery.FindAll("aside:not([hidden]) h2"));
        Assert.Equal("page", gallery.Find("nav [aria-label='Gallery']").GetAttribute("aria-current"));
    }

    [Fact]
    public async Task Trash_selection_enables_restore_and_delete_with_confirmation()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var record = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "marked.png", "folder");
        await vault.Scope.Records.UpdateAsync(record.Id, edit => edit with { IsMarkedForDeletion = true });
        await using var ui = CreateContext(vault);
        var gallery = await RenderGalleryAsync(ui);
        await gallery.Find("nav button[aria-label=Trash]").ClickAsync();
        IElement TrashAction(string name) => gallery.FindAll("section[aria-label=Trash] button").Single(b => b.TextContent.Trim() == name);
        Assert.True(TrashAction("Delete Forever").HasAttribute("disabled"));
        Assert.True(TrashAction("Restore").HasAttribute("disabled"));
        await gallery.Find("button[aria-label='Select marked']").ClickAsync();
        Assert.False(TrashAction("Delete Forever").HasAttribute("disabled"));
        Assert.False(TrashAction("Restore").HasAttribute("disabled"));

        await TrashAction("Delete Forever").ClickAsync();
        const string removalDialog = "dialog[aria-labelledby=removal-title]";
        IElement DialogAction(string name) => gallery.FindAll($"{removalDialog} button").Single(b => b.TextContent.Trim() == name);
        Assert.Contains("marked", gallery.Find($"{removalDialog} details").TextContent);
        Assert.Empty(gallery.FindAll($"{removalDialog} select, {removalDialog} input"));
        Assert.Equal(record.Id, Assert.Single(await vault.Scope.Catalog.ListAsync()).Id);

        await DialogAction("Cancel").ClickAsync();
        Assert.Empty(gallery.FindAll(removalDialog));
        Assert.Equal(record.Id, Assert.Single(await vault.Scope.Catalog.ListAsync()).Id);

        await TrashAction("Delete Forever").ClickAsync();
        await DialogAction("Delete Forever").ClickAsync();
        Assert.Empty(await vault.Scope.Catalog.ListAsync());
        Assert.Empty(gallery.FindAll(removalDialog));
    }

    [Fact]
    public async Task Organize_and_analysis_keep_the_selected_media_when_switching_tools()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var image = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await vault.Scope.Records.UpdateAsync(image.Id, edit => edit with { Tags = "portrait" });
        await using var ui = CreateContext(vault);
        var gallery = await RenderGalleryAsync(ui);
        await gallery.Find("nav button[aria-label=Organize]").ClickAsync();
        await gallery.Find("button[aria-label='Select sample']").ClickAsync();
        await gallery.Find("nav button[aria-label='AI analysis']").ClickAsync();
        var analyze = Assert.Single(gallery.FindAll("aside button"), b => b.TextContent.Trim() == "Analyze selected (1)");
        Assert.False(analyze.HasAttribute("disabled"));
        await gallery.Find("nav button[aria-label=Organize]").ClickAsync();
        Assert.NotNull(gallery.Find("aside button[aria-label='Remove tag portrait']"));
    }

    [Fact]
    public async Task Organize_stays_open_with_updated_tags_after_save()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var record = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng()), "sample.png", "folder");
        await vault.Scope.Records.UpdateAsync(record.Id, edit => edit with { Tags = "cat, dog" });
        await using var ui = CreateContext(vault);
        var gallery = await RenderGalleryAsync(ui);
        await gallery.Find("button[aria-label='Select sample']").ClickAsync();
        await gallery.Find("nav button[aria-label=Organize]").ClickAsync();
        await gallery.Find("button[aria-label='Remove tag cat']").ClickAsync();
        await gallery.Find("aside button[type=submit]").ClickAsync();
        Assert.Equal("dog", Assert.Single(await vault.Scope.Catalog.ListAsync()).Tags);
        Assert.NotNull(gallery.Find("aside button[aria-label='Remove tag dog']"));
        Assert.Empty(gallery.FindAll("aside button[aria-label='Remove tag cat']"));
        Assert.True(gallery.Find("aside button[type=submit]").HasAttribute("disabled"));
    }

    [Fact]
    public async Task Originals_tab_scans_recorded_paths_and_requires_confirmation_to_delete()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        var bytes = GalleryTests.MakePng();
        var originalPath = Path.Combine(vault.Root, "kept.png");
        await File.WriteAllBytesAsync(originalPath, bytes);
        var record = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(bytes), "kept.png", vault.Root, originalPath);
        await vault.Scope.Records.UpdateAsync(record.Id, edit => edit with { IsMarkedForDeletion = true });
        var missing = await vault.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(40, 20)),
            "missing.png", vault.Root, Path.Combine(vault.Root, "missing.png"));
        await using var ui = CreateContext(vault);
        var gallery = ui.Render<Home>(parameters => parameters.Add(component => component.Route, "ingest"));
        await gallery.WaitForElementAsync("[aria-label='Ingest media sections']", TimeSpan.FromSeconds(10));

        IElement Button(string text, string selector = "button") =>
            Assert.Single(gallery.FindAll(selector), element => element.TextContent.Trim() == text);
        await Button("Originals").ClickAsync();
        Assert.Empty(gallery.FindAll("#source"));
        await Button("Scan originals").ClickAsync();
        const string originals = "ul[aria-label='Original source files']";
        var row = gallery.Find($"{originals} li");
        Assert.Contains(originalPath, row.TextContent);
        Assert.True(Button("Delete originals").HasAttribute("disabled"));
        Assert.True(Button("Select none").HasAttribute("disabled"));
        await Button("Select all").ClickAsync();
        Assert.Single(gallery.FindAll($"{originals} input[checked]"));
        Assert.Single(gallery.FindAll($"{originals} input[disabled]:not([checked])"));
        Assert.True(Button("Select all").HasAttribute("disabled"));
        await Button("Select none").ClickAsync();
        Assert.Empty(gallery.FindAll($"{originals} input[checked]"));
        Assert.True(Button("Delete originals").HasAttribute("disabled"));

        row = gallery.Find($"{originals} li");
        await row.QuerySelector("input")!.ChangeAsync(true);
        await Button("Delete originals").ClickAsync();

        const string dialog = "dialog[aria-labelledby=delete-originals-title]";
        Assert.Contains(originalPath, gallery.Find($"{dialog} details").TextContent);
        await Button("Cancel", $"{dialog} button").ClickAsync();
        Assert.True(File.Exists(originalPath));

        await Button("Delete originals").ClickAsync();
        await Button("Permanently delete originals", $"{dialog} button").ClickAsync();
        Assert.False(File.Exists(originalPath));
        var catalog = await vault.Scope.Catalog.ListAsync();
        Assert.Equal(2, catalog.Count);
        Assert.Contains(catalog, item => item.Id == record.Id && item.IsMarkedForDeletion);
        Assert.Contains(catalog, item => item.Id == missing.Id);
        Assert.Contains("1 deleted", gallery.Markup);
        await Button("Scan originals").ClickAsync();
        Assert.Contains("Deleted during Originals cleanup", gallery.Markup);
    }

    private static async Task<IRenderedComponent<Home>> RenderGalleryAsync(BunitContext ui)
    {
        var gallery = ui.Render<Home>();
        await gallery.WaitForElementAsync("section[aria-label='Gallery']", TimeSpan.FromSeconds(10));
        return gallery;
    }

    private static BunitContext CreateContext(TestVault? vault = null)
    {
        var ui = new BunitContext();
        ui.JSInterop.Mode = JSRuntimeMode.Loose;
        ui.Services.AddSingleton<IConfiguration>(new ConfigurationManager());
        ui.Services.AddShadCnBlazorComponents();
        ui.Services.AddScoped<OrganizationHistory>();
        if (vault is not null) ui.Services.AddGalleryCapabilities(vault.Scope);
        return ui;
    }
}
