using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class JoinUsingDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public JoinUsingDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t1(id INTEGER, x TEXT, k INTEGER)",
            "CREATE TABLE t2(id INTEGER, y TEXT, k INTEGER)",
            "CREATE TABLE t3(id INTEGER, z TEXT)",
            "INSERT INTO t1 VALUES (1, 'a', 10), (2, 'b', 20), (3, 'c', NULL)",
            "INSERT INTO t2 VALUES (1, 'p', 10), (1, 'q', 11), (4, 'r', 40), (3, 's', NULL)",
            "INSERT INTO t3 VALUES (1, 'z1'), (2, 'z2')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT t1.x, t2.y FROM t1 JOIN t2 USING (id) ORDER BY 1, 2")]
    [InlineData("SELECT * FROM t1 JOIN t2 USING (id) ORDER BY x, y")]
    [InlineData("SELECT id, x, y FROM t1 JOIN t2 USING (id) ORDER BY x, y")]
    [InlineData("SELECT t1.x, t2.y FROM t1 INNER JOIN t2 USING (id, k) ORDER BY 1, 2")]
    [InlineData("SELECT * FROM t1 JOIN t2 USING (id, k) ORDER BY x, y")]
    [InlineData("SELECT t1.x, t2.y FROM t1 LEFT JOIN t2 USING (id) ORDER BY 1, 2")]
    [InlineData("SELECT * FROM t1 LEFT JOIN t2 USING (id) ORDER BY x, y")]
    [InlineData("SELECT id, t2.id FROM t1 LEFT JOIN t2 USING (id) ORDER BY 1, 2")]
    [InlineData("SELECT * FROM t1 NATURAL JOIN t2 ORDER BY x, y")]
    [InlineData("SELECT t1.x, t2.y FROM t1 NATURAL JOIN t2 ORDER BY 1, 2")]
    [InlineData("SELECT * FROM t1 NATURAL LEFT JOIN t2 ORDER BY x, y")]
    [InlineData("SELECT * FROM t1 NATURAL JOIN t3 ORDER BY x")]
    [InlineData("SELECT count(*) FROM t1 JOIN t2 USING (id)")]
    [InlineData("SELECT x, z FROM t1 JOIN t3 USING (id) ORDER BY 1, 2")]
    [InlineData("SELECT y, z FROM t2 JOIN t3 USING (id) ORDER BY 1, 2")]
    [InlineData("SELECT * FROM t2 NATURAL JOIN t3 ORDER BY y")]
    [InlineData("SELECT x, (SELECT count(*) FROM t2 JOIN t3 USING (id)) FROM t1 ORDER BY x")]
    [InlineData("SELECT id FROM t1 JOIN t2 USING (id) WHERE id > 1 ORDER BY id")]
    public void UsingAndNaturalJoins_MatchSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void UsingJoinInsideView_MatchesSqlite()
    {
        _db.ExecBoth("CREATE VIEW vj AS SELECT x, y FROM t1 JOIN t2 USING (id)");
        _db.AssertSameRows("SELECT x, y FROM vj ORDER BY x, y");
    }

    [Theory]
    [InlineData("SELECT * FROM t1 JOIN t2 USING (nosuch)", "cannot join using column nosuch - column not present in both tables")]
    [InlineData("SELECT * FROM t1 JOIN t2 USING (x)", "cannot join using column x - column not present in both tables")]
    public void UsingUnknownColumn_FailsLikeSqlite(string sql, string expectedMessage)
    {
        _db.AssertSameError(sql, expectedMessage);
    }
}
