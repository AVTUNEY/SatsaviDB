using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SchemaDdlErrorTests
{
    private static readonly string[] Setup =
    {
        "CREATE TABLE t(a, b)",
        "CREATE TABLE u(x)",
        "CREATE VIEW v AS SELECT a FROM t",
        "CREATE INDEX ti ON t(a)",
        "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO u VALUES (NEW.a); END",
        "INSERT INTO t VALUES (0, 0)",
    };

    public SchemaDdlErrorTests()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    [Theory]
    [InlineData("CREATE TRIGGER tr AFTER DELETE ON t BEGIN DELETE FROM u; END", "trigger tr already exists")]
    [InlineData("CREATE TRIGGER t2 AFTER DELETE ON nosuch BEGIN DELETE FROM u; END", "no such table: main.nosuch")]
    [InlineData("CREATE TRIGGER t3 BEFORE INSERT ON v BEGIN DELETE FROM u; END", "cannot create BEFORE trigger on view: v")]
    [InlineData("CREATE TRIGGER t4 INSTEAD OF INSERT ON t BEGIN DELETE FROM u; END", "cannot create INSTEAD OF trigger on table: t")]
    [InlineData("DROP TRIGGER nosuch", "no such trigger: nosuch")]
    [InlineData("DROP TABLE nosuch", "no such table: nosuch")]
    [InlineData("DROP VIEW t", "use DROP TABLE to delete table t")]
    [InlineData("DROP TABLE v", "use DROP VIEW to delete view v")]
    [InlineData("DROP INDEX nosuch", "no such index: nosuch")]
    [InlineData("CREATE INDEX vi ON v(a)", "views may not be indexed")]
    [InlineData("ALTER TABLE t ADD COLUMN a", "duplicate column name: a")]
    [InlineData("ALTER TABLE t ADD COLUMN c UNIQUE", "Cannot add a UNIQUE column")]
    [InlineData("ALTER TABLE t ADD COLUMN c INTEGER PRIMARY KEY", "Cannot add a PRIMARY KEY column")]
    [InlineData("ALTER TABLE t RENAME COLUMN a TO b", "duplicate column name: b")]
    [InlineData("ALTER TABLE t RENAME TO u", "there is already another table or index with this name: u")]
    public void FailingDdl_ReportsSqliteErrorAndKeepsSchema(string failingSql, string expectedMessage)
    {
        Assert.Contains(expectedMessage, RunOnSqlite(failingSql), StringComparison.Ordinal);

        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            string catalogBefore;
            using (connection)
            {
                foreach (string sql in Setup)
                    DbHelper.Exec(connection, sql);
                catalogBefore = Catalog(connection);
                var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, failingSql));
                Assert.Equal(expectedMessage, error.Message);
                Assert.Equal(catalogBefore, Catalog(connection));
                DbHelper.Exec(connection, "INSERT INTO t VALUES (1, 2)");
                Assert.Equal("2", DbHelper.Scalar(connection, "SELECT count(*) FROM u"));
            }

            using var reopened = DbHelper.OpenFile(path);
            Assert.Equal(catalogBefore, Catalog(reopened));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void AddNotNullColumnWithoutDefault_SucceedsOnEmptyTableLikeSqlite()
    {
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        using (var command = sqlite.CreateCommand())
        {
            command.CommandText = "CREATE TABLE e(a); ALTER TABLE e ADD COLUMN c NOT NULL";
            command.ExecuteNonQuery();
        }

        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE e(a)");
        DbHelper.Exec(connection, "ALTER TABLE e ADD COLUMN c NOT NULL");
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "INSERT INTO e(a) VALUES (1)"));
    }

    private static string Catalog(SatsaviConnection connection)
        => string.Join("\n", DbHelper.Query(connection, "SELECT type, name, tbl_name, sql FROM satsavi_master ORDER BY name")
            .Select(static row => string.Join("|", row)));

    private static string RunOnSqlite(string failingSql)
    {
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        using (var setup = sqlite.CreateCommand())
        {
            setup.CommandText = string.Join(";", Setup);
            setup.ExecuteNonQuery();
        }

        using var failing = sqlite.CreateCommand();
        failing.CommandText = failingSql;
        return Assert.Throws<SqliteException>(() => failing.ExecuteNonQuery()).Message;
    }
}
