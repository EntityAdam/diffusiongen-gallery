using Gallery.Core.Features.Tags;
using Gallery.Core.Models;
using Microsoft.Data.Sqlite;

using Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers.CommandFactories;

namespace Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers;

internal sealed partial class GalleryStore
{
    public async Task<VisionAnalysis?> ReadVisionAnalysisAsync(string id, byte[] key)
    {
        await using var sqliteConnection = await OpenAsync();
        using var command = GalleryStoreCommandFactory.CreateReadVisionAnalysis(sqliteConnection, id);
        return await command.ExecuteScalarAsync() is byte[] encodedVisionAnalysisBytes ? DecodeSetting<VisionAnalysis>(encodedVisionAnalysisBytes, $"vision-analysis:v1:{id}", key) : null;
    }

    public async Task CommitVisionApprovalAsync(ImageRecord imageRecord, TagCatalog tagCatalog, VisionAnalysis? visionAnalysis,
        VisionCheckpoint? visionCheckpoint, byte[] key)
    {
        await using var sqliteConnection = await OpenAsync();
        using var sqliteTransaction = sqliteConnection.BeginTransaction();
        await WriteUpdatedRecordAsync(sqliteConnection, sqliteTransaction, imageRecord, key, CancellationToken.None);
        await SaveCatalogSettingAsync(sqliteConnection, sqliteTransaction, TagCatalog.SettingId,
            EncodeSetting(tagCatalog, TagCatalog.SettingPurpose, key));
        if (visionAnalysis is not null)
            await SaveVisionAnalysisAsync(sqliteConnection, sqliteTransaction, imageRecord.Id,
                EncodeSetting(visionAnalysis, $"vision-analysis:v1:{imageRecord.Id}", key));
        if (visionCheckpoint is not null)
            await SaveCatalogSettingAsync(sqliteConnection, sqliteTransaction, VisionCheckpoint.SettingId,
                EncodeSetting(visionCheckpoint, VisionCheckpoint.SettingPurpose, key));
        sqliteTransaction.Commit();
    }

    private static async Task SaveVisionAnalysisAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        string id, byte[] encodedVisionAnalysisBytes)
    {
        using var command = GalleryStoreCommandFactory.CreateSaveVisionAnalysis(sqliteConnection, sqliteTransaction, id, encodedVisionAnalysisBytes);
        await command.ExecuteNonQueryAsync();
    }
}
