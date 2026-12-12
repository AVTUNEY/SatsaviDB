using Xunit;

namespace SatsaviDB.Tests;

public sealed class AggregateDistinctDifferentialTests
{
    private static readonly string[] Setup =
    [
        "CREATE TABLE g(k, x, c TEXT COLLATE NOCASE)",
        "INSERT INTO g VALUES (1, 1, 'a'), (1, 1, 'A'), (2, 2, 'b'), (2, NULL, NULL), (1, 2, 'B'), " +
        "(2, 3, 'a'), (1, '1', 'c'), (2, 2.0, 'C')",
    ];

    [Theory]
    [InlineData("SELECT group_concat(DISTINCT x), json_group_array(DISTINCT x), count(DISTINCT x), sum(DISTINCT x) FROM g")]
    [InlineData("SELECT k, group_concat(DISTINCT x), json_group_array(DISTINCT x), min(DISTINCT x), max(DISTINCT x) FROM g GROUP BY k ORDER BY k")]
    [InlineData("SELECT group_concat(DISTINCT c), json_group_array(DISTINCT c), count(DISTINCT c) FROM g")]
    [InlineData("SELECT k, group_concat(DISTINCT c) FROM g GROUP BY k ORDER BY k")]
    [InlineData("SELECT group_concat(DISTINCT x) FROM g WHERE k = 1")]
    [InlineData("SELECT json_group_array(DISTINCT x) FROM g WHERE x > 5")]
    [InlineData("SELECT k FROM g GROUP BY k HAVING group_concat(DISTINCT x) = '1,2,1' ORDER BY k")]
    [InlineData("SELECT k, group_concat(DISTINCT x) || '!' FROM g GROUP BY k ORDER BY k")]
    [InlineData("SELECT group_concat(DISTINCT x) FROM (SELECT x FROM g ORDER BY x)")]
    [InlineData("SELECT group_concat(DISTINCT upper(c)), json_group_array(DISTINCT lower(c)) FROM g")]
    [InlineData("SELECT group_concat(DISTINCT x) FROM g WHERE k = 99")]
    public void DistinctAppliesToEverySingleArgumentAggregate(string sql)
    {
        using var pair = new SqliteDifferentialPair();
        pair.Exec(Setup);
        pair.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT string_agg(DISTINCT x, ',') FROM g")]
    [InlineData("SELECT group_concat(DISTINCT x, ';') FROM g")]
    [InlineData("SELECT json_group_object(DISTINCT x, x) FROM g")]
    public void DistinctWithSeveralArgumentsFails(string sql)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(Setup);
        harness.AssertSameError(sql, "DISTINCT aggregates must have exactly one argument");
    }

    [Theory]
    [InlineData("SELECT count(DISTINCT x) OVER () FROM g")]
    [InlineData("SELECT group_concat(DISTINCT x) OVER (ORDER BY k) FROM g")]
    public void DistinctWindowFunctionsFail(string sql)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(Setup);
        harness.AssertSameError(sql, "DISTINCT is not supported for window functions");
    }

    [Fact]
    public void DistinctStarIsASyntaxError()
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(Setup);
        Assert.Contains("near \"*\": syntax error", harness.SqliteError("SELECT count(DISTINCT *) FROM g"));
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(harness.Satsavi, "SELECT count(DISTINCT *) FROM g"));
        Assert.Contains("near \"*\": syntax error", error.Message);
    }
}
