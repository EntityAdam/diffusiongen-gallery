using System.Security.Cryptography;

namespace Gallery.Core.Features.Files.Processors;

internal static class FileSha256
{
    public static async Task<string> ComputeAsync(string path)
    {
        await using var fileStream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(fileStream)).ToLowerInvariant();
    }
}
