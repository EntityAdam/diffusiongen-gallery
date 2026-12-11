using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Models;
using Gallery.Core.Services;
using Gallery.Web.Composition;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace Gallery.Tests;

[Trait("Category", "acceptance")]
public sealed class VaultManagementTests
{
    [Fact]
    public async Task Selection_RemembersLastUsedGallery_AndLockReleasesCheckout()
    {
        using var fixture = new TestVault();
        var services = new ServiceCollection();
        GalleryServiceRegistration.Register(services, fixture.Configuration, fixture.Root);
        using var provider = services.BuildServiceProvider();
        using var firstScope = provider.CreateScope();
        using var secondScope = provider.CreateScope();
        var first = firstScope.ServiceProvider.GetRequiredService<IGalleryVault>();
        var second = secondScope.ServiceProvider.GetRequiredService<IGalleryVault>();
        await first.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase, "First vault");
        Assert.Equal("First vault", first.VaultName);
        await Assert.ThrowsAsync<IOException>(() => second.OpenExistingVaultAsync(fixture.Root));
        first.Panic();
        await second.UnlockWithPassphraseAsync(TestVault.Passphrase);
        await first.CloseVaultAsync();
        await second.OpenExistingVaultAsync(fixture.Root);
        await second.UnlockWithPassphraseAsync(TestVault.Passphrase);
        await second.RenameVaultAsync("Renamed vault");
        var otherRoot = Path.Combine(fixture.Root, "second-vault");
        await second.SelectNewVaultAsync(otherRoot);
        Assert.False(second.IsUnlocked);
        Assert.False(second.VaultExists);
        await second.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase, "Second vault");
        await first.OpenExistingVaultAsync(fixture.Root);
        await first.UnlockWithPassphraseAsync(TestVault.Passphrase);
        Assert.Equal("Renamed vault", first.VaultName);
        await first.CloseVaultAsync();
        await second.UnlockWithPassphraseAsync(TestVault.Passphrase);
        using var nextScope = provider.CreateScope();
        var next = nextScope.ServiceProvider.GetRequiredService<IGalleryVault>();
        Assert.Equal(otherRoot, next.VaultRoot);
        Assert.Equal("Second vault", next.VaultName);
    }

    [Fact]
    public async Task Close_WaitsForOutstandingKeyLeases_BeforeReleasingCheckout()
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        using var lease = fixture.Session.AcquireUnlockedSession().Borrow();
        var closing = fixture.Scope.Vault.CloseVaultAsync();
        Assert.False(closing.IsCompleted);
        Assert.Throws<IOException>(() => VaultCheckout.Acquire(fixture.Root));
        lease.Dispose();
        await closing;
        using var checkout = VaultCheckout.Acquire(fixture.Root);
        Assert.False(fixture.Scope.Vault.IsUnlocked);
    }

    [Fact]
    public async Task Lock_WaitsForOutstandingKeyLeases_BeforeReleasingCheckout()
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        using var lease = fixture.Session.AcquireUnlockedSession().Borrow();
        fixture.Scope.Vault.LockVault();
        Assert.Throws<IOException>(() => VaultCheckout.Acquire(fixture.Root));
        lease.Dispose();
        using var checkout = await WaitForCheckoutReleaseAsync(fixture.Root);
        Assert.False(fixture.Scope.Vault.IsUnlocked);
    }

    [Fact]
    public async Task Unlock_WhenLockArrivesBeforeAdmissionCompletes_ThenDoesNotReactivateTheVault()
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        var lifetime = (GalleryLifetime)typeof(GalleryScope)
            .GetField("galleryLifetime", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Scope)!;

        await lifetime.Gate.WaitAsync();
        Task unlocking;
        try
        {
            unlocking = fixture.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
            Assert.False(unlocking.IsCompleted);
            fixture.Scope.Vault.LockVault();
        }
        finally { lifetime.Gate.Release(); }

        await Assert.ThrowsAsync<InvalidOperationException>(() => unlocking);
        Assert.False(fixture.Scope.Vault.IsUnlocked);
        using var releasedCheckout = await WaitForCheckoutReleaseAsync(fixture.Root);
    }

    [Fact]
    public async Task Unlock_WhenHistoryCannotBeWritten_ThenDoesNotActivateTheVault()
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        await fixture.Scope.Vault.CloseVaultAsync();
        var historyPath = fixture.Root + "-state";
        var lifetime = (GalleryLifetime)typeof(GalleryScope)
            .GetField("galleryLifetime", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Scope)!;
        lifetime.InitializeHistory(new VaultHistory(historyPath));
        if (Directory.Exists(historyPath)) Directory.Delete(historyPath, recursive: true);
        await File.WriteAllTextAsync(historyPath, "not a directory");

        try
        {
            await Assert.ThrowsAsync<IOException>(
                () => fixture.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase));
            Assert.False(fixture.Scope.Vault.IsUnlocked);
        }
        finally
        {
            if (File.Exists(historyPath)) File.Delete(historyPath);
            await fixture.Scope.Vault.CloseVaultAsync();
        }
    }

    [Theory]
    [InlineData("http://account.blob.core.windows.net/container?sr=c&sp=rl&sig=x")]
    [InlineData("https://account.blob.core.windows.net/container/blob.zip?sr=c&sp=rl&sig=x")]
    [InlineData("https://account.blob.core.windows.net/container?sr=b&sp=rl&sig=x")]
    [InlineData("https://account.blob.core.windows.net/container?sr=c&sp=r&sig=x")]
    [InlineData("https://account.blob.core.windows.net/container?sr=c&sp=l&sig=x")]
    public async Task RestoreFromSas_RejectsNonContainerOrInsufficientSas(string sasUrl)
    {
        using var fixture = new TestVault();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => fixture.Scope.Restore.ListRestoreBackupsFromSasAsync(sasUrl));
        Assert.Contains("SAS", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Move_TransfersCatalogAndExternalMedia_ThenPurgeDestroysOnlyVaultData()
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase, "Travel vault");
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(32, 24)), "first.png", "folder");
        var second = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(24, 16)), "second.png", "folder");
        var destination = NewTemporaryDirectory();
        var external = NewTemporaryDirectory();
        Directory.CreateDirectory(external);
        try
        {
            await fixture.Scope.MediaMaintenance.MoveAsync(second.Id, external, "external");
            var externalPath = (await fixture.Scope.Catalog.ListAsync()).Single(record => record.Id == second.Id).StoredPath;
            var originalThumbnail = await fixture.Scope.Media.ThumbnailAsync(first.Id);
            await fixture.Scope.Vault.MoveVaultAsync(destination);
            Assert.False(fixture.Scope.Vault.IsUnlocked);
            Assert.False(File.Exists(Path.Combine(fixture.Root, "vault.json")));
            Assert.False(File.Exists(first.StoredPath));
            Assert.False(File.Exists(externalPath));
            await fixture.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
            Assert.Equal("Travel vault", fixture.Scope.Vault.VaultName);
            var moved = await fixture.Scope.Catalog.ListAsync();
            Assert.Equal(2, moved.Count);
            Assert.All(moved, record => Assert.StartsWith(destination, record.StoredPath));
            Assert.Equal(originalThumbnail, await fixture.Scope.Media.ThumbnailAsync(first.Id));
            await File.WriteAllTextAsync(Path.Combine(destination, "unrelated.txt"), "keep");
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Vault.PurgeVaultAsync("yes"));
            Assert.True(fixture.Scope.Vault.IsUnlocked);
            await fixture.Scope.Vault.PurgeVaultAsync("PURGE");
            Assert.False(fixture.Scope.Vault.VaultExists);
            Assert.False(File.Exists(Path.Combine(destination, "gallery.db")));
            Assert.All(moved, record => Assert.False(File.Exists(record.StoredPath)));
            Assert.True(File.Exists(Path.Combine(destination, "unrelated.txt")));
        }
        finally
        {
            await fixture.Scope.Vault.CloseVaultAsync();
            DeleteTemporaryDirectory(destination);
            DeleteTemporaryDirectory(external);
        }
    }

    [Fact]
    public async Task Move_PreservesSourceOrphanEncryptedFiles_NotOwnedByCatalog()
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase, "Travel vault");
        await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(32, 24)), "first.png", "folder");
        var destination = NewTemporaryDirectory();
        var orphanDirectory = Path.Combine(fixture.Root, "images", "orphan-shard");
        var orphanPath = Path.Combine(orphanDirectory, "orphan.dpng");
        Directory.CreateDirectory(orphanDirectory);
        await File.WriteAllBytesAsync(orphanPath, [1, 2, 3]);
        try
        {
            await fixture.Scope.Vault.MoveVaultAsync(destination);
            Assert.True(File.Exists(orphanPath));
            await fixture.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
            Assert.Single(await fixture.Scope.Catalog.ListAsync());
        }
        finally
        {
            await fixture.Scope.Vault.CloseVaultAsync();
            DeleteTemporaryDirectory(destination);
        }
    }

    [Fact]
    public async Task Purge_DeletesOrphanedEncryptedAndRemovalStagingFiles_ButRetainsUnrelatedFiles()
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase, "Travel vault");
        var images = Path.Combine(fixture.Root, "images", "orphan-shard");
        Directory.CreateDirectory(images);
        var orphanPath = Path.Combine(images, "orphan.dpng");
        var stagedPath = Path.Combine(images, "pending.dpng.removing-queued");
        var unrelatedPath = Path.Combine(images, "notes.txt");
        await File.WriteAllBytesAsync(orphanPath, [1, 2, 3]);
        await File.WriteAllBytesAsync(stagedPath, [4, 5, 6]);
        await File.WriteAllTextAsync(unrelatedPath, "keep");

        await fixture.Scope.Vault.PurgeVaultAsync("PURGE");

        Assert.False(File.Exists(orphanPath));
        Assert.False(File.Exists(stagedPath));
        Assert.Equal("keep", await File.ReadAllTextAsync(unrelatedPath));
    }

    [Fact]
    public async Task Move_RejectsNonemptyAndOverlappingDestinations_WithoutChangingSource()
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        var destination = NewTemporaryDirectory();
        Directory.CreateDirectory(destination);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(destination, "keep.txt"), "keep");
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Vault.MoveVaultAsync(destination));
            await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.Scope.Vault.MoveVaultAsync(Path.Combine(fixture.Root, "nested")));
            Assert.True(fixture.Scope.Vault.IsUnlocked);
            Assert.Equal(fixture.Root, fixture.Scope.Vault.VaultRoot);
        }
        finally { DeleteTemporaryDirectory(destination); }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Restore_RebuildsFullOrIncrementalChain_InANewDirectory(bool incremental, bool recovery)
    {
        using var fixture = new TestVault();
        var words = await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase, "Original vault");
        var first = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(32, 24)), "first.png", "folder");
        var backups = NewTemporaryDirectory();
        var destination = NewTemporaryDirectory();
        try
        {
            await fixture.Scope.Backup.SaveBackupOptionsAsync("local", backups, "", "", "");
            var full = await fixture.Scope.Backup.CreateFullBackupAsync();
            var latest = full;
            if (incremental)
            {
                await fixture.Scope.Records.UpdateAsync(first.Id, edit => edit with { Description = "Latest metadata" });
                latest = await fixture.Scope.Backup.CreateIncrementalBackupAsync();
                await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(24, 16)), "new.png", "folder");
                latest = await fixture.Scope.Backup.CreateIncrementalBackupAsync();
            }
            Assert.Contains(latest.BackupName, await fixture.Scope.Restore.ListRestoreBackupsAsync("local", backups, "", "", ""));
            await fixture.Scope.Restore.RestoreVaultAsync("local", backups, "", "", "", latest.BackupName, destination,
                recovery ? words : TestVault.Passphrase, recovery, "Restored vault");
            Assert.False(fixture.Scope.Vault.IsUnlocked);
            Assert.True(File.Exists(first.StoredPath));
            await fixture.Scope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
            Assert.Equal("Restored vault", fixture.Scope.Vault.VaultName);
            var restored = await fixture.Scope.Catalog.ListAsync();
            Assert.Equal(incremental ? 2 : 1, restored.Count);
            Assert.All(restored, record => Assert.StartsWith(destination, record.StoredPath));
            Assert.Equal(incremental ? "Latest metadata" : "", restored.Single(record => record.Id == first.Id).Description);
            Assert.StartsWith("data:image/png;base64,", await fixture.Scope.Media.ThumbnailAsync(first.Id));
            Assert.StartsWith("data:image/", await fixture.Scope.Media.PreviewAsync(first.Id));
            Assert.Null((await fixture.Scope.Backup.LoadBackupOptionsAsync()).LastBackupName);
        }
        finally
        {
            await fixture.Scope.Vault.CloseVaultAsync();
            DeleteTemporaryDirectory(destination);
            DeleteTemporaryDirectory(backups);
        }
    }

    [Theory]
    [InlineData("credentials")]
    [InlineData("missing-parent")]
    [InlineData("media")]
    [InlineData("database")]
    public async Task Restore_RejectsInvalidBackups_WithoutPublishingOrReplacingTheOpenVault(string failure)
    {
        using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(32, 24)), "first.png", "folder");
        var backups = NewTemporaryDirectory();
        var destination = NewTemporaryDirectory();
        try
        {
            await fixture.Scope.Backup.SaveBackupOptionsAsync("local", backups, "", "", "");
            var full = await fixture.Scope.Backup.CreateFullBackupAsync();
            var latest = full;
            if (failure == "missing-parent")
            {
                await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(24, 16)), "new.png", "folder");
                latest = await fixture.Scope.Backup.CreateIncrementalBackupAsync();
                File.Delete(Path.Combine(backups, full.BackupName));
            }

            if (failure is "media" or "database")
            {
                using var archive = ZipFile.Open(Path.Combine(backups, full.BackupName), ZipArchiveMode.Update);
                var entry = failure == "media" ? archive.Entries.First(e => e.FullName.StartsWith("media/")) : archive.GetEntry("gallery.db")!;
                var name = entry.FullName;
                entry.Delete();
                using var stream = archive.CreateEntry(name).Open();
                stream.Write([1, 2, 3]);
            }
            Func<Task> restore = () => fixture.Scope.Restore.RestoreVaultAsync("local", backups, "", "", "",
                latest.BackupName, destination, failure == "credentials" ? "incorrect credentials" : TestVault.Passphrase);
            switch (failure)
            {
                case "credentials":
                    await Assert.ThrowsAsync<AuthenticationTagMismatchException>(restore);
                    break;
                case "missing-parent":
                    await Assert.ThrowsAsync<FileNotFoundException>(restore);
                    break;
                case "media":
                    var corruptMedia = await Assert.ThrowsAsync<CryptographicException>(restore);
                    AsserterExceptionContract.AssertMessageContains(["media", "integrity"], corruptMedia.Message);
                    break;
                case "database":
                    var corruptDatabase = await Assert.ThrowsAsync<SqliteException>(restore);
                    Assert.Equal(26, corruptDatabase.SqliteErrorCode);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(failure));
            }
            Assert.Equal(fixture.Root, fixture.Scope.Vault.VaultRoot);
            Assert.True(fixture.Scope.Vault.IsUnlocked);
            Assert.False(File.Exists(Path.Combine(destination, "vault.json")));
            Assert.False(File.Exists(Path.Combine(destination, "gallery.db")));
            Assert.DoesNotContain(Directory.EnumerateDirectories(destination), path => path.Contains(".vault-stage-"));
        }
        finally
        {
            DeleteTemporaryDirectory(destination);
            DeleteTemporaryDirectory(backups);
        }
    }

    [Fact]
    public async Task Restore_FromAzure_ListsAndDownloadsArchivesUsingTheSpecifiedStorageAccount()
    {
        await using var fixture = new TestVault();
        await fixture.Scope.Vault.CreateVaultAsync(TestVault.Passphrase, TestVault.Passphrase);
        var image = await fixture.Scope.Ingestion.ImportAsync(new MemoryStream(GalleryTests.MakePng(32, 24)), "azure.png", "folder");
        var backups = NewTemporaryDirectory();
        var destination = NewTemporaryDirectory();
        try
        {
            await fixture.Scope.Backup.SaveBackupOptionsAsync("local", backups, "", "", "");
            var full = await fixture.Scope.Backup.CreateFullBackupAsync();
            var bytes = await File.ReadAllBytesAsync(Path.Combine(backups, full.BackupName));
            var handler = new AzureBackupHandler(full.BackupName, bytes);
            var restoreScope = GalleryScope.Create(Path.Combine(fixture.Root, "azure-client"),
                new GalleryRuntimeOptions { StateDirectory = Path.Combine(fixture.Root, "azure-client-state") }, new HttpClient(handler));
            await using var restoreCleanup = restoreScope.CloseOnDispose();
            var connection = $"DefaultEndpointsProtocol=http;AccountName=testaccount;AccountKey={Convert.ToBase64String(new byte[32])};BlobEndpoint={AzureBackupHandler.Endpoint}/testaccount";

            Assert.Contains(full.BackupName, await restoreScope.Restore.ListRestoreBackupsAsync("azure", "", "gallery-backups", "nightly", connection));
            var error = await Record.ExceptionAsync(() => restoreScope.Restore.RestoreVaultAsync("azure", "", "gallery-backups", "nightly", connection,
                full.BackupName, destination, TestVault.Passphrase));
            var observedRequests = handler.Requests.ToArray();
            Assert.True(error is null, $"Expected no restore exception; Actual: {error?.ToString() ?? "<none>"}. Requests: {JsonSerializer.Serialize(observedRequests)}.");
            Assert.True(observedRequests.Any(request => request.Method == "GET"
                && request.Path == "/testaccount/gallery-backups"
                && request.Component == "list"
                && request.Prefix == "nightly/"),
                $"Expected a GET listing for testaccount/gallery-backups with prefix nightly/; Actual: {JsonSerializer.Serialize(observedRequests)}.");
            Assert.True(observedRequests.Any(request => request.Method == "GET"
                && request.Path == $"/testaccount/gallery-backups/nightly/{full.BackupName}"
                && !string.IsNullOrEmpty(request.Version)
                && request.SignedForTestAccount),
                $"Expected a versioned GET download signed for testaccount for backup '{full.BackupName}'; Actual: {JsonSerializer.Serialize(observedRequests)}.");
            await restoreScope.Vault.UnlockWithPassphraseAsync(TestVault.Passphrase);
            Assert.Equal(image.Id, Assert.Single(await restoreScope.Catalog.ListAsync()).Id);
            Assert.StartsWith("data:image/", await restoreScope.Media.PreviewAsync(image.Id));
        }
        finally
        {
            DeleteTemporaryDirectory(destination);
            DeleteTemporaryDirectory(backups);
        }
    }

    [Fact]
    public async Task Checkout_IsExclusiveAcrossProcesses_AndReleasedOnExit()
    {
        var root = NewTemporaryDirectory();
        Directory.CreateDirectory(root);
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                ArgumentList = { Path.Combine(AppContext.BaseDirectory, "ProcessMediator", "Gallery.ProcessMediator.dll"), "checkout", root },
                RedirectStandardOutput = true,
                RedirectStandardInput = true,
                UseShellExecute = false
            })!;
            try
            {
                Assert.Equal("ready", await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15)));
                Assert.False(process.HasExited);
                Assert.Throws<IOException>(() => { using var conflicting = VaultCheckout.Acquire(root); });
                process.Kill();
                await process.WaitForExitAsync();
                using var released = await WaitForCheckoutReleaseAsync(root);
            }
            finally
            {
                if (!process.HasExited) { process.Kill(); await process.WaitForExitAsync(); }
            }
        }
        finally { DeleteTemporaryDirectory(root); }
    }

    private static string NewTemporaryDirectory() => Path.Combine(Path.GetTempPath(), "gallery-vault-tests-" + Guid.NewGuid().ToString("N"));
    private static async Task<VaultCheckout> WaitForCheckoutReleaseAsync(string root)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            try { return VaultCheckout.Acquire(root); }
            catch (IOException) when (DateTime.UtcNow < timeout) { await Task.Delay(25); }
        }
    }
    private static void DeleteTemporaryDirectory(string directory)
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
    private sealed record AzureRequest(string Method, string Path, string? Component, string? Prefix, string? Version, bool SignedForTestAccount);

    private sealed class AzureBackupHandler(string archiveName, byte[] archive) : HttpMessageHandler
    {
        // The IP endpoint gives the Azure SDK an account path. The handler services it in-process.
        internal const string Endpoint = "http://127.0.0.1:32123";
        internal ConcurrentQueue<AzureRequest> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var uri = request.RequestUri!;
            var path = Uri.UnescapeDataString(uri.AbsolutePath);
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            var authorization = request.Headers.Authorization;
            var signedForTestAccount = authorization?.Scheme == "SharedKey"
                && authorization.Parameter?.StartsWith("testaccount:", StringComparison.Ordinal) == true;
            var version = request.Headers.TryGetValues("x-ms-version", out var versions) ? versions.Single() : null;
            Requests.Enqueue(new(request.Method.Method, path, query["comp"], query["prefix"], version, signedForTestAccount));

            var listing = request.Method == HttpMethod.Get && path == "/testaccount/gallery-backups" && query["comp"] == "list";
            var download = path == $"/testaccount/gallery-backups/nightly/{archiveName}"
                && (request.Method == HttpMethod.Get || request.Method == HttpMethod.Head);
            if (uri.GetLeftPart(UriPartial.Authority) != Endpoint || (!listing && !download))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            var body = listing ? Encoding.UTF8.GetBytes($"""
                <?xml version="1.0" encoding="utf-8"?>
                <EnumerationResults ServiceEndpoint="{Endpoint}/testaccount/" ContainerName="gallery-backups">
                <Prefix>nightly/</Prefix><Blobs><Blob><Name>nightly/{archiveName}</Name>
                <Properties><Last-Modified>Mon, 12 Oct 2026 12:00:00 GMT</Last-Modified>
                <Etag>"test"</Etag><Content-Length>{archive.Length}</Content-Length>
                <Content-Type>application/octet-stream</Content-Type><BlobType>BlockBlob</BlobType>
                </Properties></Blob></Blobs><NextMarker /></EnumerationResults>
                """) : archive;
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(request.Method == HttpMethod.Head ? [] : body)
            };
            response.Content.Headers.ContentLength = body.Length;
            response.Content.Headers.ContentType = new(listing ? "application/xml" : "application/octet-stream");
            response.Content.Headers.LastModified = new DateTimeOffset(2026, 10, 12, 12, 0, 0, TimeSpan.Zero);
            response.Headers.ETag = new("\"test\"");
            response.Headers.Add("x-ms-blob-type", "BlockBlob");
            response.Headers.Add("x-ms-request-id", Guid.NewGuid().ToString("N"));
            return Task.FromResult(response);
        }
    }
}
