using System.Globalization;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CreateTableAsSelectTests
{
    private static readonly string[] Setup =
    {
        "CREATE TABLE src(a INTEGER, b TEXT, r REAL)",
        "INSERT INTO src VALUES (1, 'x', 1.5), (2, 'y', 2.5), (2, 'z', NULL), (3, NULL, 4.0)",
        "CREATE TABLE other(a INTEGER, w TEXT)",
        "INSERT INTO other VALUES (2, 'two'), (3, 'three')",
    };

    public CreateTableAsSelectTests()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    [Theory]
    [InlineData("CREATE TABLE c AS SELECT count(*) AS n, max(a) AS m FROM src")]
    [InlineData("CREATE TABLE c AS SELECT DISTINCT a FROM src")]
    [InlineData("CREATE TABLE c AS SELECT a, b FROM src ORDER BY a DESC, b LIMIT 2")]
    [InlineData("CREATE TABLE c AS SELECT * FROM (SELECT a, b FROM src WHERE a > 1)")]
    [InlineData("CREATE TABLE c AS SELECT a, count(*) AS cnt FROM src GROUP BY a")]
    [InlineData("CREATE TABLE c AS SELECT s.a, o.w FROM src s JOIN other o ON o.a = s.a")]
    [InlineData("CREATE TABLE c AS SELECT * FROM src")]
    [InlineData("CREATE TABLE c AS SELECT a, CAST(a AS REAL) AS f, b || '!' AS e FROM src WHERE a < 3")]
    [InlineData("CREATE TABLE IF NOT EXISTS c AS SELECT a FROM src LIMIT 1 OFFSET 2;")]
    public void CreateTableAsSelect_MatchesSqliteRowsAndDefinition(string ctas)
    {
        var expectedRows = RunOnSqlite(ctas, "SELECT * FROM c ORDER BY rowid");
        var expectedSql = RunOnSqlite(ctas, "SELECT sql FROM sqlite_master WHERE name = 'c'");

        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            using (connection)
            {
                foreach (string sql in Setup)
                    DbHelper.Exec(connection, sql);
                DbHelper.Exec(connection, ctas);
                Assert.Equal(expectedRows, DbHelper.Query(connection, "SELECT * FROM c ORDER BY rowid"));
            }

            using var reopened = DbHelper.OpenFile(Path.Combine(tempDir, "test.satsavi"));
            Assert.Equal(expectedSql, DbHelper.Query(reopened, "SELECT sql FROM satsavi_master WHERE name = 'c'"));
            Assert.Equal(expectedRows, DbHelper.Query(reopened, "SELECT * FROM c ORDER BY rowid"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void CreateTableAsSelect_WithInvalidSelect_LeavesNoTable()
    {
        using var connection = DbHelper.OpenTemporaryFile();
        foreach (string sql in Setup)
            DbHelper.Exec(connection, sql);
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "CREATE TABLE bad AS SELECT * FROM nosuch"));
        Assert.Null(DbHelper.Scalar(connection, "SELECT name FROM satsavi_master WHERE name = 'bad'"));
        DbHelper.Exec(connection, "CREATE TABLE bad(a)");
    }

    private static List<string[]> RunOnSqlite(string ctas, string query)
    {
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        foreach (string sql in Setup.Append(ctas))
        {
            using var command = sqlite.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        var rows = new List<string[]>();
        using var select = sqlite.CreateCommand();
        select.CommandText = query;
        using var reader = select.ExecuteReader();
        while (reader.Read())
        {
            var row = new string[reader.FieldCount];
            for (int i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i) ? "null" : reader.GetValue(i) switch
                {
                    double d => FormatDouble(d),
                    var value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
                };
            }

            rows.Add(row);
        }

        return rows;
    }

    private static string FormatDouble(double value)
    {
        string text = value.ToString("G15", CultureInfo.InvariantCulture);
        return text.Contains('.') || text.Contains('E') ? text : text + ".0";
    }
}
