using System.IO.Compression;
using System.Security.Cryptography;
using Gallery.Core.Features.Media.Export.Composers.Formatters;
using Gallery.Core.Features.Media.Export.Composers.Processors;
using Gallery.Core.Models;

namespace Gallery.Core.Features.Media.Export.Composers;

internal static class ExportComposer
{
    internal const long MaxZipBytes = 1024L * 1024 * 1024;
    public static async Task<ExportFile> ComposeZipAsync(IAsyncEnumerable<ExportFile> files)
        => await BuildZipAsync(files);

    private static async Task<ExportFile> BuildZipAsync(IAsyncEnumerable<ExportFile> files)
    {
        using var memoryStream = new MemoryStream();
        try
        {
            await WriteZipEntriesAsync(memoryStream, files);
            return new($"gallery-export-{DateTime.Now:yyyyMMdd-HHmmss}.zip", "application/zip",
                memoryStream.GetBuffer().AsSpan(0, checked((int)memoryStream.Length)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(memoryStream.GetBuffer());
        }
    }

    private static async Task WriteZipEntriesAsync(MemoryStream memoryStream, IAsyncEnumerable<ExportFile> files)
    {
        var usedEntryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var nextSuffixByFileName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        long centralDirectoryBytes = 0;
        using var zipArchive = new ZipArchive(memoryStream, ZipArchiveMode.Create, leaveOpen: true);
        await foreach (var exportFile in files)
        {
            var contentBytes = exportFile.CopyContentBytes();
            try
            {
                var entryName = UniqueName(exportFile.FileName, usedEntryNames, nextSuffixByFileName);
                var centralEntryBytes = RequireAvailableArchiveCapacity(memoryStream.Length, contentBytes.Length,
                    entryName, centralDirectoryBytes);
                await WriteUncompressedEntryAsync(zipArchive, entryName, contentBytes);
                centralDirectoryBytes += centralEntryBytes;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(contentBytes);
                exportFile.ClearContent();
            }
        }
    }

    private static async Task WriteUncompressedEntryAsync(ZipArchive zipArchive, string entryName, byte[] contentBytes)
    {
        // Media is already compressed; storing avoids a slow, pointless deflate pass.
        var zipArchiveEntry = zipArchive.CreateEntry(entryName, CompressionLevel.NoCompression);
        await using var stream = zipArchiveEntry.Open();
        await stream.WriteAsync(contentBytes);
    }

    private static long RequireAvailableArchiveCapacity(long archiveBytes, int contentBytes, string entryName,
        long centralDirectoryBytes)
    {
        var nameBytes = System.Text.Encoding.UTF8.GetByteCount(entryName);
        var localHeaderBytes = 30L + nameBytes;
        var centralEntryBytes = 46L + nameBytes;
        if (archiveBytes + contentBytes + localHeaderBytes + centralDirectoryBytes + centralEntryBytes + 22 > MaxZipBytes)
            throw new InvalidOperationException("The selection is larger than the 1 GiB export limit. Export fewer items.");
        return centralEntryBytes;
    }

    public static ExportFile? ComposeWorkflow(ImageRecord imageRecord, string? workflow)
        => workflow is null ? null : ComposeWorkflowDocument(imageRecord.Name, workflow);

    private static ExportFile ComposeWorkflowDocument(string name, string workflow)
        => new(SafeFileName(name) + ".workflow.json", "application/json", System.Text.Encoding.UTF8.GetBytes(workflow));

    public static ExportFile Export(ImageRecord imageRecord, byte[] sourceMediaBytes) => ComposeCleanedMedia(imageRecord, sourceMediaBytes);

    private static ExportFile ComposeCleanedMedia(ImageRecord imageRecord, byte[] sourceMediaBytes)
    {
        var content = ExportMediaCleaner.Clean(imageRecord.ContentType, sourceMediaBytes);
        try
        {
            return new(ExportMediaNameFormatter.Format(imageRecord.Name, imageRecord.ContentType),
                imageRecord.ContentType, content);
        }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    public static string SafeFileName(string name) => ExportMediaNameFormatter.SafeFileName(name);

    private static string UniqueName(string fileName, HashSet<string> usedEntryNames, Dictionary<string, int> nextSuffixByFileName)
    {
        if (usedEntryNames.Add(fileName)) return fileName;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var suffix = nextSuffixByFileName.TryGetValue(fileName, out var nextSuffix) ? nextSuffix : 2;
        while (true)
        {
            var candidate = $"{stem} ({suffix}){extension}";
            nextSuffixByFileName[fileName] = ++suffix;
            if (usedEntryNames.Add(candidate)) return candidate;
        }
    }
}
