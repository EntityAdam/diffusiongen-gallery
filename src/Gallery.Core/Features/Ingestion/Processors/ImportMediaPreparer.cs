using Gallery.Core.Features.Media.Processors;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Ingestion.Metadata;
using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Features.Ingestion.Managers.Reporters;
using Gallery.Core.Features.Ingestion.Managers.Scanners;
using Gallery.Core.Features.Ingestion.Managers.Validators;
using Gallery.Core.Features.Media;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Core.Features.Diagnostics.Models;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Memory;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp;

namespace Gallery.Core.Features.Ingestion.Processors;

internal sealed class ImportMediaPreparer(VideoTools? videoTools)
{
    private const string ImagesStorageDirectoryName = "images";
    private const int ThumbnailMaxDimensionPixels = 384;

    public bool VideoToolsAreAvailable => videoTools?.IsAvailable == true;

    public static async Task<PreparedImport> PrepareImageAsync(
        MemoryStream memoryStream, string name, string sourceFolder, string sourcePath, string sourceHash, byte[] key,
        IngestionTimings? ingestionTimings, string mediaRoot)
    {
        var stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
        memoryStream.Position = 0;
        using var image = await DecodeImportImageAsync(memoryStream);
        ImportMediaValidator.ValidateImageDimensions(image.Width, image.Height);
        var contentType = ImportMediaValidator.RequireSupportedContentType(image.Metadata.DecodedImageFormat);
        ImportMediaValidator.ValidateImageFrames(image.Frames.Count);
        var metadata = SerializeImageMetadata(image);
        ingestionTimings?.Record(IngestionStage.Decode, stageStart);
        stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var thumbnailBytes = await CreateThumbnailAsync(image);
        ingestionTimings?.Record(IngestionStage.Thumbnail, stageStart);
        var imageRecord = CreateImageRecord(
            image, memoryStream.Length, name, sourceFolder, sourcePath, sourceHash, contentType, metadata, mediaRoot);
        try
        {
            stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var encrypted = StoredMediaProcessor.EncryptImport(imageRecord,
                memoryStream.GetBuffer().AsSpan(0, (int)memoryStream.Length), thumbnailBytes, key);
            ingestionTimings?.Record(IngestionStage.Encrypt, stageStart);
            return new PreparedImport(imageRecord,
                ImmutableCollectionsMarshal.AsImmutableArray(encrypted.EncryptedMedia),
                ImmutableCollectionsMarshal.AsImmutableArray(encrypted.EncryptedThumbnail));
        }

        finally { CryptographicOperations.ZeroMemory(thumbnailBytes); }
    }

    private static string SerializeImageMetadata(Image image) =>
        JsonSerializer.Serialize(new ImageMetadataPayload(
            image.Metadata.GetPngMetadata().TextData.Select(chunk => new MetadataText(chunk.Keyword, chunk.Value)),
            image.Metadata.ExifProfile?.Values.Select(value => $"{value.Tag}: {value.GetValue()}")),
            IngestionJson.Default.ImageMetadataPayload);

    private static ImageRecord CreateImageRecord(
        Image image, long originalByteCount, string name, string sourceFolder, string sourcePath,
        string sourceHash, string contentType, string metadata, string mediaRoot)
    {
        var imageRecord = new ImageRecord
        {
            Name = Path.GetFileNameWithoutExtension(name),
            OriginalName = Path.GetFileName(name),
            SourceFolder = sourceFolder,
            SourcePath = sourcePath,
            Width = image.Width,
            Height = image.Height,
            OriginalBytes = originalByteCount,
            Sha256 = sourceHash,
            ContentSha256 = sourceHash,
            ContentType = contentType,
            Metadata = metadata,
            Generation = ComfyMetadata.Extract(metadata),
            MetadataVersion = ComfyMetadata.Version
        };
        return imageRecord with
        {
            StoredPath = Path.Combine(mediaRoot, ImagesStorageDirectoryName, imageRecord.Id[..2],
                imageRecord.Id[2..4], imageRecord.Id + StoredMediaProcessor.EncryptedPngExtension)
        };
    }

    private static async Task<Image<Rgba32>> DecodeImportImageAsync(Stream stream)
    {
        var configuration = Configuration.Default.Clone();
        configuration.MaxDegreeOfParallelism = 1;
        configuration.MemoryAllocator = MemoryAllocator.Create(new MemoryAllocatorOptions
        {
            AllocationLimitMegabytes = 256,
            AccumulativeAllocationLimitMegabytes = 512,
            MaximumPoolSizeMegabytes = 0
        });
        try
        {
            return await Image.LoadAsync<Rgba32>(new DecoderOptions
            {
                Configuration = configuration,
                MaxFrames = 2
            }, stream);
        }
        catch (InvalidMemoryOperationException invalidMemoryOperationException)
        {
            throw new InvalidOperationException("Image exceeds the bounded decode memory limit.", invalidMemoryOperationException);
        }
    }

    /// <summary>
    /// ffprobe/ffmpeg need a file, so the plaintext MP4 is written briefly into a private temp directory
    /// that is deleted as soon as the metadata and first frame are read.
    /// </summary>
    public async Task<PreparedImport> PrepareVideoAsync(
        ReadOnlyMemory<byte> sourceVideoBytes, string name, string sourceFolder, string sourcePath, string sourceHash, byte[] key,
        IngestionTimings? ingestionTimings, string mediaRoot)
    {
        var videoTools = RequiredVideoTools();
        var stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var temporaryDirectory = CreatePrivateTemporaryVideoDirectory();
        var temporaryVideoPath = Path.Combine(temporaryDirectory, "source" + IngestionSourceScanner.Mp4Extension);
        byte[]? videoFrameBytes = null;
        VideoTools.ProbeResult probeResult;
        try
        {
            await WriteTemporaryVideoAsync(temporaryVideoPath, sourceVideoBytes);
            probeResult = await videoTools.ProbeAsync(temporaryVideoPath);
            ImportMediaValidator.ValidateVideo(probeResult);
            videoFrameBytes = await videoTools.FirstFrameAsync(temporaryVideoPath, probeResult.StreamIndex);
        }
        finally
        {
            try
            {
                DeleteTemporaryVideo(temporaryVideoPath);
                DeleteTemporaryVideoDirectory(temporaryDirectory);
            }
            catch
            {
                if (videoFrameBytes is not null) CryptographicOperations.ZeroMemory(videoFrameBytes);
                throw;
            }
        }
        ingestionTimings?.Record(IngestionStage.VideoProbe, stageStart);
        stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var thumbnailBytes = await CreateVideoThumbnailAsync(videoFrameBytes!);
        ingestionTimings?.Record(IngestionStage.Thumbnail, stageStart);
        try
        {
            var imageRecord = CreateVideoRecord(probeResult, sourceVideoBytes.Length, name, sourceFolder, sourcePath, sourceHash, mediaRoot);
            stageStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var encrypted = StoredMediaProcessor.EncryptImport(imageRecord, sourceVideoBytes.Span, thumbnailBytes, key);
            ingestionTimings?.Record(IngestionStage.Encrypt, stageStart);
            return new PreparedImport(imageRecord,
                ImmutableCollectionsMarshal.AsImmutableArray(encrypted.EncryptedMedia),
                ImmutableCollectionsMarshal.AsImmutableArray(encrypted.EncryptedThumbnail));
        }
        finally { CryptographicOperations.ZeroMemory(thumbnailBytes); }
    }

    private VideoTools RequiredVideoTools() =>
        videoTools is not null && videoTools.IsAvailable ? videoTools
            : throw new VideoToolUnavailableException(VideoTools.MissingMessage, LogEventGallery.PrepareVideoImport,
                new ContextualData().Add("Video.RequiredTools", "ffmpeg, ffprobe"));

    internal static string CreatePrivateTemporaryVideoDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), "gallery-" + Guid.NewGuid().ToString("N"));
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    internal static FileStream OpenPrivateTemporaryVideoFile(string path)
    {
        var fileStreamOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows())
            fileStreamOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(path, fileStreamOptions);
    }

    private static async Task WriteTemporaryVideoAsync(string path, ReadOnlyMemory<byte> videoBytes)
    {
        await using var fileStream = OpenPrivateTemporaryVideoFile(path);
        await fileStream.WriteAsync(videoBytes);
    }

    private static void DeleteTemporaryVideoDirectory(string path)
    {
        try { Directory.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"The temporary decrypted video directory could not be deleted from '{path}'. Remove it manually.", exception);
        }
    }

    private static void DeleteTemporaryVideo(string path)
    {
        try { File.Delete(path); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"The temporary decrypted video could not be deleted from '{path}'. Remove it manually.", exception);
        }
    }

    private static async Task<byte[]> CreateVideoThumbnailAsync(byte[] frameBytes)
    {
        try
        {
            using var image = Image.Load(frameBytes);
            return await CreateThumbnailAsync(image);
        }
        finally { CryptographicOperations.ZeroMemory(frameBytes); }
    }

    private static ImageRecord CreateVideoRecord(VideoTools.ProbeResult probeResult, int contentLength,
        string name, string sourceFolder, string sourcePath, string sourceHash, string mediaRoot)
    {
        var metadata = JsonSerializer.Serialize(new VideoMetadataPayload(
            probeResult.Tags.Select(tag => new MetadataText(tag.Key, tag.Value))), IngestionJson.Default.VideoMetadataPayload);
        var imageRecord = new ImageRecord
        {
            Name = Path.GetFileNameWithoutExtension(name),
            OriginalName = Path.GetFileName(name),
            SourceFolder = sourceFolder,
            SourcePath = sourcePath,
            Width = probeResult.Width, Height = probeResult.Height,
            OriginalBytes = contentLength,
            Sha256 = sourceHash,
            ContentSha256 = sourceHash,
            Metadata = metadata,
            MediaType = "video",
            ContentType = "video/mp4",
            DurationSeconds = probeResult.DurationSeconds,
            Generation = ComfyMetadata.Extract(metadata),
            MetadataVersion = ComfyMetadata.Version
        };
        imageRecord = imageRecord with
        {
            StoredPath = Path.Combine(mediaRoot, ImagesStorageDirectoryName, imageRecord.Id[..2], imageRecord.Id[2..4], imageRecord.Id + StoredMediaProcessor.EncryptedMp4Extension)
        };
        return imageRecord;
    }

    private static async Task<byte[]> CreateThumbnailAsync(Image image)
    {
        using var thumbnail = image.Clone(context => context.Resize(new ResizeOptions
        {
            Size = new Size(ThumbnailMaxDimensionPixels, ThumbnailMaxDimensionPixels), Mode = ResizeMode.Max
        }));
        thumbnail.Metadata.ExifProfile = null;
        thumbnail.Metadata.IccProfile = null;
        thumbnail.Metadata.XmpProfile = null;
        thumbnail.Metadata.GetPngMetadata().TextData.Clear();
        using var memoryStream = new MemoryStream();
        await thumbnail.SaveAsPngAsync(memoryStream, new PngEncoder
        {
            SkipMetadata = true, CompressionLevel = PngCompressionLevel.Level1
        });
        var thumbnailBytes = memoryStream.ToArray();
        CryptographicOperations.ZeroMemory(memoryStream.GetBuffer());
        return thumbnailBytes;
    }
}
