using System.Collections.Immutable;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Gallery.Core.Models;

namespace Gallery.Core.Infrastructure.Persistence.Turso;

internal sealed partial class TursoGalleryStore
{
    private const int CollectionMembershipBatchSize = 500;

    private enum RecordWriteMode
    {
        Insert,
        Update
    }

    private sealed record MediaRecordRow
    {
        public required string Id { get; init; }
        public string? SetId { get; init; }
        public long SetOrder { get; init; }
        public ImmutableArray<string> LegacyCollections { get; init; }
        public required string Name { get; init; }
        public required string OriginalName { get; init; }
        public required string StoredPath { get; init; }
        public required string SourceFolder { get; init; }
        public required string SourcePath { get; init; }
        public DateTimeOffset? SourceCreatedAt { get; init; }
        public OriginalSourceDeletion? OriginalDeletion { get; init; }
        public DateTimeOffset ImportedAt { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public long OriginalBytes { get; init; }
        public required string Sha256 { get; init; }
        public required string ContentSha256 { get; init; }
        public required string Description { get; init; }
        public required string UserDescription { get; init; }
        public required string Tags { get; init; }
        public required string AnalysisModel { get; init; }
        public VisionFacts? VisionFacts { get; init; }
        public bool IsFavorite { get; init; }
        public bool IsMarkedForDeletion { get; init; }
        public int Rating { get; init; }
        public bool IsReviewed { get; init; }
        public required string MediaType { get; init; }
        public required string ContentType { get; init; }
        public double DurationSeconds { get; init; }
        public required string Metadata { get; init; }
        public int MetadataParserVersion { get; init; }
        public GenerationInfo? Generation { get; init; }
    }

    private sealed record MediaColumn(string Name, Func<ImageRecord, object?> Value);
    private static readonly MediaColumn[] MediaColumns =
    [
        new("set_id", imageRecord => imageRecord.SetId),
        new("set_order", imageRecord => imageRecord.SetOrder),
        new("legacy_collections", imageRecord => JsonSerializer.Serialize(imageRecord.LegacyCollections, StorageJson.Default.ImmutableArrayString)),
        new("name", imageRecord => imageRecord.Name),
        new("original_name", imageRecord => imageRecord.OriginalName),
        new("stored_path", imageRecord => imageRecord.StoredPath),
        new("source_folder", imageRecord => imageRecord.SourceFolder),
        new("source_path", imageRecord => imageRecord.SourcePath),
        new("source_created_at", imageRecord => imageRecord.SourceCreatedAt?.ToString("O", CultureInfo.InvariantCulture)),
        new("original_deletion", imageRecord => imageRecord.OriginalDeletion is null ? null : JsonSerializer.Serialize(imageRecord.OriginalDeletion, StorageJson.Default.OriginalSourceDeletion)),
        new("imported_at", imageRecord => imageRecord.ImportedAt.ToString("O", CultureInfo.InvariantCulture)),
        new("width", imageRecord => imageRecord.Width),
        new("height", imageRecord => imageRecord.Height),
        new("original_bytes", imageRecord => imageRecord.OriginalBytes),
        new("source_sha256", imageRecord => imageRecord.Sha256),
        new("content_sha256", imageRecord => imageRecord.ContentSha256),
        new("description", imageRecord => imageRecord.Description),
        new("user_description", imageRecord => imageRecord.UserDescription),
        new("tags", imageRecord => imageRecord.Tags),
        new("analysis_model", imageRecord => imageRecord.AnalysisModel),
        new("vision_facts", imageRecord => imageRecord.VisionFacts is null ? null : JsonSerializer.Serialize(imageRecord.VisionFacts, StorageJson.Default.VisionFacts)),
        new("is_favorite", imageRecord => imageRecord.IsFavorite ? 1L : 0L),
        new("is_marked_for_deletion", imageRecord => imageRecord.IsMarkedForDeletion ? 1L : 0L),
        new("rating", imageRecord => imageRecord.Rating),
        new("is_reviewed", imageRecord => imageRecord.IsReviewed ? 1L : 0L),
        new("media_type", imageRecord => imageRecord.MediaType),
        new("content_type", imageRecord => imageRecord.ContentType),
        new("duration_seconds", imageRecord => imageRecord.DurationSeconds),
        new("imported_ticks", imageRecord => imageRecord.ImportedAt.UtcTicks),
        new("source_identity", imageRecord => NormalizeSourceHash(imageRecord.Sha256))
    ];

    private static readonly string SelectRecordSql =
        "SELECT m.id," + string.Join(',', MediaColumns.Select(mediaColumn => "m." + mediaColumn.Name)) +
        ",d.document,d.parser_version,g.media_id AS generation_id," +
        "g.prompt,g.negative_prompt,g.cfg,g.steps,g.model,g.model_kind,g.sampler,g.scheduler,g.has_workflow,g.has_api_prompt " +
        "FROM media m JOIN media_metadata d ON d.media_id=m.id LEFT JOIN media_generation g ON g.media_id=m.id ";

    private static async Task<List<ImageRecord>> ReadRecordsAsync(DbConnection dbConnection, string suffix,
        CancellationToken cancellationToken, DbTransaction? dbTransaction = null, params (string Name, object? Value)[] parameters)
    {
        var recordRows = new List<MediaRecordRow>();
        using (var command = Command(dbConnection, SelectRecordSql + suffix, dbTransaction, parameters))
        {
            using var cancellation = cancellationToken.Register(command.Cancel);
            await using var dbDataReader = await command.ExecuteReaderAsync(cancellationToken);
            while (await dbDataReader.ReadAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                recordRows.Add(MapRecord(dbDataReader));
            }
        }
        // Keep collection membership relational, without one query per item or unbounded IN lists.
        var records = new List<ImageRecord>(recordRows.Count);
        for (var offset = 0; offset < recordRows.Count; offset += CollectionMembershipBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batchedMediaRecordRows = recordRows.Skip(offset).Take(CollectionMembershipBatchSize).ToArray();
            var batchIndicesByRecordId = batchedMediaRecordRows.Select((mediaRecordRow, index) => (mediaRecordRow.Id, index))
                .ToDictionary(item => item.Id, item => item.index, StringComparer.Ordinal);
            var memberships = batchedMediaRecordRows.Select(_ => ImmutableArray.CreateBuilder<string>()).ToArray();
            using var command = Command(dbConnection, "SELECT media_id,name FROM media_collections WHERE media_id IN (" +
                string.Join(',', batchedMediaRecordRows.Select((_, i) => "$id" + i)) + ") ORDER BY ordinal", dbTransaction,
                batchedMediaRecordRows.Select((mediaRecordRow, index) => ("$id" + index, (object?)mediaRecordRow.Id)).ToArray());
            using var cancellationTokenRegistration = cancellationToken.Register(command.Cancel);
            await using var dbDataReader = await command.ExecuteReaderAsync(cancellationToken);
            while (await dbDataReader.ReadAsync(cancellationToken))
                memberships[batchIndicesByRecordId[dbDataReader.GetString(0)]].Add(dbDataReader.GetString(1));
            for (var index = 0; index < batchedMediaRecordRows.Length; index++)
                records.Add(ComposeRecord(batchedMediaRecordRows[index], memberships[index].ToImmutable()));
        }
        return records;
    }

    private static MediaRecordRow MapRecord(DbDataReader dbDataReader)
    {
        string Text(string name) => dbDataReader.GetString(dbDataReader.GetOrdinal(name));
        long Number(string name) => dbDataReader.GetInt64(dbDataReader.GetOrdinal(name));
        double Real(string name) => dbDataReader.GetDouble(dbDataReader.GetOrdinal(name));
        bool Missing(string name) => dbDataReader.IsDBNull(dbDataReader.GetOrdinal(name));
        return new MediaRecordRow
        {
            Id = Text("id"),
            SetId = Missing("set_id") ? null : Text("set_id"),
            SetOrder = Number("set_order"),
            LegacyCollections = JsonSerializer.Deserialize(Text("legacy_collections"), StorageJson.Default.ImmutableArrayString),
            Name = Text("name"),
            OriginalName = Text("original_name"),
            StoredPath = Text("stored_path"),
            SourceFolder = Text("source_folder"),
            SourcePath = Text("source_path"),
            SourceCreatedAt = Missing("source_created_at") ? null : DateTimeOffset.ParseExact(Text("source_created_at"), "O", CultureInfo.InvariantCulture),
            OriginalDeletion = Missing("original_deletion") ? null : JsonSerializer.Deserialize(Text("original_deletion"), StorageJson.Default.OriginalSourceDeletion),
            ImportedAt = DateTimeOffset.ParseExact(Text("imported_at"), "O", CultureInfo.InvariantCulture),
            Width = checked((int)Number("width")),
            Height = checked((int)Number("height")),
            OriginalBytes = Number("original_bytes"),
            Sha256 = Text("source_sha256"),
            ContentSha256 = Text("content_sha256"),
            Description = Text("description"),
            UserDescription = Text("user_description"),
            Tags = Text("tags"),
            AnalysisModel = Text("analysis_model"),
            VisionFacts = Missing("vision_facts") ? null : JsonSerializer.Deserialize(Text("vision_facts"), StorageJson.Default.VisionFacts),
            IsFavorite = Number("is_favorite") != 0,
            IsMarkedForDeletion = Number("is_marked_for_deletion") != 0,
            Rating = checked((int)Number("rating")),
            IsReviewed = Number("is_reviewed") != 0,
            MediaType = Text("media_type"),
            ContentType = Text("content_type"),
            DurationSeconds = Real("duration_seconds"),
            Metadata = Text("document"),
            MetadataParserVersion = checked((int)Number("parser_version")),
            Generation = Missing("generation_id") ? null : new GenerationInfo
            {
                Prompt = Text("prompt"),
                NegativePrompt = Text("negative_prompt"),
                Cfg = Missing("cfg") ? null : Real("cfg"),
                Steps = Missing("steps") ? null : checked((int)Number("steps")),
                Model = Text("model"),
                ModelKind = Text("model_kind"),
                Sampler = Text("sampler"),
                Scheduler = Text("scheduler"),
                HasWorkflow = Number("has_workflow") != 0,
                HasApiPrompt = Number("has_api_prompt") != 0,
            }
        };
    }

    private static ImageRecord ComposeRecord(MediaRecordRow mediaRecordRow, ImmutableArray<string> collections) => new()
    {
        Id = mediaRecordRow.Id,
        SetId = mediaRecordRow.SetId,
        SetOrder = mediaRecordRow.SetOrder,
        LegacyCollections = mediaRecordRow.LegacyCollections,
        Name = mediaRecordRow.Name,
        OriginalName = mediaRecordRow.OriginalName,
        StoredPath = mediaRecordRow.StoredPath,
        SourceFolder = mediaRecordRow.SourceFolder,
        SourcePath = mediaRecordRow.SourcePath,
        SourceCreatedAt = mediaRecordRow.SourceCreatedAt,
        OriginalDeletion = mediaRecordRow.OriginalDeletion,
        ImportedAt = mediaRecordRow.ImportedAt,
        Width = mediaRecordRow.Width,
        Height = mediaRecordRow.Height,
        OriginalBytes = mediaRecordRow.OriginalBytes,
        Sha256 = mediaRecordRow.Sha256,
        ContentSha256 = mediaRecordRow.ContentSha256,
        Description = mediaRecordRow.Description,
        UserDescription = mediaRecordRow.UserDescription,
        Tags = mediaRecordRow.Tags,
        AnalysisModel = mediaRecordRow.AnalysisModel,
        VisionFacts = mediaRecordRow.VisionFacts,
        IsFavorite = mediaRecordRow.IsFavorite,
        IsMarkedForDeletion = mediaRecordRow.IsMarkedForDeletion,
        Collections = collections,
        Rating = mediaRecordRow.Rating,
        IsReviewed = mediaRecordRow.IsReviewed,
        MediaType = mediaRecordRow.MediaType,
        ContentType = mediaRecordRow.ContentType,
        DurationSeconds = mediaRecordRow.DurationSeconds,
        Metadata = mediaRecordRow.Metadata,
        MetadataVersion = mediaRecordRow.MetadataParserVersion,
        Generation = mediaRecordRow.Generation
    };

    private static async Task WriteRecordAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        ImageRecord imageRecord, RecordWriteMode recordWriteMode)
    {
        await WriteMediaRowAsync(dbConnection, dbTransaction, imageRecord, recordWriteMode);
        await UpsertMediaMetadataAsync(dbConnection, dbTransaction, imageRecord);
        await ReplaceCollectionsAsync(dbConnection, dbTransaction, imageRecord);
        await ReplaceGenerationAsync(dbConnection, dbTransaction, imageRecord);
    }

    private static async Task WriteMediaRowAsync(DbConnection dbConnection, DbTransaction dbTransaction,
        ImageRecord imageRecord, RecordWriteMode recordWriteMode)
    {
        var parameters = MediaColumns.Select(mediaColumn => ("$" + mediaColumn.Name, mediaColumn.Value(imageRecord))).Prepend(("$id", (object?)imageRecord.Id)).ToArray();
        var sql = recordWriteMode == RecordWriteMode.Insert
            ? "INSERT INTO media(id," + string.Join(',', MediaColumns.Select(mediaColumn => mediaColumn.Name)) + ") VALUES($id," +
                string.Join(',', MediaColumns.Select(mediaColumn => "$" + mediaColumn.Name)) + ")"
            : "UPDATE media SET " + string.Join(',', MediaColumns.Select(mediaColumn => mediaColumn.Name + "=$" + mediaColumn.Name)) + " WHERE id=$id";
        RequireOne(await NonQueryAsync(dbConnection, sql, dbTransaction, parameters), imageRecord.Id);
    }

    private static Task UpsertMediaMetadataAsync(DbConnection dbConnection, DbTransaction dbTransaction, ImageRecord imageRecord) =>
        NonQueryAsync(dbConnection, """
            INSERT INTO media_metadata(media_id,document,parser_version) VALUES($id,$document,$version)
            ON CONFLICT(media_id) DO UPDATE SET document=excluded.document,parser_version=excluded.parser_version
            WHERE media_metadata.document IS NOT excluded.document OR media_metadata.parser_version<>excluded.parser_version
            """, dbTransaction, ("$id", imageRecord.Id), ("$document", imageRecord.Metadata), ("$version", imageRecord.MetadataVersion));

    private static async Task ReplaceCollectionsAsync(DbConnection dbConnection, DbTransaction dbTransaction, ImageRecord imageRecord)
    {
        await NonQueryAsync(dbConnection, "DELETE FROM media_collections WHERE media_id=$id", dbTransaction, ("$id", imageRecord.Id));
        for (var index = 0; index < imageRecord.Collections.Length; index++)
            await NonQueryAsync(dbConnection, "INSERT INTO media_collections VALUES($id,$ordinal,$name)", dbTransaction,
                ("$id", imageRecord.Id), ("$ordinal", index), ("$name", imageRecord.Collections[index]));
    }

    private static async Task ReplaceGenerationAsync(DbConnection dbConnection, DbTransaction dbTransaction, ImageRecord imageRecord)
    {
        await NonQueryAsync(dbConnection, "DELETE FROM media_generation WHERE media_id=$id", dbTransaction, ("$id", imageRecord.Id));
        if (imageRecord.Generation is not { } generationInfo) return;
        await NonQueryAsync(dbConnection,
            "INSERT INTO media_generation(media_id,prompt,negative_prompt,cfg,steps,model,model_kind,sampler,scheduler,has_workflow,has_api_prompt) VALUES($id,$prompt,$negative_prompt,$cfg,$steps,$model,$model_kind,$sampler,$scheduler,$has_workflow,$has_api_prompt)",
            dbTransaction, ("$id", imageRecord.Id),
            ("$prompt", generationInfo.Prompt),
            ("$negative_prompt", generationInfo.NegativePrompt),
            ("$cfg", generationInfo.Cfg),
            ("$steps", generationInfo.Steps),
            ("$model", generationInfo.Model),
            ("$model_kind", generationInfo.ModelKind),
            ("$sampler", generationInfo.Sampler),
            ("$scheduler", generationInfo.Scheduler),
            ("$has_workflow", generationInfo.HasWorkflow ? 1L : 0L),
            ("$has_api_prompt", generationInfo.HasApiPrompt ? 1L : 0L));
    }
}
