using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class AttachedSchemaNameResolutionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly List<IDisposable> _connections = [];

    public AttachedSchemaNameResolutionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        foreach (IDisposable connection in _connections)
            connection.Dispose();
        SqliteConnection.ClearAllPools();
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    private static readonly string[] Script =
    [
        "CREATE TABLE x(v)",
        "INSERT INTO x VALUES('main')",
        "ATTACH DATABASE '{aux}' AS aux",
        "CREATE TABLE aux.x(v)",
        "INSERT INTO aux.x VALUES('aux')",
        "UPDATE aux.x SET v = v || '-updated'",
        "INSERT INTO aux.x VALUES('aux-deleted')",
        "DELETE FROM aux.x WHERE v = 'aux-deleted'",
    ];

    private static readonly string[] Queries =
    [
        "SELECT group_concat(v) FROM main.x",
        "SELECT group_concat(v) FROM aux.x",
        "SELECT group_concat(v) FROM x",
        "SELECT count(*) FROM aux.x",
    ];

    [Fact]
    public void QualifiedNamesInAttachedSchema_MatchSqlite()
    {
        string[] expected = Run(SqliteRunner(Path.Combine(_tempDir, "s-main.db"), Path.Combine(_tempDir, "s-aux.db")));
        string[] actual = Run(SatsaviRunner(Path.Combine(_tempDir, "t-main.db"), Path.Combine(_tempDir, "t-aux.db")));

        Assert.Equal(["main", "aux-updated", "main", "1"], expected);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void WritesToAttachedTable_DoNotTouchMainTableOfTheSameName()
    {
        string mainPath = Path.Combine(_tempDir, "w-main.db");
        Run(SatsaviRunner(mainPath, Path.Combine(_tempDir, "w-aux.db")));

        using SatsaviConnection main = DbHelper.OpenFile(mainPath);
        Assert.Equal("main", DbHelper.Scalar(main, "SELECT group_concat(v) FROM x"));
        Assert.Equal("1", DbHelper.Scalar(main, "SELECT count(*) FROM satsavi_master"));
        Assert.Equal("ok", DbHelper.Scalar(main, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("SELECT * FROM temp.x", "no such table: temp.x")]
    [InlineData("SELECT * FROM nosuch.x", "no such table: nosuch.x")]
    public void SchemaThatIsNotAttached_IsNotResolvedToMain(string sql, string sqliteMessage)
    {
        using SqliteConnection sqlite = new($"Data Source={Path.Combine(_tempDir, "n.db")}");
        sqlite.Open();
        Execute(sqlite, "CREATE TABLE x(v)");
        SqliteException sqliteError = Assert.Throws<SqliteException>(() => Execute(sqlite, sql));
        Assert.Contains(sqliteMessage, sqliteError.Message);

        using SatsaviConnection connection = DbHelper.OpenFile(Path.Combine(_tempDir, "n.satsavi"));
        DbHelper.Exec(connection, "CREATE TABLE x(v)");
        DbHelper.Exec(connection, "INSERT INTO x VALUES(1)");
        SatsaviException error = Assert.Throws<SatsaviException>(() => DbHelper.Query(connection, sql));
        Assert.StartsWith("no such table", error.Message);
    }

    private static string[] Run(Func<string, string?> execute)
    {
        foreach (string statement in Script)
            execute(statement);
        return Queries.Select(query => execute(query) ?? "null").ToArray();
    }

    private Func<string, string?> SqliteRunner(string mainPath, string auxPath)
    {
        SqliteConnection connection = new($"Data Source={mainPath};Pooling=False");
        _connections.Add(connection);
        connection.Open();
        return sql =>
        {
            using SqliteCommand command = connection.CreateCommand();
            command.CommandText = sql.Replace("{aux}", auxPath);
            return command.ExecuteScalar()?.ToString();
        };
    }

    private Func<string, string?> SatsaviRunner(string mainPath, string auxPath)
    {
        SatsaviConnection connection = DbHelper.OpenFile(mainPath);
        _connections.Add(connection);
        return sql => DbHelper.Scalar(connection, sql.Replace("{aux}", auxPath));
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
