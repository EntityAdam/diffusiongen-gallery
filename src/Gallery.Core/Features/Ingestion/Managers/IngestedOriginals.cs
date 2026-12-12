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
    internal static IngestedOriginal Scan(ImageRecord record) =>
        new(record.Id, record.OriginalName, record.SourcePath, record.OriginalBytes, ReadStatus(record))
        { OriginalDeletion = record.OriginalDeletion };

    internal static async Task<OriginalDeletionResult> DeleteAsync(IGalleryStore store, MediaImporter importer,
        IngestedOriginal selected, byte[] key, CancellationToken cancellationToken)
    {
        await store.Gate.WaitAsync(cancellationToken);
        OriginalSourceDeletionRecorder? originalSourceDeletionRecorder = null;
        try
        {
            var record = await store.TryReadRecordAsync(selected.Id, key);
            if (record is null) return new(selected, "The gallery item is no longer available.");
            if (record.SourcePath != selected.SourcePath || record.OriginalBytes != selected.Bytes)
                return new(selected, "The recorded source changed. Scan originals again.");

            var status = ReadStatus(record);
            if (status != IngestedOriginalStatus.Found)
                return new(selected with { Status = status, OriginalDeletion = record.OriginalDeletion }, StatusError(status));

            await importer.VerifyImportedAsync(record.Id, key);
            cancellationToken.ThrowIfCancellationRequested();
            originalSourceDeletionRecorder = new(store, record, OriginalSourceDeletionMethod.OriginalsCleanup, key);
            await originalSourceDeletionRecorder.DeletePathAsync();
            return new(selected with { Status = IngestedOriginalStatus.Deleted, OriginalDeletion = originalSourceDeletionRecorder.State }, null);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
            or GalleryException or CryptographicException or UnknownImageFormatException or InvalidImageContentException
            or CatalogStorageException or DbException or AggregateException)
        {
            return new(originalSourceDeletionRecorder is null ? selected : selected with
            {
                Status = originalSourceDeletionRecorder.SourceWasDeleted ? IngestedOriginalStatus.Deleted : selected.Status,
                OriginalDeletion = originalSourceDeletionRecorder.State
            }, exception.Message);
        }
        finally { store.Gate.Release(); }
    }

    private static IngestedOriginalStatus ReadStatus(ImageRecord record)
    {
        if (!Path.IsPathFullyQualified(record.SourcePath)) return IngestedOriginalStatus.NoRecordedPath;
        if (record.Sha256.Length == 0 || record.Sha256 != record.ContentSha256)
            return IngestedOriginalStatus.NoExactGalleryCopy;

        try
        {
            var file = new FileInfo(record.SourcePath);
            var attributes = file.Attributes;
            if (attributes == (FileAttributes)(-1)) return AbsentStatus(record);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return IngestedOriginalStatus.Unavailable;
            return file.Length == record.OriginalBytes
                ? IngestedOriginalStatus.Found : IngestedOriginalStatus.SizeChanged;
        }
        catch (FileNotFoundException) { return AbsentStatus(record); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return IngestedOriginalStatus.Unavailable;
        }
    }

    private static IngestedOriginalStatus AbsentStatus(ImageRecord record) =>
        record.OriginalDeletion?.DeletedAt is null ? IngestedOriginalStatus.Missing : IngestedOriginalStatus.Deleted;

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
