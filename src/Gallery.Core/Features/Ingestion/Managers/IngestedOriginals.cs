using System.Data.Common;
using System.Security.Cryptography;
using Gallery.Core.Exceptions;
using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;
using SixLabors.ImageSharp;

namespace Gallery.Core.Features.Ingestion.Managers;

internal static class IngestedOriginals
{
    internal static IngestedOriginal Scan(ImageRecord imageRecord) =>
        new(imageRecord.Id, imageRecord.OriginalName, imageRecord.SourcePath, imageRecord.OriginalBytes, ReadStatus(imageRecord))
        { OriginalDeletion = imageRecord.OriginalDeletion };

    internal static async Task<OriginalDeletionResult> DeleteAsync(IGalleryStore galleryStore, MediaImporter mediaImporter,
        IngestedOriginal ingestedOriginal, byte[] key, CancellationToken cancellationToken)
    {
        await galleryStore.Gate.WaitAsync(cancellationToken);
        OriginalSourceDeletionRecorder? originalSourceDeletionRecorder = null;
        try
        {
            var imageRecord = await galleryStore.TryReadRecordAsync(ingestedOriginal.Id, key);
            if (imageRecord is null) return new(ingestedOriginal, "The gallery item is no longer available.");
            if (imageRecord.SourcePath != ingestedOriginal.SourcePath || imageRecord.OriginalBytes != ingestedOriginal.Bytes)
                return new(ingestedOriginal, "The recorded source changed. Scan originals again.");

            var status = ReadStatus(imageRecord);
            if (status != IngestedOriginalStatus.Found)
                return new(ingestedOriginal with { Status = status, OriginalDeletion = imageRecord.OriginalDeletion }, StatusError(status));

            await mediaImporter.VerifyImportedAsync(imageRecord.Id, key);
            cancellationToken.ThrowIfCancellationRequested();
            originalSourceDeletionRecorder = new(galleryStore, imageRecord, OriginalSourceDeletionMethod.OriginalsCleanup, key);
            await originalSourceDeletionRecorder.DeletePathAsync();
            return new(ingestedOriginal with { Status = IngestedOriginalStatus.Deleted, OriginalDeletion = originalSourceDeletionRecorder.State }, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or GalleryException or CryptographicException or UnknownImageFormatException or InvalidImageContentException
            or CatalogStorageException or DbException or AggregateException)
        {
            return new(originalSourceDeletionRecorder is null ? ingestedOriginal : ingestedOriginal with
            {
                Status = originalSourceDeletionRecorder.SourceWasDeleted ? IngestedOriginalStatus.Deleted : ingestedOriginal.Status,
                OriginalDeletion = originalSourceDeletionRecorder.State
            }, exception.Message);
        }
        finally { galleryStore.Gate.Release(); }
    }

    private static IngestedOriginalStatus ReadStatus(ImageRecord imageRecord)
    {
        if (!Path.IsPathFullyQualified(imageRecord.SourcePath)) return IngestedOriginalStatus.NoRecordedPath;
        if (imageRecord.Sha256.Length == 0 || imageRecord.Sha256 != imageRecord.ContentSha256)
            return IngestedOriginalStatus.NoExactGalleryCopy;

        try
        {
            var fileInfo = new FileInfo(imageRecord.SourcePath);
            var attributes = fileInfo.Attributes;
            if (attributes == (FileAttributes)(-1)) return AbsentStatus(imageRecord);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return IngestedOriginalStatus.Unavailable;
            return fileInfo.Length == imageRecord.OriginalBytes
                ? IngestedOriginalStatus.Found : IngestedOriginalStatus.SizeChanged;
        }
        catch (FileNotFoundException) { return AbsentStatus(imageRecord); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return IngestedOriginalStatus.Unavailable;
        }
    }

    private static IngestedOriginalStatus AbsentStatus(ImageRecord imageRecord) =>
        imageRecord.OriginalDeletion?.DeletedAt is null ? IngestedOriginalStatus.Missing : IngestedOriginalStatus.Deleted;

    private static string StatusError(IngestedOriginalStatus status) => status switch
    {
        IngestedOriginalStatus.Missing => "The original is no longer at its recorded location.",
        IngestedOriginalStatus.Deleted => "The original was already deleted by the gallery.",
        IngestedOriginalStatus.Unavailable => "The original is unavailable at its recorded location.",
        IngestedOriginalStatus.NoRecordedPath => "The gallery has no recorded source path.",
        IngestedOriginalStatus.SizeChanged => "The original file size has changed.",
        IngestedOriginalStatus.NoExactGalleryCopy => "The gallery has no byte-for-byte copy of the original.",
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };
}
