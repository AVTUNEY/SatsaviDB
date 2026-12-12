using Xunit;

namespace SatsaviDB.Tests;

public sealed class GeneratedColumnParseDifferentialTests
{
    [Theory]
    [InlineData("CREATE TABLE g(a INT, b TEXT AS (a * 2))")]
    [InlineData("CREATE TABLE g(a INT, b INT AS (a * 2) VIRTUAL)")]
    [InlineData("CREATE TABLE g(a INT, b INT AS (a * 2) STORED)")]
    [InlineData("CREATE TABLE g(a INT, b INT GENERATED ALWAYS AS (a * 2) STORED)")]
    [InlineData("CREATE TABLE g(a INT, b INT GENERATED AS (a * 2))")]
    [InlineData("CREATE TABLE g(a INT, b AS (a * 2))")]
    [InlineData("CREATE TABLE g(a INT, b INT NOT NULL AS (a * 2))")]
    [InlineData("CREATE TABLE g(a INT, b INT AS (a * 2) NOT NULL COLLATE NOCASE)")]
    [InlineData("CREATE TABLE g(a INT, b INT CONSTRAINT gen AS (a * 2) VIRTUAL)")]
    public void GeneratedColumnFormsParseAndCompute(string ddl)
    {
        using var pair = new SqliteDifferentialPair();
        pair.Exec(ddl, "INSERT INTO g(a) VALUES (3), (5)");
        pair.AssertSameRows("SELECT a, b, typeof(b) FROM g ORDER BY a");
        pair.AssertSameRows("SELECT a FROM g WHERE b = 10");
        pair.Reopen();
        pair.AssertSameRows("SELECT a, b, typeof(b) FROM g ORDER BY a");
    }

    [Fact]
    public void CatalogKeepsTheShortForm()
    {
        using var pair = new SqliteDifferentialPair();
        pair.Exec("CREATE TABLE g(a INT, b TEXT AS (a * 2), c INT AS (a + 1) STORED)");
        Assert.Equal(
            "CREATE TABLE g(a INT, b TEXT AS (a * 2), c INT AS (a + 1) STORED)",
            DbHelper.Scalar(pair.Satsavi, "SELECT sql FROM satsavi_master WHERE name = 'g'"));
    }

    [Theory]
    [InlineData("CREATE TABLE g(a, b AS a)")]
    [InlineData("CREATE TABLE g(a, b GENERATED ALWAYS (a))")]
    public void MalformedGeneratedColumnsFail(string ddl)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.SqliteError(ddl);
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(harness.Satsavi, ddl));
    }
}
