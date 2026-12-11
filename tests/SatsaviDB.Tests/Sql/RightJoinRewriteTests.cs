using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RightJoinRewriteTests : IDisposable
{
    private readonly SqliteDifferentialPair _pair = new();

    public RightJoinRewriteTests()
    {
        _pair.Exec(
            "CREATE TABLE ra(id INTEGER PRIMARY KEY, name)",
            "CREATE TABLE rb(id INTEGER PRIMARY KEY, aid, name)",
            "CREATE TABLE rc(id INTEGER PRIMARY KEY, bid, name)",
            "INSERT INTO ra VALUES (1,'a1'),(2,'a2')",
            "INSERT INTO rb VALUES (10,1,'b10'),(11,5,'b11'),(12,1,'b12')",
            "INSERT INTO rc VALUES (100,10,'c100'),(101,99,'c101')");
    }

    public void Dispose() => _pair.Dispose();

    [Theory]
    [InlineData("SELECT * FROM ra RIGHT JOIN rb ON rb.aid = ra.id ORDER BY rb.id")]
    [InlineData("SELECT * FROM ra RIGHT JOIN rb ON rb.aid = ra.id")]
    [InlineData("SELECT rb.*, ra.* FROM ra RIGHT JOIN rb ON rb.aid = ra.id ORDER BY rb.id")]
    [InlineData("SELECT ra.*, rb.name FROM ra RIGHT JOIN rb ON rb.aid = ra.id ORDER BY rb.id")]
    [InlineData("SELECT ra.id, ra.name, rb.id, rb.name FROM ra RIGHT JOIN rb ON rb.aid = ra.id ORDER BY rb.id")]
    [InlineData("SELECT ra.name, rb.name FROM ra RIGHT JOIN rb ON rb.aid = ra.id WHERE ra.id IS NULL")]
    [InlineData("SELECT count(*) FROM ra RIGHT JOIN rb ON rb.aid = ra.id")]
    [InlineData("SELECT ra.name, count(*) FROM ra RIGHT JOIN rb ON rb.aid = ra.id GROUP BY ra.name ORDER BY 1")]
    [InlineData("SELECT x.name, y.name FROM ra x RIGHT JOIN rb y ON y.aid = x.id ORDER BY y.id")]
    public void TwoTableRightJoin_MatchesSqlite(string sql)
    {
        if (sql.Contains("ORDER BY", StringComparison.Ordinal))
            _pair.AssertSameRows(sql);
        else
            _pair.AssertSameRowsUnordered(sql);
    }

    [Theory]
    [InlineData("SELECT ra.name, rb.name, rc.name FROM ra JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id")]
    [InlineData("SELECT * FROM ra LEFT JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id")]
    [InlineData("SELECT ra.name FROM ra RIGHT JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id")]
    public void RightJoinAfterAnotherJoin_FailsInsteadOfReturningWrongRows(string sql)
    {
        var error = Assert.ThrowsAny<SatsaviException>(() => _pair.QuerySatsavi(sql));
        Assert.Contains("RIGHT JOIN", error.Message, StringComparison.Ordinal);
    }
}
