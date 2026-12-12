using Microsoft.Data.Sqlite;

namespace SatsaviDB.Tests;

internal sealed class AttachScriptRunner : IDisposable
{
    private readonly string _directory;

    internal AttachScriptRunner()
    {
        _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Attach_{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_directory);
    }

    internal string Directory => _directory;

    internal string PathFor(string engine, string name) => System.IO.Path.Combine(_directory, $"{engine}-{name}.db");

    internal string Expand(string engine, string sql)
        => sql.Replace("{dir}", System.IO.Path.Combine(_directory, engine + "-"), StringComparison.Ordinal)
            .Replace("{master}", engine == "s" ? "sqlite_master" : "satsavi_master", StringComparison.Ordinal)
            .Replace("{temp_master}", engine == "s" ? "sqlite_temp_master" : "satsavi_temp_master", StringComparison.Ordinal);

    internal List<string> RunSqlite(IEnumerable<string> statements, string main = "main")
    {
        var results = new List<string>();
        using var connection = new SqliteConnection($"Data Source={PathFor("s", main)};Pooling=False");
        connection.Open();
        foreach (string statement in statements)
            results.Add(Execute(connection, Expand("s", statement)));
        return results;
    }

    internal List<string> RunSatsavi(IEnumerable<string> statements, string main = "main")
    {
        var results = new List<string>();
        using var connection = new SatsaviConnection(PathFor("t", main));
        connection.Open();
        foreach (string statement in statements)
            results.Add(Execute(connection, Expand("t", statement)));
        return results;
    }

    internal static string Execute(SqliteConnection connection, string sql)
    {
        try
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql;
            using SqliteDataReader reader = command.ExecuteReader();
            var rows = new List<string>();
            do
            {
                while (reader.Read())
                {
                    var values = new string[reader.FieldCount];
                    for (int i = 0; i < values.Length; i++)
                        values[i] = reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
                    rows.Add(string.Join("|", values));
                }
            } while (reader.NextResult());
            return string.Join(";", rows);
        }
        catch (SqliteException exception)
        {
            return "error: " + exception.SqliteErrorCode;
        }
    }

    internal static string Execute(SatsaviConnection connection, string sql)
    {
        try
        {
            using SatsaviCommand command = connection.CreateCommand(sql);
            using SatsaviDataReader reader = command.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read())
            {
                var values = new string[reader.FieldCount];
                for (int i = 0; i < values.Length; i++)
                    values[i] = reader.IsDBNull(i) ? "null" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "null";
                rows.Add(string.Join("|", values));
            }
            return string.Join(";", rows);
        }
        catch (SatsaviException exception)
        {
            return "error: " + (int)exception.ResultCode;
        }
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        DbHelper.DeleteDirectoryRecursive(_directory);
    }
}
