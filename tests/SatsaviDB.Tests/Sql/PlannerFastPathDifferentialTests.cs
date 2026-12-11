using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PlannerFastPathDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _pair = new();

    public PlannerFastPathDifferentialTests()
    {
        _pair.Exec(
            "CREATE TABLE ft(id INTEGER PRIMARY KEY, n, s, g, h)",
            "INSERT INTO ft VALUES " +
            "(1, 12, 'abc', 1, 1), (2, 13, 'Abd', 1, 2), (3, 25, 'ab~x', 2, 1), (4, NULL, 'xyz', 2, 2), " +
            "(5, NULL, NULL, NULL, 1), (6, 12.0, 'ABa', 1, 2), (7, 7, 'aBm', NULL, 1), (8, 30, 'abz', 3, 3), " +
            "(9, 123, 'b', 3, 3), (10, 124, 'abé', 1, 1)");
    }

    public void Dispose() => _pair.Dispose();

    [Theory]
    [InlineData("SELECT g FROM ft GROUP BY g, h ORDER BY g")]
    [InlineData("SELECT g FROM ft GROUP BY g, h")]
    [InlineData("SELECT h FROM ft GROUP BY g, h ORDER BY h")]
    [InlineData("SELECT g + 1 FROM ft GROUP BY g, h ORDER BY 1")]
    [InlineData("SELECT g FROM ft WHERE id > 1 GROUP BY g, h ORDER BY g")]
    [InlineData("SELECT g FROM ft GROUP BY g, h ORDER BY g LIMIT 3 OFFSET 1")]
    [InlineData("SELECT g, h FROM ft GROUP BY g, h, n ORDER BY g, h LIMIT 4 OFFSET 2")]
    [InlineData("SELECT g, h FROM ft GROUP BY h, g ORDER BY g, h")]
    [InlineData("SELECT g FROM ft GROUP BY g ORDER BY g")]
    [InlineData("SELECT g FROM ft GROUP BY g, h HAVING count(*) > 0 ORDER BY g")]
    [InlineData("SELECT a.g FROM ft a JOIN ft b ON a.id = b.id GROUP BY a.g, a.h ORDER BY 1")]
    public void GroupByWithoutAggregates_MatchesSqlite(string sql)
    {
        AssertWithAndWithoutIndexes(sql, "CREATE INDEX ft_g ON ft(g)", "CREATE INDEX ft_gh ON ft(g, h)");
    }

    [Theory]
    [InlineData("SELECT g, count(*) FROM ft GROUP BY g ORDER BY g")]
    [InlineData("SELECT g, sum(h) FROM ft GROUP BY g HAVING sum(h) > 0 ORDER BY g")]
    [InlineData("SELECT g, h, count(*) FROM ft GROUP BY g, h ORDER BY g, h")]
    [InlineData("SELECT g, h, count(*) FROM ft GROUP BY g, h ORDER BY g, h LIMIT 3 OFFSET 1")]
    [InlineData("SELECT g, count(*) FROM ft GROUP BY g ORDER BY g LIMIT 2 OFFSET 1")]
    [InlineData("SELECT g, sum(h) FROM ft GROUP BY g HAVING sum(h) > 1 ORDER BY g LIMIT 5 OFFSET 1")]
    public void GroupedAggregates_NullKeysAndOffset_MatchSqlite(string sql)
    {
        AssertWithAndWithoutIndexes(sql, "CREATE INDEX ft_g ON ft(g)", "CREATE INDEX ft_gh ON ft(g, h)");
    }

    [Theory]
    [InlineData("SELECT id FROM ft WHERE n <= 13 ORDER BY id")]
    [InlineData("SELECT id FROM ft WHERE n < 20")]
    [InlineData("SELECT id, n FROM ft WHERE n < 20 ORDER BY n, id")]
    [InlineData("SELECT id, n FROM ft WHERE n < 20 ORDER BY n DESC, id")]
    [InlineData("SELECT count(*) FROM ft WHERE n < 20")]
    [InlineData("SELECT count(*) FROM ft WHERE n <= 13")]
    [InlineData("SELECT sum(id) FROM ft WHERE n < 20")]
    [InlineData("SELECT count(*) FROM ft WHERE n = NULL")]
    [InlineData("SELECT id FROM ft WHERE n = NULL")]
    [InlineData("SELECT count(*) FROM ft WHERE n > NULL")]
    [InlineData("SELECT id FROM ft WHERE n < NULL")]
    [InlineData("SELECT id FROM ft WHERE n BETWEEN NULL AND 20")]
    [InlineData("SELECT id FROM ft WHERE n > 12 ORDER BY id")]
    [InlineData("SELECT count(*) FROM ft WHERE n > 12")]
    [InlineData("SELECT id, n FROM ft WHERE n <= 12 ORDER BY n DESC, id")]
    [InlineData("SELECT id FROM ft WHERE n < 'zz' ORDER BY id")]
    [InlineData("SELECT id FROM ft WHERE n = 12 AND s < 'b' ORDER BY id")]
    [InlineData("SELECT count(*) FROM ft WHERE g = 1 AND h < 2")]
    [InlineData("SELECT id FROM ft WHERE g = 1 AND h <= 1 ORDER BY id")]
    [InlineData("SELECT count(*) FROM ft WHERE id > NULL")]
    [InlineData("SELECT max(n), min(n) FROM ft WHERE n < 20")]
    [InlineData("SELECT a.id FROM ft a JOIN ft b ON a.id = b.id WHERE a.n < 20 ORDER BY a.id")]
    [InlineData("SELECT id FROM ft a WHERE n < 20 AND EXISTS (SELECT 1 FROM ft b WHERE b.id = a.id) ORDER BY id")]
    public void IndexRanges_ExcludeNullKeysAndNullBounds(string sql)
    {
        AssertWithAndWithoutIndexes(sql, "CREATE INDEX ft_n ON ft(n)", "CREATE INDEX ft_gh ON ft(g, h)");
    }

    [Theory]
    [InlineData("SELECT count(*) FROM ft WHERE n = ?1")]
    [InlineData("SELECT id FROM ft WHERE n = ?1 ORDER BY id")]
    [InlineData("SELECT count(*) FROM ft WHERE n < ?1")]
    [InlineData("SELECT id FROM ft WHERE n > ?1 ORDER BY id")]
    [InlineData("SELECT id FROM ft WHERE n >= ?1 AND n < 100 ORDER BY id")]
    [InlineData("SELECT count(*) FROM ft WHERE g = ?1 AND h < 3")]
    public void IndexSeeks_WithNullParameter_MatchSqlite(string sql)
    {
        _pair.Exec("CREATE INDEX ft_n ON ft(n)", "CREATE INDEX ft_gh ON ft(g, h)");
        foreach (object? value in new object?[] { null, 12L, 12.5, "zz" })
            _pair.AssertSameRows(sql, value);
    }

    [Fact]
    public void IndexRangeDml_DoesNotTouchNullKeys()
    {
        _pair.Exec(
            "CREATE INDEX ft_n ON ft(n)",
            "UPDATE ft SET h = 100 WHERE n < 13",
            "DELETE FROM ft WHERE n <= 12");
        _pair.AssertSameRows("SELECT id, n, h FROM ft ORDER BY id");
        _pair.AssertIntegrityOk();
    }

    [Fact]
    public void UpperBoundRange_IndexPathMatchesScanPath()
    {
        _pair.Exec("CREATE INDEX ft_n ON ft(n)");
        var indexed = _pair.QuerySatsavi("SELECT id FROM ft WHERE n < 20 ORDER BY id");
        var scanned = _pair.QuerySatsavi("SELECT id FROM ft WHERE +n < 20 ORDER BY id");
        Assert.True(SqliteDifferentialPair.RowsEqual(scanned, indexed));
    }

    [Theory]
    [InlineData("SELECT id FROM ft WHERE n IN (12, 12, 13) ORDER BY id")]
    [InlineData("SELECT id FROM ft WHERE n IN (12, 12, 13)")]
    [InlineData("SELECT id FROM ft WHERE n IN (12.0, 12) ORDER BY id")]
    [InlineData("SELECT count(*) FROM ft WHERE n IN (12, 12, 13)")]
    [InlineData("SELECT sum(id) FROM ft WHERE n IN (12, 12, 13)")]
    [InlineData("SELECT id FROM ft WHERE n IN (13, 12, 13) ORDER BY n DESC, id")]
    [InlineData("SELECT id FROM ft WHERE n IN (NULL, 12) ORDER BY id")]
    [InlineData("SELECT count(*) FROM ft WHERE n IN (NULL, 12, NULL)")]
    [InlineData("SELECT id FROM ft WHERE n = 12 OR n = 13 OR n = 12 ORDER BY id")]
    [InlineData("SELECT a.id FROM ft a JOIN ft b ON a.id = b.id WHERE a.n IN (12, 12, 13) ORDER BY 1")]
    [InlineData("SELECT a.n, count(*) FROM ft a JOIN ft b ON a.id = b.id WHERE a.n IN (12, 12, 13) GROUP BY a.n ORDER BY 1")]
    [InlineData("SELECT id FROM ft WHERE s IN ('b', 'b') ORDER BY id")]
    [InlineData("SELECT DISTINCT g FROM ft WHERE n IN (13, 12)")]
    [InlineData("SELECT DISTINCT g FROM ft WHERE g IN (3, 1) ORDER BY g")]
    [InlineData("SELECT DISTINCT g FROM ft WHERE g IN (3, 1, 3) ORDER BY g DESC")]
    [InlineData("SELECT DISTINCT h FROM ft WHERE g IN (3, 1)")]
    [InlineData("SELECT DISTINCT substr(s, 1, 1) FROM ft WHERE s LIKE 'ab%'")]
    public void InListIndexScans_DoNotRepeatRows(string sql)
    {
        AssertWithAndWithoutIndexes(sql, "CREATE INDEX ft_n ON ft(n)", "CREATE INDEX ft_s ON ft(s)", "CREATE INDEX ft_g ON ft(g)");
    }

    [Theory]
    [InlineData("SELECT id, n FROM ft WHERE n IN (13, 12, 7) ORDER BY n, id")]
    [InlineData("SELECT id, n FROM ft WHERE n IN (13, 12, 7) ORDER BY n DESC, id")]
    [InlineData("SELECT n FROM ft WHERE n IN (13, 12, 7) ORDER BY n LIMIT 2")]
    [InlineData("SELECT s FROM ft WHERE s LIKE 'ab%' ORDER BY s")]
    [InlineData("SELECT s FROM ft WHERE s LIKE 'ab%' ORDER BY s DESC")]
    [InlineData("SELECT s FROM ft WHERE s LIKE 'ab%' ORDER BY s LIMIT 2")]
    [InlineData("SELECT id, n FROM ft WHERE id % 2 = 0 ORDER BY n, id")]
    [InlineData("SELECT DISTINCT g FROM ft WHERE id % 2 = 0 ORDER BY g")]
    [InlineData("SELECT n FROM ft WHERE id IN (SELECT id FROM ft WHERE id > 3) ORDER BY n, id")]
    [InlineData("SELECT n FROM ft WHERE id IN (SELECT id FROM ft WHERE id > 3)")]
    [InlineData("SELECT DISTINCT g FROM ft WHERE id IN (SELECT id FROM ft WHERE id > 3) ORDER BY g")]
    [InlineData("SELECT g, id FROM ft WHERE g IN (3, 1) ORDER BY g, id")]
    [InlineData("SELECT g, h FROM ft WHERE g IN (3, 1, 2) ORDER BY g, h")]
    public void IndexScans_KeepRequestedOrderAndFilter(string sql)
    {
        AssertWithAndWithoutIndexes(sql, "CREATE INDEX ft_n ON ft(n)", "CREATE INDEX ft_s ON ft(s)", "CREATE INDEX ft_gh ON ft(g, h)");
    }

    [Theory]
    [InlineData("SELECT n, count(*) FROM ft WHERE n <> 12 GROUP BY n ORDER BY n")]
    [InlineData("SELECT n, count(*) FROM ft WHERE n > 12 GROUP BY n ORDER BY n")]
    [InlineData("SELECT n FROM ft WHERE n > 7 ORDER BY n, id")]
    [InlineData("SELECT n FROM ft WHERE n > 12 ORDER BY n DESC")]
    [InlineData("SELECT h, count(*) FROM ft WHERE g = 1 GROUP BY h ORDER BY h")]
    [InlineData("SELECT h FROM ft WHERE g = 1 ORDER BY h, id")]
    [InlineData("SELECT g, h FROM ft ORDER BY g, h, id")]
    public void DescendingIndexes_KeepRequestedOrder(string sql)
    {
        AssertWithAndWithoutIndexes(sql, "CREATE INDEX ft_nd ON ft(n DESC)", "CREATE INDEX ft_g_hd ON ft(g, h DESC)");
    }

    [Fact]
    public void InListIndexScan_MatchesScanPathOnSameData()
    {
        _pair.Exec("CREATE INDEX ft_n ON ft(n)");
        var indexed = _pair.QuerySatsavi("SELECT id FROM ft WHERE n IN (12, 12.0, 13, 13) ORDER BY id");
        var scanned = _pair.QuerySatsavi("SELECT id FROM ft WHERE +n IN (12, 12.0, 13, 13) ORDER BY id");
        Assert.True(SqliteDifferentialPair.RowsEqual(scanned, indexed));
    }

    private void AssertWithAndWithoutIndexes(string sql, params string[] indexes)
    {
        if (sql.Contains("ORDER BY", StringComparison.Ordinal))
            _pair.AssertSameRows(sql);
        else
            _pair.AssertSameRowsUnordered(sql);
        _pair.Exec(indexes);
        if (sql.Contains("ORDER BY", StringComparison.Ordinal))
            _pair.AssertSameRows(sql);
        else
            _pair.AssertSameRowsUnordered(sql);
    }
}
