using System.Data;
using DbUp.Engine;

namespace Gallery.Migrations.Turso.Scripts;

public sealed class M0004_OriginalDeletion : IScript
{
    public string ProvideScript(Func<IDbCommand> dbCommandFactory)
    {
        using var command = dbCommandFactory();
        command.CommandText = "PRAGMA table_info(media)";
        using var reader = command.ExecuteReader();
        while (reader.Read())
            if (reader.GetString(1) == "original_deletion") return "";
        return "ALTER TABLE media ADD COLUMN original_deletion TEXT;";
    }
}
