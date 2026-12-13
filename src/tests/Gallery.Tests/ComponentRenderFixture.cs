using Gallery.Core.Services;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using ShadCn.Blazor.Components;

namespace Gallery.Tests;

// Arrangement owns rendering dependencies; tests invoke the component render operation themselves.
internal sealed class ComponentRenderFixture : IAsyncDisposable
{
    private readonly ServiceProvider serviceProvider;
    public HtmlRenderer HtmlRenderer { get; }

    private ComponentRenderFixture(ServiceProvider serviceProvider, HtmlRenderer htmlRenderer)
    {
        this.serviceProvider = serviceProvider;
        HtmlRenderer = htmlRenderer;
    }

    public static ComponentRenderFixture Create(GalleryScope? galleryScope = null, IJSRuntime? jsRuntime = null)
    {
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging();
        serviceCollection.AddSingleton<IConfiguration>(new ConfigurationManager());
        serviceCollection.AddShadCnBlazorComponents();
        serviceCollection.AddSingleton<IJSRuntime>(jsRuntime ?? new NoOpJsRuntime());
        serviceCollection.AddScoped<Gallery.Web.Components.Features.Collections.OrganizationHistory>();
        if (galleryScope is not null) serviceCollection.AddGalleryCapabilities(galleryScope);
        ServiceProvider serviceProvider = serviceCollection.BuildServiceProvider();
        try
        {
            var htmlRenderer = new HtmlRenderer(serviceProvider, serviceProvider.GetRequiredService<ILoggerFactory>());
            return new ComponentRenderFixture(serviceProvider, htmlRenderer);
        }
        catch
        {
            serviceProvider.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await HtmlRenderer.DisposeAsync(); }
        finally { await serviceProvider.DisposeAsync(); }
    }

    internal sealed class NoOpJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult(identifier is "galleryViewer.createImageUrl" or "galleryMedia.createStreamUrl"
                ? (TValue)(object)"blob:test-media" : default!);
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);
    }
}
