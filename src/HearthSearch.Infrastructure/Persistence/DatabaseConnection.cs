using System.Data.Common;
using Turso.Data.Sqlite;

namespace HearthSearch.Infrastructure.Persistence;

public static class DatabaseConnection
{
    public static SqliteConnection Open(string path)
    {
        var builder = new DbConnectionStringBuilder
        {
            ["Data Source"] = path,
            ["Pooling"] = false
        };
        var connection = new SqliteConnection(builder.ConnectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    internal static DbCommand Command(DbConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    internal static void Execute(DbConnection connection, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = Command(connection, sql, parameters);
        command.ExecuteNonQuery();
    }
}
