using System.Runtime.ExceptionServices;
using DbUp;
using DbUp.Engine;
using DbUp.Sqlite.Helpers;
using Gallery.Migrations.Scripts;
using Microsoft.Data.Sqlite;

namespace Gallery.Migrations;

public static class GalleryDatabase
{
    public static bool IsUpgradeRequired(SqliteConnection connection) =>
        CreateUpgrader(connection, transactional: false).IsUpgradeRequired();

    public static void Upgrade(SqliteConnection connection)
    {
        var result = CreateUpgrader(connection, transactional: true).PerformUpgrade();
        if (!result.Successful)
            ExceptionDispatchInfo.Capture(result.Error).Throw();
    }

    private static UpgradeEngine CreateUpgrader(SqliteConnection connection, bool transactional)
    {
        var builder = DeployChanges.To
            .SqliteDatabase(new SharedConnection(connection))
            // These names are durable keys in existing SchemaVersions journals.
            .WithScript("Gallery.Migrations.Scripts.M0001_Baseline.sql", MigrationSql.M0001_Baseline)
            .WithScript("Gallery.Migrations.Scripts.M0002_Fingerprint.cs", new M0002_Fingerprint())
            .WithScript("Gallery.Migrations.Scripts.M0003_VisionAnalysis.sql", MigrationSql.M0003_VisionAnalysis);
        if (transactional)
            builder.WithTransaction();
        return builder.Build();
    }
}
