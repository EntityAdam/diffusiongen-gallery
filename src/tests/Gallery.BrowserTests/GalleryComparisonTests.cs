using Gallery.Tests;
using Gallery.Web.Components;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Gallery.BrowserTests;

public sealed class GalleryComparisonTests
{
    [Fact]
    public async Task Compare_requires_a_matching_pair_and_reveals_the_second_image()
    {
        using var vault = new TestVault();
        await vault.InitializeAsync();
        foreach (var (name, width, height) in new[] { ("base.png", 80, 40), ("overlay.png", 40, 20), ("square.png", 40, 40) })
        {
            using var image = new Image<Rgba32>(width, height, new Rgba32((byte)width, 0, 0));
            using var png = new MemoryStream();
            image.SaveAsPng(png);
            png.Position = 0;
            await vault.Scope.Ingestion.ImportAsync(png, name, "folder");
        }
        vault.Scope.Vault.LockVault();

        await using var application = new WebApplicationFactory<App>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton(vault.Scope)));
        application.UseKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        using var client = application.CreateClient();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        var page = await browser.NewPageAsync();
        await page.GotoAsync(new Uri(client.BaseAddress!, "gallery").AbsoluteUri);
        await page.GetByLabel("Passphrase", new() { Exact = true }).FillAsync(TestVault.Passphrase);
        ILocator Button(string name) => page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true });
        await Button("Unlock gallery").ClickAsync();
        await Button("Change view").ClickAsync();
        var compare = Button("Compare");
        await Expect(compare).ToBeDisabledAsync();
        await Button("Select base").ClickAsync();
        await Expect(compare).ToBeDisabledAsync();
        await Button("Select square").ClickAsync();
        await Expect(compare).ToBeDisabledAsync();
        await Button("Select overlay").ClickAsync();
        await Expect(compare).ToBeDisabledAsync();
        await Button("Select square").ClickAsync();
        await Expect(compare).ToBeEnabledAsync();
        await compare.ClickAsync();

        var dialog = page.GetByRole(AriaRole.Dialog, new() { Name = "Compare images" });
        var slider = dialog.GetByRole(AriaRole.Slider);
        var overlay = dialog.GetByAltText("B: overlay");
        await Expect(dialog.GetByAltText("A: base")).ToBeVisibleAsync();
        await Expect(overlay).ToHaveCSSAsync("clip-path", "inset(0px 50% 0px 0px)");
        var bounds = await slider.BoundingBoxAsync();
        Assert.NotNull(bounds);
        Assert.Equal(2, bounds.Width / bounds.Height, 2);
        await page.Mouse.MoveAsync(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        await page.Mouse.DownAsync();
        await page.Mouse.MoveAsync(bounds.X + bounds.Width / 4, bounds.Y + bounds.Height / 2);
        await page.Mouse.UpAsync();
        Assert.InRange(int.Parse(await slider.InputValueAsync()), 24, 26);
        await slider.PressAsync("End");
        await Expect(overlay).ToHaveCSSAsync("clip-path", "inset(0px 0% 0px 0px)");
        await slider.PressAsync("Home");
        await Expect(overlay).ToHaveCSSAsync("clip-path", "inset(0px 100% 0px 0px)");
        await slider.PressAsync("Escape");
        await Expect(dialog).ToHaveCountAsync(0);
        await Expect(compare).ToBeEnabledAsync();
    }
}
