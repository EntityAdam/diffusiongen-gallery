using Gallery.Core.Features.Tags;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence.Sqlite.DataManagers;

internal sealed partial class GalleryStore
{
    public async Task CommitTagCatalogAsync(IReadOnlyList<ImageRecord> imageRecords, TagCatalog tagCatalog,
        IReadOnlyList<SavedView>? views, byte[] key)
    {
        await using var connection = await OpenAsync();
        using var transaction = connection.BeginTransaction();
        await UpdateCatalogRecordsAsync(connection, transaction, imageRecords, key);
        await SaveCatalogSettingAsync(connection, transaction, TagCatalog.SettingId,
            EncodeSetting(tagCatalog, TagCatalog.SettingPurpose, key));
        if (views is not null)
            await SaveCatalogSettingAsync(connection, transaction, SavedViewsId, EncodeSetting(views, SavedViewsPurpose, key));
        transaction.Commit();
    }
}
