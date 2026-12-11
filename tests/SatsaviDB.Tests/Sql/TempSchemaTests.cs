using Xunit;

namespace SatsaviDB.Tests;

public sealed class TempSchemaTests
{
    [Theory]
    [InlineData("CREATE TEMP TABLE tt(x)")]
    [InlineData("CREATE TEMPORARY TABLE tt(x)")]
    [InlineData("CREATE TABLE temp.tt(x)")]
    [InlineData("CREATE TEMP TABLE IF NOT EXISTS t(x)")]
    [InlineData("CREATE TEMP VIEW tv AS SELECT 1")]
    [InlineData("CREATE TEMP TRIGGER ttr AFTER INSERT ON t BEGIN DELETE FROM t; END")]
    [InlineData("CREATE TRIGGER temp.ttr AFTER INSERT ON t BEGIN DELETE FROM t; END")]
    [InlineData("CREATE INDEX temp.ti ON t(a)")]
    [InlineData("DROP TABLE temp.t")]
    [InlineData("ALTER TABLE temp.t ADD COLUMN b")]
    [InlineData("CREATE VIEW temp.tv AS SELECT 1")]
    [InlineData("CREATE VIRTUAL TABLE temp.tv USING fts5(a)")]
    [InlineData("DROP INDEX temp.ti")]
    [InlineData("DROP TRIGGER temp.ttr")]
    public void TempObjects_AreRejectedAndNeverPersisted(string sql)
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            const string catalog = "t,ti,ttr";
            using (connection)
            {
                DbHelper.Exec(connection, "CREATE TABLE t(a)");
                DbHelper.Exec(connection, "CREATE INDEX ti ON t(a)");
                DbHelper.Exec(connection, "CREATE TRIGGER ttr AFTER DELETE ON t BEGIN SELECT 1; END");
                var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, sql));
                Assert.Equal(ResultCode.Error, error.ResultCode);
                Assert.Contains("temp", error.Message, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(catalog, DbHelper.Scalar(connection, "SELECT group_concat(name) FROM satsavi_master"));
                Assert.Equal("1", DbHelper.Scalar(connection, "SELECT count(*) FROM pragma_table_info('t')"));
                DbHelper.Exec(connection, "INSERT INTO t VALUES (1)");
            }

            using var reopened = DbHelper.OpenFile(path);
            Assert.Equal(catalog, DbHelper.Scalar(reopened, "SELECT group_concat(name) FROM satsavi_master"));
            Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Theory]
    [InlineData("CREATE TEMP INDEX ti ON t(a)")]
    [InlineData("CREATE TEMP VIRTUAL TABLE tv USING fts5(a)")]
    public void TempIndexAndVirtualTable_AreSyntaxErrorsLikeSqlite(string sql)
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE t(a)");
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, sql));
        Assert.StartsWith("Parse error", error.Message, StringComparison.Ordinal);
        Assert.Equal("t", DbHelper.Scalar(connection, "SELECT group_concat(name) FROM satsavi_master"));
    }
}
