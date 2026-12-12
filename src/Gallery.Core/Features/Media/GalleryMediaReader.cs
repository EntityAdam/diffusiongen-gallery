using Gallery.Core.Features.Media.Processors;
using Gallery.Core.Features.Media.Formatters;
using System.Security.Cryptography;
using Gallery.Core.Features.Ingestion.Metadata;
using Gallery.Core.Features.Media.Export.Composers;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Core.Features.Validators;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp;

namespace Gallery.Core.Features.Media;

internal sealed class GalleryMediaReader(GalleryLifetime galleryLifetime, VaultSession vaultSession) : IGalleryMedia
{
    private const string PngDataUrlPrefix = "data:image/png;base64,";
    private const int FitMaxDimensionPixels = 1600;

    private IGalleryMediaStoreReader MediaStore => galleryLifetime.Current.GalleryStore;

    public async Task<string> ThumbnailAsync(string id)
    {
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        return await ReadThumbnailAsync(MediaStore, id, key.Bytes);
    }

    public async Task<Stream> ReadBrowsingThumbnailAsync(string id)
    {
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        return await MediaStore.ReadBrowsingThumbnailAsync(id, key.Bytes);
    }

    private static async Task<string> ReadThumbnailAsync(IGalleryMediaStoreReader galleryMediaStoreReader, string id, byte[] key)
    {
        using var thumbnail = await galleryMediaStoreReader.ReadThumbnailAsync(id, key);
        return PngDataUrlPrefix + Convert.ToBase64String(thumbnail.Content.Span);
    }

    public async Task<string> PreviewAsync(string id, ImageResolution resolution = ImageResolution.Fit)
    {
        OperationChoiceValidator.Validate(resolution);
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryMediaStoreReader = MediaStore;
        var imageRecord = await galleryMediaStoreReader.ReadRecordAsync(id, key.Bytes);
        return await ReadPreviewAsync(galleryMediaStoreReader, imageRecord, key.Bytes, resolution);
    }

    internal static async Task<string> ReadPreviewAsync(
        IGalleryMediaStoreReader galleryMediaStoreReader, ImageRecord imageRecord, byte[] key, ImageResolution resolution)
        => await ReadImageOrVideoThumbnailAsync(galleryMediaStoreReader, imageRecord, key,
            async () => await CreatePreviewAsync(await StoredMediaProcessor.ReadAsync(imageRecord, key), resolution));

    public async Task<string> ViewerImageAsync(string id, ImageResolution resolution)
    {
        OperationChoiceValidator.Validate(resolution);
        using var key = vaultSession.AcquireUnlockedSession().Borrow();
        var galleryMediaStoreReader = MediaStore;
        var imageRecord = await galleryMediaStoreReader.ReadRecordAsync(id, key.Bytes);
        return await ReadImageOrVideoThumbnailAsync(galleryMediaStoreReader, imageRecord, key.Bytes,
            async () => await CreateViewerImageAsync(imageRecord,
                await StoredMediaProcessor.ReadAsync(imageRecord, key.Bytes), resolution));
    }

    private static Task<string> ReadImageOrVideoThumbnailAsync(
        IGalleryMediaStoreReader galleryMediaStoreReader, ImageRecord imageRecord, byte[] key, Func<Task<string>> readStillImageAsync) =>
        imageRecord.IsVideo ? ReadThumbnailAsync(galleryMediaStoreReader, imageRecord.Id, key) : readStillImageAsync();

    public async Task<(Stream Content, string ContentType)> OpenMediaAsync(string id)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var imageRecord = await MediaStore.ReadRecordAsync(id, keyLease.Bytes);
        var plaintext = await StoredMediaProcessor.ReadAsync(imageRecord, keyLease.Bytes);
        return (new MemoryStream(plaintext, writable: false), imageRecord.ContentType);
    }

    public async Task<ExportFile> ExportAsync(string id)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var imageRecord = await MediaStore.ReadRecordAsync(id, keyLease.Bytes);
        return await ExportRecordAsync(imageRecord, keyLease.Bytes);
    }

    public async Task<ExportFile> ExportZipAsync(IEnumerable<string> ids)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        return await ExportComposer.ComposeZipAsync(EnumerateSelectionExports(MediaStore, ids, keyLease.Bytes));
    }

    private static async IAsyncEnumerable<ExportFile> EnumerateSelectionExports(
        IGalleryMediaStoreReader galleryMediaStoreReader, IEnumerable<string> ids, byte[] key)
    {
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
            yield return await ExportRecordAsync(await galleryMediaStoreReader.ReadRecordAsync(id, key), key);
    }

    private static async Task<ExportFile> ExportRecordAsync(ImageRecord imageRecord, byte[] key)
    {
        var plaintext = await StoredMediaProcessor.ReadAsync(imageRecord, key);
        try { return ExportComposer.Export(imageRecord, plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public async Task<ExportFile?> WorkflowAsync(string id)
    {
        using var keyLease = vaultSession.AcquireUnlockedSession().Borrow();
        var imageRecord = await MediaStore.ReadRecordAsync(id, keyLease.Bytes);
        var workflow = ComfyMetadata.WorkflowForExport(imageRecord.Metadata);
        return ExportComposer.ComposeWorkflow(imageRecord, workflow);
    }

    private static async Task<string> CreatePreviewAsync(
        byte[] plainImage, ImageResolution resolution)
    {
        try
        {
            using var image = Image.Load(plainImage);
            if (resolution == ImageResolution.Fit)
                image.Mutate(context => context.Resize(new ResizeOptions
                {
                    Size = new Size(FitMaxDimensionPixels, FitMaxDimensionPixels), Mode = ResizeMode.Max
                }));
            using var previewStream = new MemoryStream();
            await image.SaveAsPngAsync(previewStream, new PngEncoder { SkipMetadata = true });
            var dataUrl = PngDataUrlPrefix +
                Convert.ToBase64String(previewStream.GetBuffer(), 0, (int)previewStream.Length);
            CryptographicOperations.ZeroMemory(previewStream.GetBuffer());
            return dataUrl;
        }
        finally { CryptographicOperations.ZeroMemory(plainImage); }
    }

    private static async Task<string> CreateViewerImageAsync(
        ImageRecord imageRecord, byte[] plainImage, ImageResolution resolution)
    {
        try
        {
            if (resolution == ImageResolution.Original)
                return ImageContentFormats.DataUrlPrefix(imageRecord.ContentType) + Convert.ToBase64String(plainImage);

            using var image = Image.Load(plainImage);
            image.Mutate(context => context.Resize(new ResizeOptions
            {
                Size = new Size(FitMaxDimensionPixels, FitMaxDimensionPixels), Mode = ResizeMode.Max
            }).BackgroundColor(Color.Black));
            using var previewStream = new MemoryStream();
            try
            {
                await image.SaveAsJpegAsync(previewStream, new JpegEncoder { Quality = 85, SkipMetadata = true });
                return "data:image/jpeg;base64," +
                    Convert.ToBase64String(previewStream.GetBuffer(), 0, (int)previewStream.Length);
            }
            finally { CryptographicOperations.ZeroMemory(previewStream.GetBuffer()); }
        }
        finally { CryptographicOperations.ZeroMemory(plainImage); }
    }
}
