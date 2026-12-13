using System.Data.Common;
using System.Text.Json;
using Gallery.Core.Features.Tags;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence.Turso;

internal sealed partial class TursoGalleryStore
{
    public Task<VisionAnalysis?> ReadVisionAnalysisAsync(string imageId, byte[] key) => ExecuteAsync(key, async dbConnection =>
    {
        var visionAnalysisJson = (string?)await ScalarAsync(dbConnection, "SELECT payload FROM vision_analysis WHERE image_id=$id", null, ("$id", imageId));
        return visionAnalysisJson is null ? null : JsonSerializer.Deserialize(visionAnalysisJson, StorageJson.Default.VisionAnalysis);
    });

    public Task CommitVisionApprovalAsync(ImageRecord imageRecord, TagCatalog tagCatalog, VisionAnalysis? visionAnalysis,
        VisionCheckpoint? visionCheckpoint, byte[] key) =>
        ExecuteAsync(key, dbConnection => CommitVisionApprovalAsync(dbConnection, imageRecord, tagCatalog, visionAnalysis, visionCheckpoint));

    private static async Task CommitVisionApprovalAsync(DbConnection dbConnection, ImageRecord imageRecord,
        TagCatalog tagCatalog, VisionAnalysis? visionAnalysis, VisionCheckpoint? visionCheckpoint)
    {
        using var dbTransaction = dbConnection.BeginTransaction();
        await WriteRecordAsync(dbConnection, dbTransaction, imageRecord, RecordWriteMode.Update);
        await UpsertSettingAsync(dbConnection, dbTransaction, TagCatalog.SettingId, tagCatalog);
        if (visionAnalysis is not null)
            await UpsertVisionAnalysisAsync(dbConnection, dbTransaction, imageRecord.Id, visionAnalysis);
        if (visionCheckpoint is not null)
            await UpsertSettingAsync(dbConnection, dbTransaction, VisionCheckpoint.SettingId, visionCheckpoint);
        dbTransaction.Commit();
    }

    private static async Task UpsertVisionAnalysisAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        string imageId, VisionAnalysis visionAnalysis)
    {
        await NonQueryAsync(dbConnection, "INSERT INTO vision_analysis(image_id,payload) VALUES($id,$payload) ON CONFLICT(image_id) DO UPDATE SET payload=excluded.payload", dbTransaction,
            ("$id", imageId), ("$payload", JsonSerializer.Serialize(visionAnalysis, StorageJson.Default.VisionAnalysis)));
    }
}
