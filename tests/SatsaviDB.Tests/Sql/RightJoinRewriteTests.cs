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
    [InlineData("SELECT * FROM ra JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id ORDER BY rc.id, ra.id")]
    [InlineData("SELECT ra.name AS q, rc.name FROM ra LEFT JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id ORDER BY q, rc.name")]
    [InlineData("SELECT count(*), count(ra.id), count(rc.id) FROM ra JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id")]
    [InlineData("SELECT rc.name, group_concat(ra.name) FROM ra JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id GROUP BY rc.name ORDER BY rc.name")]
    [InlineData("SELECT ra.id, rc.id FROM ra JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id WHERE ra.id IS NULL ORDER BY rc.id")]
    [InlineData("SELECT ra.name, rb.name, rc.name, d.name FROM ra JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id LEFT JOIN ra d ON d.id = rc.id - 99 ORDER BY rc.id, ra.name")]
    [InlineData("SELECT ra.name, rc.name FROM ra, rb RIGHT JOIN rc ON rc.bid = rb.id AND rb.aid = ra.id ORDER BY rc.name, ra.name")]
    [InlineData("SELECT rc.* FROM ra JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id ORDER BY rc.id")]
    [InlineData("SELECT ra.id, rb.id, rc.id, e.id FROM ra JOIN rb ON rb.aid = ra.id RIGHT JOIN rc ON rc.bid = rb.id RIGHT JOIN rb e ON e.id = rc.bid ORDER BY e.id, rc.id")]
    public void RightJoinAfterAnotherJoin_MatchesSqlite(string sql)
    {
        if (sql.Contains("ORDER BY", StringComparison.Ordinal))
            _pair.AssertSameRows(sql);
        else
            _pair.AssertSameRowsUnordered(sql);
    }

    [Theory]
    [InlineData("SELECT t.id, f.rowid FROM t LEFT JOIN f ON f.rowid = t.id AND f MATCH 'apple' ORDER BY t.id")]
    [InlineData("SELECT t.id, f.body FROM t LEFT JOIN f ON f MATCH 'apple' AND f.rowid = t.id ORDER BY t.id")]
    [InlineData("SELECT t.id, f.rowid FROM t LEFT JOIN f ON f.rowid = t.id AND f = 'apple' ORDER BY t.id")]
    [InlineData("SELECT t.id, f.body FROM t LEFT JOIN f ON f.body MATCH 'banana' AND f.rowid = t.id ORDER BY t.id")]
    [InlineData("SELECT t.id, f.rowid FROM t LEFT JOIN f ON f.rowid = t.id AND f.body = 'apple pie'")]
    [InlineData("SELECT t.id, count(f.rowid) FROM t LEFT JOIN f ON f MATCH 'apple' GROUP BY t.id ORDER BY t.id")]
    [InlineData("SELECT t.id, u.rowid FROM t LEFT JOIN u ON u.rowid = t.id AND u.x = 'q' ORDER BY t.id")]
    [InlineData("SELECT u.oid, t.k FROM t LEFT JOIN u ON u.oid = t.id AND u.x = 'q'")]
    public void LeftJoinWithFtsOrRowidConditions_MatchesSqlite(string sql)
    {
        _pair.Exec(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, k)",
            "INSERT INTO t VALUES(1, 'a'), (2, 'b'), (3, 'c')",
            "CREATE TABLE u(id INTEGER PRIMARY KEY, x)",
            "INSERT INTO u VALUES(1, 'q'), (2, 'r'), (3, 'q')",
            "CREATE VIRTUAL TABLE f USING fts5(body)",
            "INSERT INTO f(rowid, body) VALUES(1, 'apple pie'), (2, 'banana split'), (3, 'apple tart')");
        if (sql.Contains("ORDER BY", StringComparison.Ordinal))
            _pair.AssertSameRows(sql);
        else
            _pair.AssertSameRowsUnordered(sql);
    }
}
