using System.Data.Common;
using System.Data;

namespace Gallery.Core.Infrastructure.Persistence;

internal static class DbCommandParameters
{
    public static DbParameter AddParameter(this DbCommand dbCommand, string name, object value)
    {
        var dbParameter = dbCommand.CreateParameter();
        dbParameter.ParameterName = name;
        dbParameter.Value = value;
        dbCommand.Parameters.Add(dbParameter);
        return dbParameter;
    }

    public static DbParameter AddParameter(this DbCommand dbCommand, string name, DbType type, int size = 0)
    {
        var dbParameter = dbCommand.AddParameter(name, DBNull.Value);
        dbParameter.DbType = type;
        if (size > 0) dbParameter.Size = size;
        return dbParameter;
    }
}
