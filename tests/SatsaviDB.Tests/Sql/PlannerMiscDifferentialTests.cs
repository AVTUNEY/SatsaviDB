using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PlannerMiscDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _pair = new();

    public PlannerMiscDifferentialTests()
    {
        _pair.Exec(
            "CREATE TABLE md(id INTEGER PRIMARY KEY, x TEXT, n INTEGER, y)",
            "INSERT INTO md VALUES (1,'a',123,'abq'),(2,'a',124,'ABq'),(3,'b',5,12),(4,'c',12,125)," +
            "(5,'ab~x',1,'ab'),(6,'abé',2,NULL),(7,'abc',3,'Abz'),(8,'b',5,'x')",
            "CREATE TABLE ml(k)",
            "CREATE TABLE mr(k)",
            "INSERT INTO ml VALUES (1),(2),(3)",
            "INSERT INTO mr VALUES (1.0),(1),(2.0),(3.5)");
    }

    public void Dispose() => _pair.Dispose();

    [Theory]
    [InlineData("SELECT DISTINCT x FROM md ORDER BY x LIMIT 10 OFFSET 1")]
    [InlineData("SELECT DISTINCT x FROM md WHERE id > 0 ORDER BY x LIMIT 2 OFFSET 1")]
    [InlineData("SELECT DISTINCT x FROM md WHERE n = 5")]
    public void DistinctWithOffset_SkipsDistinctRows(string sql)
    {
        _pair.AssertSameRows(sql);
        _pair.Exec("CREATE INDEX md_n ON md(n)");
        _pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT DISTINCT x FROM md LIMIT 10 OFFSET 1")]
    [InlineData("SELECT DISTINCT x FROM md WHERE id > 0 LIMIT 10 OFFSET 2")]
    [InlineData("SELECT DISTINCT x FROM md WHERE n > 2 LIMIT 10 OFFSET 1")]
    [InlineData("SELECT DISTINCT a.x FROM md a JOIN md b ON a.id = b.id LIMIT 10 OFFSET 1")]
    [InlineData("SELECT DISTINCT a.x FROM md a LEFT JOIN md b ON a.id = b.id + 100 LIMIT 10 OFFSET 2")]
    public void UnorderedDistinctWithOffset_ReturnsDistinctRowsAfterOffset(string sql)
    {
        foreach (bool indexed in new[] { false, true })
        {
            if (indexed)
                _pair.Exec("CREATE INDEX md_n ON md(n)");
            var expected = _pair.QuerySqlite(sql);
            var actual = _pair.QuerySatsavi(sql);
            Assert.Equal(expected.Count, actual.Count);
            var seen = new System.Collections.Generic.HashSet<string>();
            foreach (var row in actual)
                Assert.True(seen.Add(string.Join(",", row)), sql);
        }
    }

    [Theory]
    [InlineData("SELECT x FROM md WHERE x LIKE 'ab%' ORDER BY x")]
    [InlineData("SELECT n FROM md WHERE n LIKE '12%' ORDER BY n")]
    [InlineData("SELECT y FROM md WHERE y LIKE '12%' ORDER BY y")]
    [InlineData("SELECT y FROM md WHERE y LIKE 'ab%' ORDER BY y")]
    [InlineData("SELECT count(*) FROM md WHERE x LIKE 'ab%'")]
    [InlineData("SELECT x, count(*) FROM md WHERE x LIKE 'ab%' GROUP BY x ORDER BY x")]
    public void LikePrefix_MatchesSqliteInBothLikeModes(string sql)
    {
        foreach (string mode in new[] { "0", "1" })
        {
            _pair.Exec($"PRAGMA case_sensitive_like = {mode}");
            _pair.AssertSameRows(sql);
        }

        _pair.Exec("CREATE INDEX md_x ON md(x)", "CREATE INDEX md_n ON md(n)", "CREATE INDEX md_y ON md(y)");
        foreach (string mode in new[] { "0", "1" })
        {
            _pair.Exec($"PRAGMA case_sensitive_like = {mode}");
            _pair.AssertSameRows(sql);
        }
    }

    [Theory]
    [InlineData("SELECT ml.k, mr.k FROM ml JOIN mr ON ml.k = mr.k ORDER BY 1, 2")]
    [InlineData("SELECT count(*) FROM ml JOIN mr ON ml.k = mr.k")]
    [InlineData("SELECT ml.k, mr.k FROM ml LEFT JOIN mr ON ml.k = mr.k ORDER BY 1, 2")]
    public void HashJoin_TreatsEqualIntegerAndRealKeysAsEqual(string sql)
    {
        _pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x < 100 LIMIT 5) SELECT max(x) FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x < 100 LIMIT 5) SELECT x FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x < 100 LIMIT 5) SELECT sum(x) FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x < 100 LIMIT 0) SELECT count(*) FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c LIMIT 7) SELECT x FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x < 10) SELECT max(x) FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x <= 10) SELECT sum(x) FROM c")]
    public void RecursiveCounterCtes_MatchSqlite(string sql)
    {
        _pair.AssertSameRows(sql);
    }
}
