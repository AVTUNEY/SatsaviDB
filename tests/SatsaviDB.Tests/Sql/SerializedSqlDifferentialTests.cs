using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SerializedSqlDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public SerializedSqlDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(a INTEGER, b TEXT)",
            "INSERT INTO t VALUES (1, 'xa'), (2, 'yb'), (3, 'xc'), (4, NULL)",
            "CREATE TABLE logt(v)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("CREATE VIEW v AS SELECT CAST(a AS TEXT) AS s FROM t", "SELECT s, typeof(s) FROM v ORDER BY s")]
    [InlineData("CREATE VIEW v AS SELECT a FROM t WHERE b NOT LIKE 'x%'", "SELECT a FROM v ORDER BY a")]
    [InlineData("CREATE VIEW v AS SELECT a FROM t WHERE a NOT IN (1, 3)", "SELECT a FROM v ORDER BY a")]
    [InlineData("CREATE VIEW v AS SELECT a FROM t WHERE a NOT BETWEEN 2 AND 3", "SELECT a FROM v ORDER BY a")]
    [InlineData("CREATE VIEW v AS SELECT a FROM t WHERE b NOT GLOB 'x*'", "SELECT a FROM v ORDER BY a")]
    [InlineData("CREATE VIEW v AS WITH w AS (SELECT a FROM t WHERE a > 1) SELECT a FROM w", "SELECT a FROM v ORDER BY a")]
    [InlineData("CREATE VIEW v AS SELECT count(DISTINCT b) AS n FROM t", "SELECT n FROM v")]
    [InlineData("CREATE VIEW v AS SELECT b FROM t WHERE b = 'XA' COLLATE NOCASE", "SELECT b FROM v")]
    public void ViewDefinitions_KeepTheirMeaning(string createView, string query)
    {
        _db.ExecBoth(createView);
        _db.AssertSameRows(query);
    }

    [Theory]
    [InlineData("SELECT CAST(a AS TEXT) FROM t UNION SELECT 'q' ORDER BY 1")]
    [InlineData("SELECT a FROM t WHERE b NOT LIKE 'x%' UNION SELECT 9 ORDER BY 1")]
    [InlineData("SELECT a FROM t WHERE a NOT IN (1, 2) INTERSECT SELECT a FROM t WHERE a NOT BETWEEN 1 AND 3 ORDER BY 1")]
    [InlineData("WITH x AS (SELECT a FROM t) SELECT a FROM x UNION ALL SELECT 2 ORDER BY 1")]
    [InlineData("WITH x AS (SELECT a FROM t WHERE a > 2) SELECT a FROM x UNION SELECT a FROM x EXCEPT SELECT 4 ORDER BY 1")]
    public void CompoundBranches_KeepTheirMeaning(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT a FROM t WHERE a IN (SELECT CAST(a AS INTEGER) FROM t WHERE b NOT LIKE 'x%') ORDER BY a")]
    [InlineData("SELECT a, (SELECT count(*) FROM t AS u WHERE u.b NOT LIKE 'x%') FROM t ORDER BY a")]
    [InlineData("SELECT a FROM t WHERE EXISTS (SELECT 1 FROM t AS u WHERE u.a NOT IN (1, 2, 3, 4)) ORDER BY a")]
    public void Subqueries_KeepTheirMeaning(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT a, b LIKE 'x%', b NOT LIKE 'x%', NOT (b LIKE 'x%'), b GLOB 'x*', b NOT GLOB 'x*' FROM t ORDER BY a")]
    [InlineData("SELECT a FROM t WHERE b NOT LIKE 'x%' ORDER BY a")]
    [InlineData("SELECT a FROM t WHERE NOT (b LIKE 'x%') ORDER BY a")]
    [InlineData("SELECT a FROM t WHERE b NOT GLOB 'x*' ORDER BY a")]
    [InlineData("SELECT NULL LIKE 'x', 'x' LIKE NULL, 'a' LIKE 'a' ESCAPE NULL, NULL GLOB 'x', 'x' GLOB NULL")]
    [InlineData("SELECT t.a, u.b LIKE 'x%', u.b NOT LIKE 'x%' FROM t LEFT JOIN t AS u ON u.a = t.a + 10 ORDER BY t.a")]
    public void PatternOperators_NegateAndPropagateNullLikeSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void TriggerBodyWithInsertSelect_Runs()
    {
        _db.ExecBoth(
            "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO logt SELECT NEW.a * 10; END",
            "INSERT INTO t VALUES (5, 'z')",
            "INSERT INTO t VALUES (6, 'w')");
        _db.AssertSameRows("SELECT v FROM logt ORDER BY v");
    }

    [Fact]
    public void TriggerBodyWithNegatedPredicates_Runs()
    {
        _db.ExecBoth(
            "CREATE TRIGGER tr AFTER INSERT ON t BEGIN DELETE FROM logt WHERE v NOT IN (1, 2) AND CAST(v AS TEXT) NOT LIKE '9%'; INSERT INTO logt VALUES (NEW.a); END",
            "INSERT INTO logt VALUES (1), (7), (99)",
            "INSERT INTO t VALUES (5, 'z')");
        _db.AssertSameRows("SELECT v FROM logt ORDER BY v");
    }
}
