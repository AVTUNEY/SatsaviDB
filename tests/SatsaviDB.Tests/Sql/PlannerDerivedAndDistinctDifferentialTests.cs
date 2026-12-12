using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PlannerDerivedAndDistinctDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public PlannerDerivedAndDistinctDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE g(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, n)",
            "INSERT INTO g VALUES (1, 1, 1, 12), (2, 1, 2, 12.0), (3, 2, 2, '12'), (4, 2, NULL, 13), (5, NULL, NULL, 12.5), (6, 1, 1, NULL), (7, 3, 3, -0.0), (8, 3, 4, 0)",
            "CREATE TABLE c(id INTEGER PRIMARY KEY, name TEXT COLLATE NOCASE, r TEXT COLLATE RTRIM, b TEXT)",
            "INSERT INTO c VALUES (1, 'Abc', 'x ', 'Abc'), (2, 'abc', 'x', 'abc'), (3, 'ABD', 'y  ', 'ABD'), (4, NULL, NULL, NULL), (5, 'abd', 'y', 'abd')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT count(*) FROM (SELECT DISTINCT a FROM g)")]
    [InlineData("SELECT count(*) FROM (SELECT a FROM g GROUP BY a)")]
    [InlineData("SELECT count(*) FROM (SELECT a, count(*) FROM g GROUP BY a)")]
    [InlineData("SELECT count(*), sum(a) FROM (SELECT DISTINCT a FROM g)")]
    [InlineData("SELECT count(*) FROM (SELECT DISTINCT a, b FROM g)")]
    [InlineData("SELECT count(*) FROM (SELECT a FROM g LIMIT 2)")]
    [InlineData("SELECT count(*) FROM (SELECT a FROM g ORDER BY a LIMIT 3 OFFSET 2)")]
    [InlineData("SELECT max(c) FROM (SELECT a, count(*) AS c FROM g GROUP BY a HAVING count(*) > 1)")]
    [InlineData("SELECT x + 1 FROM (SELECT count(*) AS x FROM g)")]
    [InlineData("SELECT count(*) FROM (SELECT a FROM g)")]
    public void AggregatesOverReshapedDerivedTables_MatchSqlite(string sql)
    {
        _db.AssertSameRows(sql);
        _db.Exec("CREATE INDEX g_a ON g(a)");
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT * FROM g ORDER BY 2, 1")]
    [InlineData("SELECT * FROM g WHERE id > 0 ORDER BY 2 DESC, 1")]
    [InlineData("SELECT * FROM (SELECT a AS x, id FROM g) s ORDER BY 1, 2")]
    [InlineData("SELECT * FROM (SELECT a AS x, id FROM g WHERE id > 0) s ORDER BY 1 DESC, 2")]
    [InlineData("SELECT s.* FROM (SELECT a + 1 AS x, id FROM g) s ORDER BY 1, 2")]
    [InlineData("SELECT g.*, 0 FROM g ORDER BY 3, 1")]
    public void OrdinalOrderByOverStar_MatchesSqlite(string sql)
    {
        _db.AssertSameRows(sql);
        _db.Exec("CREATE INDEX g_ab ON g(a, b)");
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT DISTINCT n FROM g ORDER BY 1")]
    [InlineData("SELECT DISTINCT n FROM g")]
    [InlineData("SELECT DISTINCT n * 1 FROM g ORDER BY 1")]
    [InlineData("SELECT DISTINCT a, n FROM g ORDER BY 1, 2")]
    [InlineData("SELECT DISTINCT name FROM c")]
    [InlineData("SELECT DISTINCT name FROM c ORDER BY 1")]
    [InlineData("SELECT DISTINCT r FROM c ORDER BY 1")]
    [InlineData("SELECT DISTINCT b FROM c ORDER BY 1")]
    [InlineData("SELECT DISTINCT b COLLATE NOCASE FROM c ORDER BY 1")]
    [InlineData("SELECT DISTINCT name, b FROM c ORDER BY 1, 2")]
    [InlineData("SELECT DISTINCT name FROM c LIMIT 1 OFFSET 1")]
    public void DistinctComparesValues_MatchesSqlite(string sql)
    {
        _db.AssertSameRowsUnordered(sql);
        _db.Exec("CREATE INDEX g_n ON g(n)", "CREATE INDEX c_b ON c(b)");
        _db.AssertSameRowsUnordered(sql);
    }
}
