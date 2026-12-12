using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class LexicalAndOperatorDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public LexicalAndOperatorDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a, b)",
            "INSERT INTO t VALUES (1, NULL, 2), (2, 3, NULL), (3, 'x', 'y'), (4, 1, 1), (5, 0, 0)");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("CREATE TABLE d(a, a)", "a")]
    [InlineData("CREATE TABLE d(a, A)", "A")]
    [InlineData("CREATE TABLE d(a, \"a\")", "a")]
    [InlineData("CREATE TABLE d(a INTEGER PRIMARY KEY, b, c, B TEXT)", "B")]
    [InlineData("CREATE TEMP TABLE d(a, a)", "a")]
    [InlineData("CREATE TABLE IF NOT EXISTS d(a, a)", "a")]
    [InlineData("CREATE TABLE d(a, b AS (a + 1), b)", "b")]
    [InlineData("ALTER TABLE t ADD COLUMN A", "A")]
    [InlineData("ALTER TABLE t ADD COLUMN \"B\" TEXT DEFAULT 'x'", "B")]
    public void DuplicateColumnNames_AreRejected(string sql, string column)
    {
        _db.AssertSameError(sql, $"duplicate column name: {column}");
        Assert.Equal("0", DbHelper.Scalar(_db.Satsavi, "SELECT count(*) FROM satsavi_master WHERE name = 'd'"));
        _db.AssertSameRows("SELECT * FROM t ORDER BY id");
    }

    [Fact]
    public void DuplicateColumnNames_OfAnExistingTableOrSelect_AreNotReported()
    {
        _db.ExecBoth("CREATE TABLE IF NOT EXISTS t(a, a)", "CREATE TABLE d AS SELECT a, a FROM t WHERE id < 3");
        _db.AssertSameRows("SELECT * FROM d");
    }

    [Theory]
    [InlineData("SELECT 'abc")]
    [InlineData("SELECT 'it''s")]
    [InlineData("SELECT '")]
    [InlineData("SELECT \"abc")]
    [InlineData("SELECT `abc")]
    [InlineData("SELECT [abc")]
    [InlineData("SELECT x'12")]
    [InlineData("SELECT id FROM t WHERE b = 'y")]
    [InlineData("INSERT INTO t VALUES (9, 'a, 1)")]
    [InlineData("CREATE TABLE zz(\"a)")]
    [InlineData("SELECT 1 AS 'x")]
    [InlineData("SELECT @")]
    [InlineData("SELECT 1 ! 2")]
    [InlineData("SELECT 12abc")]
    [InlineData("SELECT 0xg")]
    [InlineData("SELECT 1 ^ 2")]
    public void UnrecognizedTokens_AreRejected(string sql)
    {
        string sqliteMessage = _db.SqliteError(sql);
        int start = sqliteMessage.IndexOf("unrecognized token", StringComparison.Ordinal);
        Assert.True(start > 0, sqliteMessage);
        string expected = sqliteMessage[start..sqliteMessage.LastIndexOf('\'')];

        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, sql));
        Assert.EndsWith(expected, error.Message, StringComparison.Ordinal);
        Assert.Equal(ResultCode.Error, error.ResultCode);
        _db.AssertSameRows("SELECT count(*) FROM t");
    }

    [Fact]
    public void UnterminatedLiteral_InAScript_ExecutesNothing()
    {
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(_db.Satsavi, "DELETE FROM t; INSERT INTO t VALUES (7, 'a"));
        Assert.Equal("5", DbHelper.Scalar(_db.Satsavi, "SELECT count(*) FROM t"));
    }

    [Theory]
    [InlineData("SELECT id, a NOT NULL, a NOTNULL, a IS NOT NULL FROM t ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE a NOT NULL AND b NOT NULL ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE NOT a NOT NULL ORDER BY id")]
    [InlineData("SELECT a NOT NULL NOT NULL, a = 3 NOT NULL, a || 'x' NOT NULL, a COLLATE NOCASE NOT NULL FROM t ORDER BY id")]
    [InlineData("SELECT 1 + NULL NOT NULL, 1 + NULL ISNULL, 1 + NULL NOTNULL, - 1 NOT NULL")]
    [InlineData("SELECT CASE WHEN a NOT NULL THEN 'set' ELSE 'null' END AS q FROM t ORDER BY q, id")]
    [InlineData("SELECT id, count(a) FILTER (WHERE b NOT NULL) FROM t GROUP BY id HAVING max(a) NOT NULL ORDER BY id")]
    public void NotNullOperator_MatchesSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT a NOT b FROM t", "b")]
    [InlineData("SELECT 1 NOT 2", "2")]
    public void PostfixNot_WithoutAnOperator_IsASyntaxError(string sql, string near)
    {
        Assert.Contains($"near \"{near}\": syntax error", _db.SqliteError(sql), StringComparison.Ordinal);
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, sql));
        Assert.EndsWith($"near \"{near}\": syntax error", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void NotNullOperator_SurvivesSchemaObjects()
    {
        _db.ExecBoth(
            "CREATE TABLE c(a CHECK (a NOT NULL), b DEFAULT 5 NOT NULL, g AS (a NOT NULL))",
            "INSERT INTO c(a) VALUES (1)",
            "CREATE INDEX c_a ON c(a) WHERE a NOT NULL",
            "CREATE VIEW v AS SELECT id, a NOT NULL AS present FROM t WHERE b NOT NULL",
            "CREATE TABLE log(x, y)",
            "CREATE TRIGGER tr AFTER INSERT ON t WHEN new.a NOT NULL BEGIN INSERT INTO log SELECT new.id, new.b NOT NULL; END",
            "INSERT INTO t VALUES (10, 1, NULL), (11, NULL, 1), (12, 2, 2)");
        _db.AssertSameRows("SELECT * FROM c WHERE a NOT NULL");
        _db.AssertSameRows("SELECT * FROM v ORDER BY id");
        _db.AssertSameRows("SELECT * FROM log ORDER BY x");
        _db.SqliteError("INSERT INTO c(a) VALUES (NULL)");
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(_db.Satsavi, "INSERT INTO c(a) VALUES (NULL)"));
    }

    [Theory]
    [InlineData("SELECT NOT 1 = 2, NOT 1 IN (2), NOT NULL IS NULL, NOT 1 < 0, NOT 0 + 1, NOT 0 AND 0, NOT 1 OR 1")]
    [InlineData("SELECT id FROM t WHERE NOT a = 3 ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE NOT a IS NULL ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE NOT a LIKE 'x' AND b NOT NULL ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE NOT a BETWEEN 1 AND 2 ORDER BY id")]
    [InlineData("SELECT NOT EXISTS (SELECT 1) IS NULL, NOT EXISTS (SELECT 1 WHERE 0)")]
    [InlineData("SELECT 1 = NOT 2, 1 + NOT 0, 1 = NOT 2 = 3, - NOT 0")]
    [InlineData("SELECT 1 < 2 = 1, 1 = 2 < 3, 2 > 1 IS 1, 1 IS 2 < 3, 3 > 2 > 1, 1 <> 2 < 1")]
    [InlineData("SELECT 1 & 3 << 1, 1 | 2 & 4, 1 << 2 | 1, 7 & 3 | 8, 1 | 1 << 3")]
    [InlineData("SELECT 'a' LIKE 'a' = 1, 5 IN (5) = 1, 1 = 5 IN (5), 1 = 'a' LIKE 'a', 'a' LIKE 'b' IS NULL")]
    [InlineData("SELECT 2 BETWEEN 1 AND 3 = 1, 0 = 2 BETWEEN 1 AND 3, 5 BETWEEN 0 AND 9 < 3, 5 BETWEEN 0 = 1 AND 9")]
    [InlineData("SELECT -2 || 1, 2 || 3 + 1, 2 * 3 || 1, ~1 + 1, - 2 * 3")]
    public void OperatorPrecedence_MatchesSqlite(string sql) => _db.AssertSameRows(sql);

    [Fact]
    public void OperatorPrecedence_SurvivesViewsAndTriggers()
    {
        _db.ExecBoth(
            "CREATE VIEW v AS SELECT id, NOT a = 3 AS x, b & 1 << 1 AS y FROM t WHERE NOT b IS NULL",
            "CREATE TABLE log(x, y)",
            "CREATE TRIGGER tr AFTER INSERT ON t WHEN NOT new.a = 3 BEGIN INSERT INTO log VALUES (new.id, NOT new.b IN (1, 2)); END",
            "INSERT INTO t VALUES (10, 3, 1), (11, 4, 1), (12, 5, 7)");
        _db.AssertSameRows("SELECT * FROM v ORDER BY id");
        _db.AssertSameRows("SELECT * FROM log ORDER BY x");
    }
}
