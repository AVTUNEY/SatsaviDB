using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WindowDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _pair = new();

    public WindowDifferentialTests()
    {
        _pair.Exec(
            "CREATE TABLE wd(id INTEGER PRIMARY KEY, g, v)",
            "INSERT INTO wd VALUES (1,1,30),(2,1,10),(3,2,20),(4,2,20),(5,NULL,5),(6,1,NULL)");
    }

    public void Dispose() => _pair.Dispose();

    [Theory]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g) FROM wd ORDER BY id")]
    [InlineData("SELECT id, count(*) OVER (PARTITION BY g) FROM wd ORDER BY id")]
    [InlineData("SELECT id, count(v) OVER (PARTITION BY g) FROM wd ORDER BY id")]
    [InlineData("SELECT id, max(v) OVER (PARTITION BY g), min(v) OVER (PARTITION BY g) FROM wd ORDER BY id")]
    [InlineData("SELECT id, avg(v) OVER (PARTITION BY g) FROM wd ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER () FROM wd ORDER BY id")]
    [InlineData("SELECT id, v, sum(v) OVER () FROM wd ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (), count(*) OVER () FROM wd")]
    [InlineData("SELECT id, avg(v) OVER () FROM wd ORDER BY id")]
    [InlineData("SELECT id, v, sum(v) OVER (ORDER BY v) FROM wd WHERE v IS NOT NULL ORDER BY id")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g ORDER BY id) FROM wd ORDER BY id")]
    [InlineData("SELECT id, avg(v) OVER (ORDER BY id) FROM wd ORDER BY id")]
    [InlineData("SELECT id, avg(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM wd ORDER BY id")]
    [InlineData("SELECT id, rank() OVER (ORDER BY v), dense_rank() OVER (ORDER BY v) FROM wd ORDER BY id")]
    [InlineData("SELECT id, count(v) OVER (PARTITION BY g RANGE BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM wd ORDER BY id")]
    [InlineData("SELECT g, sum(v) OVER (PARTITION BY g) FROM wd ORDER BY g, id")]
    public void WindowFunctions_MatchSqlite(string sql)
    {
        if (sql.Contains("ORDER BY id", StringComparison.Ordinal) || sql.Contains("ORDER BY g, id", StringComparison.Ordinal))
            _pair.AssertSameRows(sql);
        else
            _pair.AssertSameRowsUnordered(sql);
    }

    [Theory]
    [InlineData("SELECT id, row_number() OVER (ORDER BY v, id), row_number() OVER (ORDER BY id DESC) FROM wd")]
    [InlineData("SELECT id, sum(v) OVER (PARTITION BY g), row_number() OVER (ORDER BY id) FROM wd")]
    [InlineData("SELECT id, lag(v) OVER (ORDER BY id), sum(v) OVER () FROM wd")]
    public void DifferentWindowOrderings_FailInsteadOfReturningWrongValues(string sql)
    {
        var error = Assert.ThrowsAny<SatsaviException>(() => _pair.QuerySatsavi(sql));
        Assert.Contains("window functions", error.Message, StringComparison.Ordinal);
    }
}
