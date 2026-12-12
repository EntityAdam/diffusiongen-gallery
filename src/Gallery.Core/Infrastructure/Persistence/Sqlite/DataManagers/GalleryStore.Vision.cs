using Gallery.Core.Features.Tags;
using Gallery.Core.Models;
using Microsoft.Data.Sqlite;

using Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers.CommandFactories;

namespace Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers;

internal sealed partial class GalleryStore
{
    public async Task<VisionAnalysis?> ReadVisionAnalysisAsync(string id, byte[] key)
    {
        await using var connection = await OpenAsync();
        using var command = GalleryStoreCommandFactory.CreateReadVisionAnalysis(connection, id);
        return await command.ExecuteScalarAsync() is byte[] encodedVisionAnalysisBytes ? DecodeSetting<VisionAnalysis>(encodedVisionAnalysisBytes, $"vision-analysis:v1:{id}", key) : null;
    }

    public async Task CommitVisionApprovalAsync(ImageRecord imageRecord, TagCatalog tagCatalog, VisionAnalysis? visionAnalysis,
        VisionCheckpoint? visionCheckpoint, byte[] key)
    {
        await using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction();
        await WriteUpdatedRecordAsync(connection, transaction, imageRecord, key, CancellationToken.None);
        await SaveCatalogSettingAsync(connection, transaction, TagCatalog.SettingId,
            EncodeSetting(tagCatalog, TagCatalog.SettingPurpose, key));
        if (visionAnalysis is not null)
            await SaveVisionAnalysisAsync(connection, transaction, imageRecord.Id,
                EncodeSetting(visionAnalysis, $"vision-analysis:v1:{imageRecord.Id}", key));
        if (visionCheckpoint is not null)
            await SaveCatalogSettingAsync(connection, transaction, VisionCheckpoint.SettingId,
                EncodeSetting(visionCheckpoint, VisionCheckpoint.SettingPurpose, key));
        transaction.Commit();
    }

    private static async Task SaveVisionAnalysisAsync(SqliteConnection sqliteConnection, SqliteTransaction sqliteTransaction,
        string id, byte[] payload)
    {
        using var command = GalleryStoreCommandFactory.CreateSaveVisionAnalysis(sqliteConnection, sqliteTransaction, id, payload);
        await command.ExecuteNonQueryAsync();
    }
}
