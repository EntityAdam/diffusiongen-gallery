using Gallery.Core.Features.Backups.Targets;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Services;


namespace Gallery.Core.Features.Backups;

internal sealed class GalleryRestore(VaultLocationCoordinator vaultLocationCoordinator, HttpClient? httpClient) : IGalleryRestore
{
    private const string LocalSourceType = "local";
    private const string AzureSourceType = "azure";

    public Task<IReadOnlyList<string>> ListRestoreBackupsAsync(
        string sourceType, string localDirectory, string azureContainer, string azurePrefix, string connectionString) =>
        CreateRestoreTarget(sourceType, localDirectory, azureContainer, azurePrefix, connectionString).ListAsync();

    public Task<IReadOnlyList<string>> ListRestoreBackupsFromSasAsync(string sasUrl, string azurePrefix = "") =>
        CreateSasRestoreTarget(sasUrl, azurePrefix).ListAsync();

    private IBackupTarget CreateSasRestoreTarget(string sasUrl, string azurePrefix) =>
        new BackupTargetAzure(sasUrl, BackupTargetAzure.NormalizePrefix(azurePrefix), httpClient);

    private IBackupTarget CreateRestoreTarget(
        string sourceType, string localDirectory, string azureContainer, string azurePrefix, string connectionString)
    {
        if (sourceType == LocalSourceType)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(localDirectory);
            return new BackupTargetLocal(Path.GetFullPath(localDirectory.Trim()));
        }
        if (sourceType == AzureSourceType)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(azureContainer);
            ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
            return new BackupTargetAzure(connectionString.Trim(), azureContainer.Trim(), BackupTargetAzure.NormalizePrefix(azurePrefix), httpClient);
        }
        throw new InvalidOperationException("Choose a local/SMB folder or Azure Blob Storage.");
    }

    public async Task RestoreVaultAsync(
        string sourceType, string localDirectory, string azureContainer, string azurePrefix,
        string connectionString, string latestBackupName, string destinationDirectory,
        string credential, bool useRecoveryPhrase = false, string? name = null)
    {
        var backupTarget = CreateRestoreTarget(sourceType, localDirectory, azureContainer, azurePrefix, connectionString);
        await vaultLocationCoordinator.RestoreVaultFromTargetAsync(backupTarget, latestBackupName, destinationDirectory, credential,
            useRecoveryPhrase ? VaultCredentialKind.RecoveryPhrase : VaultCredentialKind.Passphrase,
            name, sourceType == LocalSourceType ? localDirectory : null);
    }

    public Task RestoreGalleryFromSasAsync(
        string sasUrl, string latestBackupName, string destinationDirectory,
        string credential, bool useRecoveryPhrase = false, string? name = null, string azurePrefix = "") =>
        vaultLocationCoordinator.RestoreVaultFromTargetAsync(CreateSasRestoreTarget(sasUrl, azurePrefix), latestBackupName, destinationDirectory,
            credential, useRecoveryPhrase ? VaultCredentialKind.RecoveryPhrase : VaultCredentialKind.Passphrase, name, sourceDirectory: null);
}
