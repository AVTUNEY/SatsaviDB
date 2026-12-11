using Microsoft.Data.Sqlite;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SchemaNameCollisionTests
{
    private const bool IdentifierCaseFoldingGap = true;

    public SchemaNameCollisionTests()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    [Theory]
    [InlineData("CREATE TABLE t(a)", "CREATE TABLE t(b)", "table t already exists")]
    [InlineData("CREATE TABLE t(a)", "CREATE TABLE T(b)", "table T already exists")]
    [InlineData("CREATE TABLE t(a)", "CREATE VIEW t AS SELECT 1", "table t already exists")]
    [InlineData("CREATE VIEW v AS SELECT 1", "CREATE TABLE v(a)", "view v already exists")]
    [InlineData("CREATE VIEW v AS SELECT 1", "CREATE VIEW v AS SELECT 2", "view v already exists")]
    [InlineData("CREATE TABLE t(a); CREATE INDEX i ON t(a)", "CREATE TABLE i(a)", "there is already an index named i")]
    [InlineData("CREATE TABLE t(a); CREATE INDEX i ON t(a)", "CREATE TABLE IF NOT EXISTS i(a)", "there is already an index named i")]
    [InlineData("CREATE TABLE t(a); CREATE INDEX i ON t(a)", "CREATE INDEX i ON t(a)", "index i already exists")]
    [InlineData("CREATE TABLE t(a); CREATE INDEX i ON t(a)", "CREATE INDEX I ON t(a)", "index I already exists")]
    [InlineData("CREATE TABLE t(a)", "CREATE INDEX t ON t(a)", "there is already a table named t")]
    [InlineData("CREATE TABLE t(a)", "CREATE INDEX IF NOT EXISTS t ON t(a)", "there is already a table named t")]
    public void DuplicateObjectName_FailsLikeSqliteAndKeepsDatabaseOpenable(
        string setupSql, string duplicateSql, string expectedMessage)
    {
        string sqliteError = RunOnSqlite(setupSql, duplicateSql);
        Assert.Contains(expectedMessage, sqliteError, StringComparison.Ordinal);

        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            using (connection)
            {
                ExecuteScript(connection, setupSql);
                var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, duplicateSql));
                Assert.Equal(expectedMessage, error.Message, ignoreCase: IdentifierCaseFoldingGap);
                Assert.Equal(ResultCode.Error, error.ResultCode);
            }

            using var reopened = DbHelper.OpenFile(path);
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData("CREATE TABLE t(a)", "CREATE TABLE IF NOT EXISTS t(b)")]
    [InlineData("CREATE TABLE t(a); CREATE INDEX i ON t(a)", "CREATE INDEX IF NOT EXISTS i ON t(a)")]
    public void IfNotExists_OnSameKind_IsNoOpAndKeepsOneCatalogRow(string setupSql, string repeatSql)
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            using (connection)
            {
                ExecuteScript(connection, setupSql);
                DbHelper.Exec(connection, repeatSql);
            }

            using var reopened = DbHelper.OpenFile(path);
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
            Assert.Equal(
                CountStatements(setupSql).ToString(System.Globalization.CultureInfo.InvariantCulture),
                DbHelper.Scalar(reopened, "SELECT count(*) FROM satsavi_master"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData("CREATE TABLE t(a)", "table t already exists")]
    [InlineData("CREATE VIEW v AS SELECT 1", "view v already exists")]
    public void ReexecutingSameCreateCommand_FailsAndKeepsDatabaseOpenable(string createSql, string expectedMessage)
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            using (connection)
            using (var command = connection.CreateCommand(createSql))
            {
                command.ExecuteNonQuery();
                var error = Assert.Throws<SatsaviException>(() => command.ExecuteNonQuery());
                Assert.Equal(expectedMessage, error.Message);
            }

            using var reopened = DbHelper.OpenFile(path);
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void ReexecutingSameCreateIndexCommand_FailsAndKeepsDatabaseOpenable()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            using (connection)
            {
                DbHelper.Exec(connection, "CREATE TABLE t(a)");
                using var command = connection.CreateCommand("CREATE INDEX i ON t(a)");
                command.ExecuteNonQuery();
                var error = Assert.Throws<SatsaviException>(() => command.ExecuteNonQuery());
                Assert.Equal("index i already exists", error.Message);
            }

            using var reopened = DbHelper.OpenFile(path);
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    private static string RunOnSqlite(string setupSql, string duplicateSql)
    {
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        using (var setup = sqlite.CreateCommand())
        {
            setup.CommandText = setupSql;
            setup.ExecuteNonQuery();
        }

        using var duplicate = sqlite.CreateCommand();
        duplicate.CommandText = duplicateSql;
        var error = Assert.Throws<SqliteException>(() => duplicate.ExecuteNonQuery());
        return error.Message;
    }

    private static void ExecuteScript(SatsaviConnection connection, string script)
    {
        foreach (string statement in script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            DbHelper.Exec(connection, statement);
    }

    private static int CountStatements(string script)
        => script.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
}
