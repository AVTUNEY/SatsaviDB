using System.Globalization;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ForeignKeyClauseTests
{
    public ForeignKeyClauseTests()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    [Theory]
    [InlineData("CREATE TABLE c(pid REFERENCES p(id) ON DELETE CASCADE ON UPDATE CASCADE)")]
    [InlineData("CREATE TABLE c(pid INTEGER DEFAULT 9 REFERENCES p(id) ON DELETE SET NULL ON UPDATE SET DEFAULT)")]
    [InlineData("CREATE TABLE c(pid, FOREIGN KEY (pid) REFERENCES p(id) ON DELETE RESTRICT ON UPDATE NO ACTION)")]
    [InlineData("CREATE TABLE c(pid REFERENCES p(id) ON UPDATE SET NULL DEFERRABLE INITIALLY DEFERRED)")]
    [InlineData("CREATE TABLE c(pid, FOREIGN KEY (pid) REFERENCES p ON DELETE SET DEFAULT)")]
    public void ForeignKeyActions_ParseAndReportLikeSqlite(string childSql)
    {
        const string ParentSql = "CREATE TABLE p(id INTEGER PRIMARY KEY)";
        const string Query = "SELECT \"table\", \"from\", on_update, on_delete FROM pragma_foreign_key_list('c')";
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, ParentSql);
        DbHelper.Exec(connection, childSql);

        Assert.Equal(RunOnSqlite(new[] { ParentSql, childSql }, Query), ForeignKeyList(connection));
    }

    [Fact]
    public void PragmaForeignKeys_ReportsAndControlsEnforcementLikeSqlite()
    {
        string[] script =
        {
            "CREATE TABLE p(id INTEGER PRIMARY KEY)",
            "CREATE TABLE c(pid REFERENCES p(id))",
            "PRAGMA foreign_keys = OFF",
            "INSERT INTO c VALUES (7)",
            "PRAGMA foreign_keys = ON",
        };
        using var connection = DbHelper.OpenTemporaryFile();
        foreach (string sql in script)
            DbHelper.Exec(connection, sql);

        Assert.Equal(RunOnSqlite(script, "PRAGMA foreign_keys"), DbHelper.Query(connection, "PRAGMA foreign_keys"));
        Assert.Equal(RunOnSqlite(script, "SELECT pid FROM c"), DbHelper.Query(connection, "SELECT pid FROM c"));
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "INSERT INTO c VALUES (8)"));
        DbHelper.Exec(connection, "PRAGMA foreign_keys = false");
        Assert.Equal("0", DbHelper.Scalar(connection, "PRAGMA foreign_keys"));
        DbHelper.Exec(connection, "INSERT INTO c VALUES (8)");
        DbHelper.Exec(connection, "PRAGMA foreign_keys = 1");
        Assert.Equal("1", DbHelper.Scalar(connection, "PRAGMA foreign_keys"));
    }

    private static List<string[]> ForeignKeyList(SatsaviConnection connection)
        => DbHelper.Query(connection, "PRAGMA foreign_key_list(c)")
            .Select(static row => new[] { row[2], row[3], row[5], row[6] })
            .ToList();

    private static List<string[]> RunOnSqlite(string[] script, string query)
    {
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        foreach (string sql in script)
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
                row[i] = Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "null";
            rows.Add(row);
        }

        return rows;
    }
}
