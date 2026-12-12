using Xunit;

namespace SatsaviDB.Tests;

public sealed class UpdateDeleteSemanticsTests
{
    [Fact]
    public void UpdateOfRowsWrittenBeforeAddColumn_MatchesSqlite()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a, b)",
            "INSERT INTO t VALUES(1, 'x'), (2, 'y')",
            "ALTER TABLE t ADD COLUMN c DEFAULT 7",
            "ALTER TABLE t ADD COLUMN d",
            "UPDATE t SET b = 'z' WHERE a = 1",
            "UPDATE t SET d = 9 WHERE a = 2",
            "SELECT a, b, c, d FROM t ORDER BY a",
            "UPDATE t SET c = c + 1",
            "UPDATE t SET b = 'w' WHERE rowid = 2",
            "SELECT a, b, c, d, typeof(c), typeof(d) FROM t ORDER BY a",
            "PRAGMA integrity_check");
    }

    [Fact]
    public void DeleteWithNonRowidFilter_DeletesEveryMatchingRow()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE r(x, y)",
            "INSERT INTO r VALUES(1, 'a'), (2, 'b'), (3, 'c'), (4, 'd'), (5, 'e'), (6, 'f')",
            "DELETE FROM r WHERE x > 1 AND x < 6",
            "SELECT x, y FROM r ORDER BY x",
            "INSERT INTO r SELECT x + 10, y FROM r",
            "DELETE FROM r WHERE y <> 'zz'",
            "SELECT count(*) FROM r",
            "PRAGMA integrity_check");
    }

    public static TheoryData<string, string[]> LimitCases => new()
    {
        { "DELETE FROM q ORDER BY x LIMIT 2 OFFSET 1", new[] { "1", "4", "5" } },
        { "DELETE FROM q LIMIT 1 OFFSET 1", new[] { "1", "3", "4", "5" } },
        { "DELETE FROM q ORDER BY x DESC LIMIT 1, 1", new[] { "1", "2", "3", "5" } },
        { "DELETE FROM q WHERE x > 1 LIMIT 2 OFFSET 2", new[] { "1", "2", "3" } },
        { "DELETE FROM q LIMIT -1", new string[0] },
        { "DELETE FROM q LIMIT 0", new[] { "1", "2", "3", "4", "5" } },
        { "UPDATE q SET x = x * 10 ORDER BY x LIMIT 1 OFFSET 1", new[] { "1", "3", "4", "5", "20" } },
        { "UPDATE q SET x = x * 10 LIMIT 2", new[] { "3", "4", "5", "10", "20" } },
        { "UPDATE q SET x = x * 10 WHERE x > 2 LIMIT 5 OFFSET 2", new[] { "1", "2", "3", "4", "50" } },
        { "UPDATE q SET x = -x LIMIT -1", new[] { "-5", "-4", "-3", "-2", "-1" } },
    };

    [Theory]
    [MemberData(nameof(LimitCases))]
    public void LimitAndOffset_FollowSqliteUpdateDeleteLimitBuild(string sql, string[] expected)
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE q(x)");
        DbHelper.Exec(connection, "INSERT INTO q VALUES(1), (2), (3), (4), (5)");

        DbHelper.Exec(connection, sql);

        Assert.Equal(expected, DbHelper.Column(connection, "SELECT x FROM q ORDER BY x").ToArray());
    }
}
