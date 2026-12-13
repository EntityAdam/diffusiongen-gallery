using System.Net;
using Bunit;
using Gallery.Core.Models;
using Gallery.Web.Components.Features.Tags;
using Gallery.Web.Components.Shared;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.AspNetCore.Components;

namespace Gallery.Tests;

[Trait("Category", "class_test")]
public sealed class AdvancedSelectTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TogglingMenu_KeepsTheSameChevronImage(bool multiple)
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        var root = Render(ui, multiple, false, false, _ => { });
        const string chevron = "<img class=\"advanced-select-chevron\" src=\"images/advanced-select/chevron-down.svg\"";

        for (var toggle = 0; toggle < 4; toggle++)
        {
            var html = WebUtility.HtmlDecode(root.Markup);
            Assert.Contains(chevron, html);
            Assert.DoesNotContain("chevron-up.svg", html);
            Assert.Equal(toggle % 2 == 1, html.Contains(" is-open", StringComparison.Ordinal));
            Assert.Contains($"aria-expanded=\"{(toggle % 2 == 1 ? "true" : "false")}\"", html);
            await root.Find(".advanced-select-value").ClickAsync();
        }
    }

    [Fact]
    public async Task RequiredSelection_OpensItsMenu_AndCannotBeCleared()
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        IReadOnlyList<string> selected = [];
        var root = Render(ui, false, false, true, values => selected = values, allowClear: false);

        await Key(root, "focus");
        Assert.Contains("aria-expanded=\"true\"", WebUtility.HtmlDecode(root.Markup));
        await root.Find("input[role=combobox]").InputAsync("Design");
        await Key(root, "enter");

        Assert.Equal(new[] { "Design" }, selected);
        var html = WebUtility.HtmlDecode(root.Markup);
        Assert.DoesNotContain("aria-label=\"Clear Tags\"", html);
        Assert.Contains("aria-expanded=\"false\"", html);
    }

    [Fact]
    public async Task SingleSelection_SearchesDisplayLabelsAndPublishesFilterValues()
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        IReadOnlyList<string> selected = [];
        var labels = new Dictionary<string, string> { ["image"] = "Images only", ["video"] = "Videos only" };
        var root = Render(ui, false, false, true, values => selected = values, labels);

        await Key(root, "focus");
        await root.Find("input[role=combobox]").InputAsync("Videos only");
        Assert.Contains(">Videos only</span>", WebUtility.HtmlDecode(root.Markup));
        Assert.DoesNotContain(">Images only</span>", WebUtility.HtmlDecode(root.Markup));
        await Key(root, "enter");

        Assert.Equal(new[] { "video" }, selected);
        Assert.Contains("class=\"advanced-select-single\">Videos only</span>", WebUtility.HtmlDecode(root.Markup));
        Assert.Contains("aria-expanded=\"false\"", WebUtility.HtmlDecode(root.Markup));
        await root.Find("[aria-label='Clear Tags']").ClickAsync();
        Assert.Empty(selected);
    }

    [Fact]
    public async Task SingleSelection_SearchesCreatesClearsAndClosesOnSelection()
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        IReadOnlyList<string> selected = [];
        var root = Render(ui, false, false, false, values => selected = values);
        await Key(root, "focus");
        await root.Find("input[role=combobox]").InputAsync("de");
        Assert.Contains(">Design</span>", WebUtility.HtmlDecode(root.Markup));
        Assert.DoesNotContain(">Marketing</span>", WebUtility.HtmlDecode(root.Markup));
        Assert.Contains("value=\"\"", WebUtility.HtmlDecode(root.Markup));
        Assert.DoesNotContain("value=\"de\"", WebUtility.HtmlDecode(root.Markup));
        await Key(root, "enter");
        Assert.Equal(new[] { "Design" }, selected);
        Assert.Contains("aria-expanded=\"false\"", WebUtility.HtmlDecode(root.Markup));

        await Key(root, "focus");
        await root.Find("input[role=combobox]").InputAsync("Research");
        Assert.Contains("Create “Research”", WebUtility.HtmlDecode(root.Markup));
        await Key(root, "enter");
        Assert.Equal(new[] { "Research" }, selected);
        await root.Find("[aria-label='Clear Tags']").ClickAsync();
        Assert.Empty(selected);
    }

    [Fact]
    public async Task MultipleSelection_TogglesExistingValuesCreatesWithoutDuplicatesAndKeepsMenuOpen()
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        IReadOnlyList<string> selected = [];
        var root = Render(ui, true, false, false, values => selected = values);
        await Key(root, "focus");
        await root.Find("input[role=combobox]").InputAsync("design");
        Assert.DoesNotContain("Create “design”", WebUtility.HtmlDecode(root.Markup));
        await Key(root, "enter");
        Assert.Equal(new[] { "Design" }, selected);
        Assert.Contains("aria-label=\"Remove tag Design\"", WebUtility.HtmlDecode(root.Markup));
        Assert.Contains("aria-expanded=\"true\"", WebUtility.HtmlDecode(root.Markup));
        await root.Find("input[role=combobox]").InputAsync("Research");
        await Key(root, "enter");
        Assert.Equal(new[] { "Design", "Research" }, selected);
        await root.Find("input[role=combobox]").InputAsync("DESIGN");
        await Key(root, "enter");
        Assert.Equal(new[] { "Research" }, selected);
        await root.Find("[aria-label='Remove tag Research']").ClickAsync();
        Assert.Empty(selected);
        await Key(root, "escape");
        Assert.Contains("aria-expanded=\"false\"", WebUtility.HtmlDecode(root.Markup));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task RestrictedSelection_DoesNotPublishDisabledActionsOrCreateUnknownFilterValues(bool disabled, bool filter)
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        var changes = 0;
        var root = Render(ui, false, disabled, filter, _ => changes++);
        await Key(root, "focus");
        await root.Find("input[role=combobox]").InputAsync("Unknown");
        await Key(root, "enter");
        if (disabled) Assert.True(root.Find(".advanced-select-value").HasAttribute("disabled"));
        Assert.Equal(0, changes);
        if (filter) Assert.DoesNotContain("Create “Unknown”", WebUtility.HtmlDecode(root.Markup));
    }

    [Fact]
    public async Task Tagging_StagesRemovalsAndAdditionsUntilSave()
    {
        await using var ui = GalleryCapabilityTestSetup.CreateContext();
        TagEdit? saved = null;
        var image = new ImageRecord { Tags = "Design, Product" };
        var root = ui.Render<Tagging>(p => p.Add(c => c.Images, [image])
            .Add(c => c.Save, (TagEdit edit) => saved = edit));
        await root.Find("[aria-label='Remove tag Design']").ClickAsync();
        await root.Find(".advanced-select-value").ClickAsync();
        await root.Find("input[role=combobox]").InputAsync("Research");
        await root.Find(".advanced-select-create-button").ClickAsync();
        Assert.Null(saved);
        Assert.Empty(root.FindAll("[aria-label='Remove tag Design']"));
        Assert.Single(root.FindAll("[aria-label='Remove tag Product']"));
        Assert.Single(root.FindAll("[aria-label='Remove tag Research']"));
        await root.Find("form").SubmitAsync();
        Assert.Equal([image.Id], saved!.Ids);
        Assert.Equal(["Design"], saved.Removed);
        Assert.Equal(["Research"], saved.Added);
    }

    private static IRenderedComponent<TestHost> Render(BunitContext ui, bool multiple, bool disabled, bool filter,
        Action<IReadOnlyList<string>> changed, IReadOnlyDictionary<string, string>? labels = null, bool allowClear = true) =>
        ui.Render<TestHost>(p => p.Add(c => c.Multiple, multiple).Add(c => c.Disabled, disabled)
            .Add(c => c.AllowCreate, !filter).Add(c => c.Changed, changed)
            .Add(c => c.OptionLabels, labels).Add(c => c.AllowClear, allowClear));

    private static Task Key(IRenderedComponent<TestHost> root, string key) =>
        root.InvokeAsync(() => root.FindComponent<AdvancedSelect>().Instance.HandleKey(key));

    private sealed class TestHost : ComponentBase
    {
        [Parameter] public bool Multiple { get; set; }
        [Parameter] public bool Disabled { get; set; }
        [Parameter] public bool AllowCreate { get; set; }
        [Parameter] public bool AllowClear { get; set; } = true;
        [Parameter] public IReadOnlyDictionary<string, string>? OptionLabels { get; set; }
        [Parameter] public Action<IReadOnlyList<string>>? Changed { get; set; }
        private string value = "";
        private IReadOnlyList<string> values = [];
        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<AdvancedSelect>(0);
            builder.AddAttribute(1, nameof(AdvancedSelect.Options), OptionLabels is null ? new[] { "Design", "DESIGN", "Development", "Marketing" } : OptionLabels.Keys);
            builder.AddAttribute(2, nameof(AdvancedSelect.Multiple), Multiple);
            builder.AddAttribute(3, nameof(AdvancedSelect.Disabled), Disabled);
            builder.AddAttribute(4, nameof(AdvancedSelect.AllowCreate), AllowCreate);
            builder.AddAttribute(5, nameof(AdvancedSelect.Label), "Tags");
            builder.AddAttribute(6, nameof(AdvancedSelect.ItemLabel), "tag");
            builder.AddAttribute(7, nameof(AdvancedSelect.Value), value);
            builder.AddAttribute(8, nameof(AdvancedSelect.Values), values);
            builder.AddAttribute(9, nameof(AdvancedSelect.ValueChanged), EventCallback.Factory.Create<string>(this, updated =>
            { value = updated; Changed?.Invoke(string.IsNullOrEmpty(updated) ? [] : new[] { updated }); }));
            builder.AddAttribute(10, nameof(AdvancedSelect.ValuesChanged), EventCallback.Factory.Create<IReadOnlyList<string>>(this, updated =>
            { values = updated; Changed?.Invoke(updated); }));
            builder.AddAttribute(11, nameof(AdvancedSelect.OptionLabels), OptionLabels);
            builder.AddAttribute(12, nameof(AdvancedSelect.AllowClear), AllowClear);
            builder.CloseComponent();
        }
    }
}
