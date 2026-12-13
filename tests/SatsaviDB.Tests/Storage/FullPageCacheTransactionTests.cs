using Xunit;

namespace SatsaviDB.Tests;

public sealed class FullPageCacheTransactionTests
{
    [Theory]
    [InlineData("delete", 3_500, "DELETE FROM t WHERE a % 5 <> 0", 40)]
    [InlineData("wal", 3_500, "DELETE FROM t WHERE a % 5 <> 0", 40)]
    [InlineData("delete", 9_000, "DELETE FROM t WHERE a % 5 <> 0", 40)]
    [InlineData("wal", 1_700, "DELETE FROM t WHERE a % 5 <> 0", 40)]
    [InlineData("delete", 3_500, "UPDATE t SET b = 'new ' || b, c = -c WHERE a % 3 = 0", 200)]
    [InlineData("wal", 3_500, "UPDATE t SET a = a + 1000 WHERE a % 3 = 0", 200)]
    [InlineData("wal", 9_000, "UPDATE t SET c = c + 1000", 200)]
    public void ChangesBeyondTheCacheSizeKeepTablesAndIndexesInStep(
        string journalMode, int width, string change, int expectedRows)
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, $"PRAGMA journal_mode = {journalMode}");
        DbHelper.Exec(connection, "PRAGMA cache_size = 8");
        DbHelper.Exec(connection, "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT, c INTEGER)");
        DbHelper.Exec(connection, $"INSERT INTO t SELECT x, printf('%0*d', {width} - (x % 7) * 100, x), x * 10 FROM (" +
            "WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n WHERE x < 200) SELECT x FROM n)");
        DbHelper.Exec(connection, "CREATE INDEX t_b ON t(b)");
        DbHelper.Exec(connection, "CREATE INDEX t_c ON t(c, b)");
        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));

        DbHelper.Exec(connection, change);

        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
        Assert.Equal(expectedRows.ToString(), DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
        Assert.Equal(expectedRows, DbHelper.Query(connection, "SELECT a FROM t INDEXED BY t_b WHERE b > ''").Count);
        Assert.Equal(
            DbHelper.Column(connection, "SELECT a || ':' || b || ':' || c FROM t NOT INDEXED ORDER BY a"),
            DbHelper.Column(connection, "SELECT a || ':' || b || ':' || c FROM t INDEXED BY t_c WHERE c > -100000 ORDER BY a"));
    }
}
