using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class OrderByNullsAndCollationDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public OrderByNullsAndCollationDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a, v)",
            "INSERT INTO t VALUES (1, 1, 'b'), (2, NULL, 'A'), (3, 3, 'a'), (4, NULL, 'B'), (5, 0, NULL)",
            "CREATE INDEX t_a ON t(a)",
            "CREATE TABLE n(x TEXT COLLATE NOCASE, y TEXT)",
            "INSERT INTO n VALUES ('b', 'b'), ('A', 'A'), ('C', 'C'), ('d', 'd')",
            "CREATE VIEW nv AS SELECT x FROM n");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT a FROM t ORDER BY a NULLS LAST")]
    [InlineData("SELECT a FROM t ORDER BY a DESC NULLS FIRST")]
    [InlineData("SELECT a FROM t ORDER BY a NULLS FIRST")]
    [InlineData("SELECT a FROM t ORDER BY a DESC NULLS LAST")]
    [InlineData("SELECT id FROM t ORDER BY a NULLS LAST, id DESC")]
    [InlineData("SELECT a FROM t ORDER BY a NULLS LAST LIMIT 2 OFFSET 2")]
    [InlineData("SELECT a AS q FROM t ORDER BY q DESC NULLS FIRST LIMIT 3")]
    [InlineData("SELECT a + 1 FROM t ORDER BY 1 NULLS LAST")]
    [InlineData("SELECT * FROM t ORDER BY 2 NULLS LAST, 1")]
    [InlineData("SELECT DISTINCT a FROM t ORDER BY a NULLS LAST")]
    [InlineData("SELECT a, count(*) FROM t GROUP BY a ORDER BY a NULLS LAST")]
    [InlineData("SELECT a, max(v) AS m FROM t GROUP BY a ORDER BY m DESC NULLS FIRST, a")]
    [InlineData("SELECT t.id, u.a FROM t JOIN t u ON u.id = t.id ORDER BY u.a NULLS LAST, t.id")]
    [InlineData("SELECT * FROM (SELECT a FROM t ORDER BY a DESC NULLS FIRST LIMIT 3)")]
    public void NullsPlacement_MatchesSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT a + 1 AS q FROM t ORDER BY q IS NULL, q")]
    [InlineData("SELECT id AS q FROM t ORDER BY abs(q - 2), q")]
    [InlineData("SELECT id % 2 AS q, sum(id) AS s FROM t GROUP BY q HAVING s > 4 AND q >= 0 ORDER BY s + q")]
    [InlineData("SELECT id + 1 AS q FROM t WHERE q > 2 AND q + 1 < 7 ORDER BY q")]
    [InlineData("SELECT v AS a, a AS v, id FROM t ORDER BY a IS NULL, a, id")]
    public void AliasesInsideExpressions_MatchSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT 'b' AS x UNION ALL SELECT 'A' UNION ALL SELECT 'a' UNION ALL SELECT 'B' ORDER BY x COLLATE NOCASE, x")]
    [InlineData("SELECT v FROM t UNION SELECT 'c' ORDER BY 1 COLLATE NOCASE DESC, 1")]
    [InlineData("SELECT a FROM t UNION ALL SELECT 7 ORDER BY a NULLS LAST")]
    [InlineData("SELECT a FROM t UNION ALL SELECT 7 ORDER BY 1 DESC NULLS FIRST LIMIT 3")]
    [InlineData("SELECT a FROM t UNION ALL SELECT 7 ORDER BY a NULLS LAST LIMIT 2 OFFSET 2")]
    [InlineData("SELECT v, a FROM t UNION ALL SELECT 'a', 9 ORDER BY v COLLATE NOCASE NULLS LAST, a DESC NULLS FIRST")]
    [InlineData("SELECT v FROM t EXCEPT SELECT 'a' ORDER BY v COLLATE NOCASE, v")]
    [InlineData("SELECT v FROM t INTERSECT SELECT v FROM t ORDER BY v COLLATE NOCASE, v")]
    [InlineData("SELECT x FROM n UNION ALL SELECT 'B' ORDER BY x, x COLLATE BINARY")]
    [InlineData("SELECT 'B' UNION ALL SELECT x FROM n ORDER BY 1, 1 COLLATE BINARY")]
    [InlineData("SELECT y FROM n UNION ALL SELECT 'B' COLLATE NOCASE ORDER BY 1")]
    [InlineData("SELECT x FROM (SELECT x FROM n) UNION ALL SELECT 'a' ORDER BY x, 1 COLLATE BINARY")]
    [InlineData("SELECT x FROM nv UNION ALL SELECT 'a' ORDER BY x, 1 COLLATE BINARY")]
    [InlineData("WITH c AS (SELECT x FROM n) SELECT x FROM c UNION ALL SELECT 'a' ORDER BY x, 1 COLLATE BINARY")]
    [InlineData("SELECT * FROM (SELECT 'b' AS x UNION ALL SELECT 'A' UNION ALL SELECT 'a' ORDER BY x COLLATE NOCASE, x)")]
    [InlineData("SELECT y AS q FROM n UNION ALL SELECT 'B' AS w ORDER BY w")]
    [InlineData("SELECT y || '' FROM n UNION ALL SELECT 'B' ORDER BY y || ''")]
    public void CompoundOrderBy_MatchesSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT y FROM n UNION ALL SELECT 'B' ORDER BY 2", "1st ORDER BY term out of range - should be between 1 and 1")]
    [InlineData("SELECT y FROM n UNION ALL SELECT 'B' ORDER BY 1, z", "2nd ORDER BY term does not match any column in the result set")]
    [InlineData("SELECT y FROM n UNION ALL SELECT 'B' ORDER BY upper(y)", "1st ORDER BY term does not match any column in the result set")]
    public void CompoundOrderBy_RejectsUnknownTerms(string sql, string message) => _db.AssertSameError(sql, message);

    [Theory]
    [InlineData("SELECT * FROM t UNION SELECT * FROM t ORDER BY id")]
    [InlineData("SELECT * FROM t UNION ALL SELECT * FROM t ORDER BY a NULLS LAST, id")]
    [InlineData("SELECT * FROM t UNION ALL SELECT * FROM t ORDER BY 3, 1")]
    [InlineData("SELECT t.* FROM t INTERSECT SELECT * FROM t ORDER BY id DESC")]
    [InlineData("SELECT * FROM t EXCEPT SELECT * FROM t WHERE id = 1 ORDER BY v")]
    [InlineData("SELECT * FROM (SELECT * FROM t UNION SELECT * FROM t) ORDER BY id")]
    [InlineData("SELECT *, 1 FROM t UNION SELECT *, 2 FROM t ORDER BY 1, 4")]
    [InlineData("SELECT id, * FROM t UNION SELECT 1, 2, 3, 4 ORDER BY v, 1")]
    public void CompoundOverStar_ReturnsEveryColumn(string sql) => _db.AssertSameRows(sql);

    [Fact]
    public void OrderingsSurviveViewsAndTriggers()
    {
        _db.ExecBoth(
            "CREATE VIEW ov AS SELECT id, a FROM t ORDER BY a DESC NULLS FIRST, id",
            "CREATE VIEW cv AS SELECT v FROM t UNION ALL SELECT 'c' ORDER BY v COLLATE NOCASE NULLS LAST, v",
            "CREATE TABLE log(n INTEGER PRIMARY KEY, x)",
            "CREATE TRIGGER tr AFTER DELETE ON n BEGIN " +
            "INSERT INTO log(x) SELECT a FROM t ORDER BY a NULLS LAST; " +
            "INSERT INTO log(x) SELECT v FROM t UNION ALL SELECT old.x ORDER BY v COLLATE NOCASE DESC NULLS FIRST, v; END",
            "DELETE FROM n WHERE x = 'd'",
            "INSERT INTO log(x) SELECT x FROM n UNION ALL SELECT 'q' ORDER BY 1");
        _db.AssertSameRows("SELECT * FROM ov");
        _db.AssertSameRows("SELECT * FROM cv");
        _db.AssertSameRows("SELECT * FROM log ORDER BY n");
    }
}
