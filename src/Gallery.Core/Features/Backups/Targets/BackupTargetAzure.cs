using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Gallery.Core.Features.Backups.Targets.Validators;

namespace Gallery.Core.Features.Backups.Targets;

internal sealed class BackupTargetAzure : IBackupTarget
{
    private readonly BlobContainerClient blobContainerClient;
    private readonly string prefix;

    internal BackupTargetAzure(string connectionString, string containerName, string prefix, HttpClient? httpClient = null)
    {
        blobContainerClient = CreateClient(connectionString, httpClient).GetBlobContainerClient(containerName);
        this.prefix = prefix;
    }

    internal BackupTargetAzure(string sasUrl, string prefix = "", HttpClient? httpClient = null)
    {
        blobContainerClient = new BlobContainerClient(ParseContainerSasUrl(sasUrl), CreateOptions(httpClient));
        this.prefix = prefix;
    }

    internal static string NormalizePrefix(string prefix)
    {
        prefix = prefix.Trim().Trim('/');
        if (prefix.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(part => part is "." or ".."))
            throw new InvalidOperationException("Azure backup prefixes cannot contain '.' or '..' path segments.");
        return prefix;
    }

    internal static void ValidateDestination(StoredBackupSettings storedBackupSettings) => _ = CreateClient(storedBackupSettings.AzureConnectionString);

    private static BlobClientOptions CreateOptions(HttpClient? httpClient)
    {
        var blobClientOptions = new BlobClientOptions();
        if (httpClient is not null) blobClientOptions.Transport = new HttpClientTransport(httpClient);
        return blobClientOptions;
    }

    private static BlobServiceClient CreateClient(string connectionString, HttpClient? httpClient = null)
    {
        try { return new BlobServiceClient(connectionString, CreateOptions(httpClient)); }
        catch (FormatException formatException)
        {
            throw new InvalidOperationException("The Azure Storage connection string is invalid.", formatException);
        }
    }

    public void ValidateArchiveName(string name) => BackupArchiveNameValidator.Validate(name);

    private string BlobName(string name)
    {
        ValidateArchiveName(name);
        return prefix.Length == 0 ? name : $"{prefix}/{name}";
    }
    private BlobClient Blob(string name) => blobContainerClient.GetBlobClient(BlobName(name));

    public async Task<IReadOnlyList<string>> ListAsync()
    {
        var topLevelArchiveNames = await ReadTopLevelArchiveNamesAsync();
        return OrderArchiveNames(topLevelArchiveNames);
    }

    private async Task<List<string>> ReadTopLevelArchiveNamesAsync()
    {
        var topLevelArchiveNames = new List<string>();
        var blobPrefix = prefix.Length == 0 ? "" : prefix + "/";
        await foreach (var blob in blobContainerClient.GetBlobsAsync(prefix: blobPrefix))
        {
            var name = blob.Name[blobPrefix.Length..];
            if (IsTopLevelArchiveName(name)) topLevelArchiveNames.Add(name);
        }
        return topLevelArchiveNames;
    }

    private static bool IsTopLevelArchiveName(string name) =>
        !name.Contains('/') && name.EndsWith(".zip", StringComparison.Ordinal)
        && BackupArchiveNameValidator.IsValid(name);

    private static string[] OrderArchiveNames(IEnumerable<string> archiveNames) =>
        archiveNames.OrderDescending(StringComparer.Ordinal).ToArray();

    public async Task<bool> ExistsAsync(string name) =>
        (await Blob(name).ExistsAsync()).Value;

    public async Task DownloadAsync(string name, string destinationPath) =>
        await Blob(name).DownloadToAsync(destinationPath);

    public async Task UploadAsync(string name, string sourcePath) =>
        await Blob(name).UploadAsync(sourcePath, overwrite: false);
    private static Uri ParseContainerSasUrl(string sasUrl)
    {
        if (!Uri.TryCreate(sasUrl.Trim(), UriKind.Absolute, out var uri)
            || !IsValidSasUri(uri))
            throw new InvalidOperationException("Enter an HTTPS Azure Blob container SAS URL.");
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 1)
            throw new InvalidOperationException("The SAS URL must address a container, not a storage account or an individual blob.");
        var queryValuesByParameterName = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .GroupBy(queryParts => Uri.UnescapeDataString(queryParts[0].Replace('+', ' ')), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(queryParameterEntries => queryParameterEntries.Key,
                queryParameterEntries => string.Join(',', queryParameterEntries.Select(queryParts => queryParts.Length == 2
                    ? Uri.UnescapeDataString(queryParts[1].Replace('+', ' ')) : "")), StringComparer.OrdinalIgnoreCase);
        if (!IsContainerSasWithReadAndListPermissions(queryValuesByParameterName))
            throw new InvalidOperationException("Use a container-level SAS URL with read and list permissions.");
        return uri;
    }

    private static bool IsValidSasUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;

    private static bool IsContainerSasWithReadAndListPermissions(
        IReadOnlyDictionary<string, string> queryValuesByParameterName) =>
        queryValuesByParameterName.TryGetValue("sr", out var resource) && resource == "c"
        && queryValuesByParameterName.TryGetValue("sig", out var signature) && !string.IsNullOrWhiteSpace(signature)
        && queryValuesByParameterName.TryGetValue("sp", out var permissions)
        && permissions.Contains('r') && permissions.Contains('l');
}
