using Gallery.Core.Infrastructure.Persistence;
using System.Diagnostics;
using System.Text.Json;

namespace Gallery.Core.Features.Vaults;

internal sealed class VaultHistory(string directory)
{
    private static readonly object gate = new();
    private string GalleriesPath => Path.Combine(directory, "galleries.json");
    private string HistoryPath => Path.Combine(directory, "last-vault.json");

    public string? Read()
    {
        lock (gate)
        {
            if (!File.Exists(HistoryPath)) return null;
            try { return JsonSerializer.Deserialize(File.ReadAllText(HistoryPath), StorageJson.Default.String); }
            catch (JsonException jsonException)
            {
                Trace.TraceWarning("Ignoring malformed legacy gallery history ({0}).",
                    jsonException.GetType().FullName);
                return null;
            }
        }
    }

    public void Save(string root)
    {
        lock (gate)
        {
            WriteUpdatedGalleries(root);
            WriteHistoryAtomically(root);
        }
    }

    public bool Remember(string root)
    {
        lock (gate) return WriteUpdatedGalleries(root);
    }

    private bool WriteUpdatedGalleries(string root)
    {
        Directory.CreateDirectory(directory);
        var read = ReadRootsWithRewritePolicy();
        var roots = read.Roots;
        roots.RemoveAll(path => PathComparer.Equals(path, root));
        roots.Insert(0, root);
        if (!read.CanRewriteGalleries) return false;
        WriteAtomically(GalleriesPath, JsonSerializer.Serialize(roots, StorageJson.Default.ListString));
        return true;
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public IReadOnlyList<string> ReadGalleries()
    {
        lock (gate) return ReadRootsWithRewritePolicy().Roots;
    }

    private (List<string> Roots, bool CanRewriteGalleries) ReadRootsWithRewritePolicy()
    {
        List<string> roots;
        var canRewriteGalleries = true;
        try
        {
            roots = File.Exists(GalleriesPath)
                ? JsonSerializer.Deserialize(File.ReadAllText(GalleriesPath), StorageJson.Default.ListString) ?? []
                : [];
        }
        catch (JsonException jsonException)
        {
            canRewriteGalleries = PreserveMalformedGalleriesHistory(jsonException);
            roots = [];
        }
        // Preserve the previous single-gallery history when upgrading.
        var legacyGalleryRoot = Read();
        if (!string.IsNullOrWhiteSpace(legacyGalleryRoot) && !roots.Contains(legacyGalleryRoot, PathComparer))
            roots.Add(legacyGalleryRoot);
        return (roots.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(PathComparer).ToList(),
            canRewriteGalleries);
    }

    private bool PreserveMalformedGalleriesHistory(JsonException jsonException)
    {
        Trace.TraceWarning("Preserving malformed galleries history ({0}).", jsonException.GetType().FullName);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (!File.Exists(GalleriesPath)) return true;
                File.Move(GalleriesPath, CreateCorruptGalleriesPath(), overwrite: false);
                return true;
            }
            catch (IOException ioException)
            {
                Trace.TraceWarning("Could not preserve malformed galleries history ({0}).",
                    ioException.GetType().FullName);
            }
            catch (UnauthorizedAccessException unauthorizedAccessException)
            {
                Trace.TraceWarning("Could not preserve malformed galleries history ({0}).",
                    unauthorizedAccessException.GetType().FullName);
                return false;
            }
        }
        return false;
    }

    private string CreateCorruptGalleriesPath() =>
        Path.Combine(directory, $"galleries.json.corrupt.{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}.{Guid.NewGuid():N}.json");

    private void WriteHistoryAtomically(string root) =>
        WriteAtomically(HistoryPath, JsonSerializer.Serialize(root, StorageJson.Default.String));

    private static void WriteAtomically(string path, string content)
    {
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, content);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); }
    }
}
