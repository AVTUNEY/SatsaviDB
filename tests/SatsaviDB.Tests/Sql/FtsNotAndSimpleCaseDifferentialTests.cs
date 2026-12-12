using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class FtsNotAndSimpleCaseDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public FtsNotAndSimpleCaseDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE VIRTUAL TABLE docs USING fts5(title, body)",
            "INSERT INTO docs VALUES ('a', 'hello world'), ('b', 'other world'), ('c', 'other thing'), ('d', 'hello other')",
            "CREATE TABLE v(id INTEGER PRIMARY KEY, x INTEGER, y INTEGER)",
            "INSERT INTO v VALUES (1, 1, 1), (2, NULL, NULL), (3, 2, NULL), (4, NULL, 3)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("other")]
    [InlineData("other NOT world")]
    [InlineData("hello OR other NOT world")]
    [InlineData("other AND hello NOT world")]
    [InlineData("other hello NOT world")]
    [InlineData("(hello OR other) NOT world")]
    [InlineData("other NOT world NOT thing")]
    [InlineData("other NOT (world OR thing)")]
    [InlineData("other NOT \"other thing\"")]
    public void FtsNot_MatchesSqlite(string query)
    {
        _db.AssertSameRows($"SELECT rowid FROM docs WHERE docs MATCH '{query}' ORDER BY rowid");
    }

    [Fact]
    public void FtsLeadingNot_FailsLikeSqlite()
    {
        const string sql = "SELECT rowid FROM docs WHERE docs MATCH 'NOT world'";
        const string expected = "fts5: syntax error near \"NOT\"";
        Assert.Contains(expected, _db.SqliteError(sql), StringComparison.Ordinal);
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, sql));
        Assert.Contains(expected, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void FtsMinusPrefix_IsAColumnFilterAsInSqlite()
    {
        SatsaviException error = Assert.Throws<SatsaviException>(
            () => DbHelper.Column(_db.Satsavi, "SELECT rowid FROM docs WHERE docs MATCH 'other -world' ORDER BY rowid"));
        Assert.Contains("no such column: world", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("SELECT CASE NULL WHEN NULL THEN 'match' ELSE 'no' END")]
    [InlineData("SELECT CASE 1 WHEN NULL THEN 'null' WHEN 1 THEN 'one' END, CASE NULL WHEN 1 THEN 'one' END")]
    [InlineData("SELECT id, CASE x WHEN y THEN 'eq' WHEN NULL THEN 'null' ELSE 'other' END FROM v ORDER BY id")]
    [InlineData("SELECT id, CASE x WHEN 1 THEN 'one' WHEN 2 THEN 'two' END FROM v ORDER BY id")]
    [InlineData("SELECT id FROM v WHERE CASE y WHEN x THEN 1 ELSE 0 END = 1 ORDER BY id")]
    public void SimpleCase_UsesEqualitySemantics(string sql)
    {
        _db.AssertSameRows(sql);
    }
}
