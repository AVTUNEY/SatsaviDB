using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RowValueDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public RowValueDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a, b TEXT COLLATE NOCASE)",
            "INSERT INTO t VALUES (1, NULL, '2'), (2, 3, NULL), (3, 'x', 'Y'), (4, 3, 'y')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT (1,2)=(1,2), (1,2)=(1,3), (1,2)<>(1,2), (1,2)!=(1,3), (1,2)==(1,2)")]
    [InlineData("SELECT (1,2)<(1,3), (2,1)>(1,9), (1,2)<=(1,2), (1,2)>=(1,3), (1,2,3)<(1,2,4), (1,2,3)>=(1,2,4)")]
    [InlineData("SELECT (1,NULL)=(1,2), (1,NULL)=(2,2), (1,NULL)<(2,0), (1,NULL)<(1,0), (NULL,1)<(1,1), (1,NULL)<>(2,2)")]
    [InlineData("SELECT (1,2) IS (1,2), (1,NULL) IS (1,NULL), (1,NULL) IS NOT (1,2), (1,NULL) IS DISTINCT FROM (1,NULL)")]
    [InlineData("SELECT (1,2) BETWEEN (1,1) AND (1,3), (1,2) NOT BETWEEN (1,1) AND (1,3), (1,2) BETWEEN (1,3) AND (2,0)")]
    [InlineData("SELECT CASE (1,2) WHEN (1,1) THEN 'a' WHEN (1,2) THEN 'b' ELSE 'c' END, ((1,2)) = (1,2)")]
    [InlineData("SELECT (1,2) IN ((1,2),(3,4)), (1,3) IN ((1,2),(3,4)), (1,NULL) IN ((1,2),(3,4)), (1,2) NOT IN ((1,2)), (1,2) IN ()")]
    [InlineData("SELECT ('a' COLLATE NOCASE, 1) = ('A', 1), (1, 2) = (1, 2) AND (3, 4) = (3, 4), NOT (1, 2) = (1, 3)")]
    [InlineData("SELECT id FROM t WHERE (id, b) = (3, 'y') ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE (a, id) > (3, 2) ORDER BY id")]
    [InlineData("SELECT id, (a, b) <= (3, 'Y'), (b, a) >= ('y', 3) FROM t ORDER BY id")]
    [InlineData("SELECT (1, 2) = (SELECT 1, 2), (1, 2) < (SELECT 1, 3), (SELECT 1, 2) = (1, 2), (1, 2) = (SELECT 1, 2 WHERE 0)")]
    [InlineData("SELECT id, (id, a) = (SELECT id, a FROM t t2 WHERE t2.id = t.id) FROM t ORDER BY id")]
    public void RowComparisons_MatchSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT (1,2) IN (SELECT 1,2), (1,2) IN (VALUES (1,2),(3,4)), (1,3) IN (VALUES (1,2),(3,4)), (1,2) IN (SELECT 1,2 WHERE 0)")]
    [InlineData("SELECT (1,NULL) IN (SELECT id, b FROM t), (9,NULL) IN (SELECT id, b FROM t), (1,NULL) NOT IN (SELECT id, b FROM t WHERE 0)")]
    [InlineData("SELECT id FROM t WHERE (id, b) IN (SELECT id, b FROM t) ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE (id, b) NOT IN (SELECT id, b FROM t WHERE id = 1) ORDER BY id")]
    [InlineData("SELECT id, (id, b) IN (VALUES (1, '2'), (3, 'y'), (2, NULL)) FROM t ORDER BY id")]
    [InlineData("SELECT id, (a, b) IN (SELECT a, b FROM t t2 WHERE t2.id <> t.id) FROM t ORDER BY id")]
    public void RowIn_MatchesSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT (1,2)")]
    [InlineData("SELECT (1,2) = (1,2,3)")]
    [InlineData("SELECT (1,2) = 1")]
    [InlineData("SELECT -(1,2)")]
    [InlineData("SELECT (1,2) + 1")]
    [InlineData("SELECT (1,(2,3)) = (1,(2,3))")]
    [InlineData("SELECT max((1,2),(3,4))")]
    [InlineData("SELECT 1 IN ((1,2))")]
    [InlineData("SELECT (1,2) ISNULL")]
    [InlineData("SELECT id FROM t ORDER BY (id, a)")]
    public void MisusedRowValues_AreRejected(string sql)
    {
        Assert.Contains("row value misused", _db.SqliteError(sql), StringComparison.Ordinal);
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, sql));
        Assert.EndsWith("row value misused", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RowValues_SurviveViewsTriggersAndDml()
    {
        _db.ExecBoth(
            "CREATE VIEW v AS SELECT id, (id, b) >= (3, 'A') AS ge, (id, b) IN (VALUES (1, '2'), (3, 'y')) AS m FROM t",
            "CREATE TABLE log(x, y)",
            "CREATE TRIGGER tr AFTER INSERT ON t WHEN (new.id, new.a) > (4, 0) BEGIN " +
            "INSERT INTO log VALUES (new.id, (new.id, new.a) IN (SELECT id, a FROM t)); END",
            "INSERT INTO t VALUES (5, 1, 'p'), (6, NULL, 'q')",
            "DELETE FROM t WHERE (id, a) IN (VALUES (5, 1))",
            "UPDATE t SET a = 'updated' WHERE (id, b) = (4, 'Y')");
        _db.AssertSameRows("SELECT * FROM v ORDER BY id");
        _db.AssertSameRows("SELECT * FROM log ORDER BY x");
        _db.AssertSameRows("SELECT * FROM t ORDER BY id");
    }
}
