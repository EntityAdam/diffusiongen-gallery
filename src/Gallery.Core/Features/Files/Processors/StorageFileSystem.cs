namespace Gallery.Core.Features.Files.Processors;

internal static class StorageFileSystem
{
    internal static bool PathEquals(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static bool IsPathWithin(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative == "." || (!Path.IsPathRooted(relative)
            && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    internal static string ResolveDirectoryLinks(string directory)
    {
        var inputDirectoryInfo = new DirectoryInfo(directory);
        if (inputDirectoryInfo.Parent is not { } parent) return inputDirectoryInfo.FullName;
        var path = Path.Combine(ResolveDirectoryLinks(parent.FullName), inputDirectoryInfo.Name);
        var info = new DirectoryInfo(path);
        var fileSystemInfo = info.LinkTarget is null ? null : info.ResolveLinkTarget(returnFinalTarget: true);
        return fileSystemInfo is null ? path : ResolveDirectoryLinks(fileSystemInfo.FullName);
    }

    internal static long? FileLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new IOException($"Could not read file length for '{path}'.", exception);
        }
    }
}
