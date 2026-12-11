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
