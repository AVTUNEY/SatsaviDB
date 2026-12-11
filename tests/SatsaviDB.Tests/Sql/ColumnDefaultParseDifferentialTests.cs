using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ColumnDefaultParseDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public ColumnDefaultParseDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE d(id INTEGER PRIMARY KEY, a DEFAULT -3, b DEFAULT +3, c DEFAULT ( 1+2 ), e DEFAULT 'x', " +
            "f DEFAULT CURRENT_TIMESTAMP, g DEFAULT NULL, h DEFAULT TRUE, i DEFAULT FALSE, j DEFAULT -2.5, " +
            "k DEFAULT x'41', l DEFAULT 'it''s', m DEFAULT - 3, o DEFAULT -0x10, p DEFAULT 1e3, q DEFAULT (-3), " +
            "r DEFAULT -9223372036854775808, s TEXT DEFAULT 'y' /* note */ NOT NULL)",
            "INSERT INTO d(id) VALUES (1)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT a, typeof(a), b, typeof(b), c, e, g, h, typeof(h), i, j, hex(k), l, m, o, p, typeof(p), q, r, s FROM d")]
    [InlineData("SELECT f IS NOT NULL, length(f) FROM d")]
    [InlineData("SELECT name, dflt_value FROM pragma_table_info('d') ORDER BY cid")]
    public void SignedAndExpressionDefaults_MatchSqlite(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void AddColumnWithSignedDefault_MatchesSqlite()
    {
        _db.ExecBoth("ALTER TABLE d ADD COLUMN t DEFAULT -7", "ALTER TABLE d ADD COLUMN u DEFAULT +7");
        _db.AssertSameRows("SELECT t, typeof(t), u FROM d");
        _db.AssertSameRows("SELECT name, dflt_value FROM pragma_table_info('d') WHERE name IN ('t', 'u') ORDER BY cid");
    }

    [Fact]
    public void PragmaTableInfo_ReportsDefaultText()
    {
        var expected = _db.QuerySqlite("SELECT name, dflt_value FROM pragma_table_info('d') ORDER BY cid");
        var actual = DbHelper.Query(_db.Satsavi, "PRAGMA table_info(d)");
        Assert.Equal(expected.Count, actual.Count);
        for (int i = 0; i < expected.Count; i++)
        {
            Assert.Equal(expected[i][0], actual[i][1]);
            Assert.Equal(expected[i][1], actual[i][4]);
        }
    }
}
