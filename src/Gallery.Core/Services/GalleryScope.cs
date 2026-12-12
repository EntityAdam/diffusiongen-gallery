using Gallery.Core.Features.Media.Removal.Managers;
using Gallery.Core.Features.Backups;
using Gallery.Core.Features.Browsing;
using Gallery.Core.Features.Collections;
using Gallery.Core.Features.Curation;
using Gallery.Core.Features.Duplicates;
using Gallery.Core.Features.Ingestion.Gateways;
using Gallery.Core.Features.Ingestion.Normalizers;
using Gallery.Core.Features.Ingestion.Workflows;
using Gallery.Core.Features.Media.Movement.Managers;
using Gallery.Core.Features.Media;
using Gallery.Core.Features.Settings;
using Gallery.Core.Features.Storage.DriveOperations;
using Gallery.Core.Features.Storage;
using Gallery.Core.Features.Tags.Managers;
using Gallery.Core.Features.Vaults.Session;
using Gallery.Core.Features.Vaults;
using Gallery.Core.Features.Vision.Endpoints;
using Gallery.Core.Features.Vision.Workflows;
using Gallery.Core.Infrastructure.Persistence;
using Gallery.Core.Models;

namespace Gallery.Core.Services;

/// <summary>Owns one vault session and its gallery capabilities. Dispose the scope to lock and release the vault.</summary>
public sealed class GalleryScope : IDisposable
{
    private readonly GalleryLifetime galleryLifetime;
    private readonly VaultSession vaultSession;
    private readonly VaultAccess vaultAccess;
    private readonly GalleryDriveQueue galleryDriveQueue;
    private readonly GalleryImportWorkflow galleryImportWorkflow;
    private readonly HttpClient? ownedHttpClient;

    public IGalleryBackup Backup { get; }
    public IGalleryCatalog Catalog { get; }
    public IGalleryCollections Collections { get; }
    public IGallerySettings Settings { get; }
    public IGalleryDriveOperations DriveOperations { get; }
    public IGalleryDuplicates Duplicates { get; }
    public IGalleryRecordEditor Records { get; }
    public IGalleryIngestion Ingestion { get; }
    public IGalleryVault Vault { get; }
    public IGalleryMedia Media { get; }
    public IGalleryMediaMaintenance MediaMaintenance { get; }
    public IGalleryRestore Restore { get; }
    public IGalleryStorage Storage { get; }
    public IGalleryTags Tags { get; }
    public IGalleryVision Vision { get; }

    internal GalleryScope(IGalleryStore galleryStore, VaultStore vaultStore, VaultSession vaultSession, VideoTools? videoTools = null,
        VisionManager? visionManager = null, IGalleryStoreFactory? galleryStoreFactory = null, HttpClient? httpClient = null)
        : this(galleryStore, vaultStore, vaultSession, videoTools, visionManager, galleryStoreFactory, httpClient, ownsHttpClient: false)
    {
    }

    private GalleryScope(IGalleryStore galleryStore, VaultStore vaultStore, VaultSession vaultSession, VideoTools? videoTools,
        VisionManager? visionManager, IGalleryStoreFactory? galleryStoreFactory, HttpClient? httpClient, bool ownsHttpClient)
    {
        galleryLifetime = new GalleryLifetime(galleryStore, vaultStore, galleryStoreFactory);
        this.vaultSession = vaultSession;
        ownedHttpClient = ownsHttpClient ? httpClient : null;
        var vaultSessionLockPolicy = new VaultSessionLockPolicy(galleryLifetime, vaultSession);
        vaultAccess = new VaultAccess(galleryLifetime, vaultSession, vaultSessionLockPolicy);
        galleryDriveQueue = new GalleryDriveQueue(galleryLifetime, vaultSession);
        galleryImportWorkflow = new GalleryImportWorkflow(galleryLifetime, vaultSession, videoTools);

        var mediaStorageIndex = new MediaStorageIndex(galleryLifetime, vaultSession, galleryDriveQueue);
        var tagCatalogManager = new TagCatalogManager(galleryLifetime, vaultSession);
        var galleryRecordEditor = new GalleryRecordEditor(galleryLifetime, vaultSession, tagCatalogManager);
        var collectionOrganizer = new CollectionOrganizer(galleryLifetime, vaultSession,
            new CollectionSplitter(galleryLifetime, vaultSession, galleryDriveQueue), new CollectionImporter(galleryLifetime, vaultSession));
        var vaultManager = new VaultManager(galleryLifetime, vaultSession);
        var vaultLocationCoordinator = new VaultLocationCoordinator(galleryLifetime, vaultSession, galleryDriveQueue, vaultSessionLockPolicy);

        Backup = new GalleryBackupWriter(galleryLifetime, vaultSession, httpClient);
        Catalog = new GalleryCatalogLoader(galleryLifetime, vaultSession, mediaStorageIndex, galleryDriveQueue);
        Collections = collectionOrganizer;
        Settings = new GallerySettings(galleryLifetime, vaultSession);
        DriveOperations = new GalleryDriveControls(galleryDriveQueue);
        Duplicates = new GalleryDuplicates(new DuplicateScanner(galleryLifetime, vaultSession), galleryRecordEditor);
        Records = galleryRecordEditor;
        Ingestion = galleryImportWorkflow;
        Vault = new GalleryVault(galleryLifetime, vaultSession, vaultAccess, vaultManager, vaultLocationCoordinator);
        Media = new GalleryMediaReader(galleryLifetime, vaultSession);
        MediaMaintenance = new GalleryMediaMaintenance(
            new RemovalManager(galleryLifetime, vaultSession, galleryDriveQueue.Start),
            new StoredMediaMover(galleryLifetime, vaultSession, galleryDriveQueue));
        Restore = new GalleryRestore(vaultLocationCoordinator, ownedHttpClient);
        Storage = mediaStorageIndex;
        Tags = tagCatalogManager;
        Vision = new GalleryVisionWorkflow(galleryLifetime, vaultSession, visionManager);
    }

    /// <summary>Creates an owned gallery scope and transfers ownership of the supplied HTTP client.</summary>
    public static GalleryScope Create(string vaultRoot, GalleryRuntimeOptions galleryRuntimeOptions, HttpClient ownedHttpClient)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(vaultRoot);
        ArgumentNullException.ThrowIfNull(galleryRuntimeOptions);
        ArgumentNullException.ThrowIfNull(ownedHttpClient);

        VaultSession? vaultSession = null;
        try
        {
            var vaultHistory = new VaultHistory(galleryRuntimeOptions.StateDirectory ?? GalleryPaths.DefaultApplicationDirectory);
            var videoTools = CreateVideoTools(galleryRuntimeOptions);
            var root = ResolveStartupRoot(vaultHistory, vaultRoot);
            var galleryStoreFactory = new GalleryStoreFactory(galleryRuntimeOptions.CatalogBackend);
            var store = galleryStoreFactory.Create(root);
            var vaultStore = new VaultStore(root);
            vaultSession = new VaultSession();
            var galleryScope = new GalleryScope(store, vaultStore, vaultSession, videoTools,
                new VisionManager(ownedHttpClient), galleryStoreFactory, ownedHttpClient, ownsHttpClient: true);
            galleryScope.galleryLifetime.InitializeHistory(vaultHistory);
            return galleryScope;
        }
        catch
        {
            vaultSession?.Dispose();
            ownedHttpClient.Dispose();
            throw;
        }
    }

    private static VideoTools CreateVideoTools(GalleryRuntimeOptions galleryRuntimeOptions)
    {
        var toolOptions = VideoToolsOptionsNormalizer.Normalize(
            galleryRuntimeOptions.FFmpegPath, galleryRuntimeOptions.ToolSearchPaths);
        return new VideoTools(toolOptions.ConfiguredPath, toolOptions.SearchPaths);
    }

    private static string ResolveStartupRoot(VaultHistory vaultHistory, string vaultRoot) =>
        vaultHistory.Read() ?? vaultRoot;

    public void Dispose()
    {
        if (!galleryLifetime.TryBeginDisposal()) return;
        galleryDriveQueue.Dispose();
        vaultSession.Dispose();
        _ = vaultAccess.ReleaseCheckoutAfterOperationsAsync();
        ownedHttpClient?.Dispose();
    }

    internal TimeSpan DriveRetryDelay
    {
        get => galleryDriveQueue.DriveRetryDelay;
        set => galleryDriveQueue.DriveRetryDelay = value;
    }

    internal Task<List<CatalogImportSource>> ReadImportSourcesAsync() => galleryImportWorkflow.ReadImportSourcesAsync();
    internal ValueTask<IAsyncDisposable> OpenCatalogOperationAsync() => galleryImportWorkflow.OpenCatalogOperationAsync();
}
