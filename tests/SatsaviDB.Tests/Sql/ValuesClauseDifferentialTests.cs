using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ValuesClauseDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public ValuesClauseDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, a, b)",
            "INSERT INTO t VALUES (1, NULL, 2), (2, 3, NULL), (3, 'x', 'y')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("VALUES (1), (2), (3)")]
    [InlineData("VALUES (1, 2), (3, 4)")]
    [InlineData("VALUES (NULL), ('x'), (1.5)")]
    [InlineData("VALUES (1 + 1), ((SELECT max(id) FROM t))")]
    [InlineData("VALUES (1) UNION ALL VALUES (2)")]
    [InlineData("VALUES (1), (2) UNION ALL VALUES (3), (4)")]
    [InlineData("SELECT 1 UNION ALL VALUES (2), (3)")]
    [InlineData("VALUES (1), (2) UNION ALL SELECT 5 ORDER BY 1 DESC LIMIT 2")]
    [InlineData("VALUES (1), (2) INTERSECT VALUES (2), (3)")]
    [InlineData("VALUES (1), (2), (3) EXCEPT VALUES (2), (3)")]
    [InlineData("WITH c AS (SELECT 1) VALUES (1), (2)")]
    [InlineData("WITH c(x) AS (SELECT 9) VALUES ((SELECT x FROM c)), (2)")]
    public void TopLevelValues_ReturnEveryRow(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("SELECT * FROM (VALUES (1), (2), (3))")]
    [InlineData("SELECT column1 FROM (VALUES (1, 2), (3, 4)) q WHERE column2 > 2")]
    [InlineData("SELECT * FROM (VALUES (1), (2) UNION ALL SELECT 5)")]
    [InlineData("SELECT * FROM (SELECT 1 UNION ALL VALUES (2), (3))")]
    [InlineData("SELECT (VALUES (7))")]
    [InlineData("SELECT (VALUES (7), (8))")]
    [InlineData("SELECT 1 IN (VALUES (1), (2)), 3 IN (VALUES (1), (2)), 3 IN (VALUES (1), (NULL))")]
    [InlineData("SELECT id FROM t WHERE id IN (VALUES (1), (3)) ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE id NOT IN (VALUES (1), (3)) ORDER BY id")]
    [InlineData("SELECT id, id IN (VALUES (t.a), (3)), (VALUES (t.a)) FROM t ORDER BY id")]
    [InlineData("SELECT EXISTS (VALUES (1)), EXISTS (VALUES (1) EXCEPT VALUES (1))")]
    [InlineData("SELECT group_concat(column1) FROM (VALUES (1), (2), (3))")]
    [InlineData("SELECT * FROM t JOIN (VALUES (1), (2)) v ON v.column1 = t.id ORDER BY id")]
    [InlineData("WITH c(x) AS (VALUES (1), (2), (3)) SELECT sum(x) FROM c")]
    [InlineData("WITH c AS (VALUES (1, 'a'), (2, 'b')) SELECT column2 FROM c WHERE column1 = 2")]
    [InlineData("WITH RECURSIVE c(x) AS (VALUES (1) UNION ALL SELECT x + 1 FROM c WHERE x < 5) SELECT * FROM c")]
    [InlineData("WITH RECURSIVE c(x) AS (VALUES (1), (10) UNION ALL SELECT x + 1 FROM c WHERE x < 3) SELECT * FROM c ORDER BY x")]
    public void NestedValues_MatchSqlite(string sql) => _db.AssertSameRows(sql);

    [Theory]
    [InlineData("VALUES (1, 2), (3)", "all VALUES must have the same number of terms")]
    [InlineData("SELECT * FROM (VALUES (1, 2), (3))", "all VALUES must have the same number of terms")]
    [InlineData("VALUES (1), (2) ORDER BY 1", "near \"ORDER\": syntax error")]
    [InlineData("VALUES (1), (2) LIMIT 1", "near \"LIMIT\": syntax error")]
    [InlineData("SELECT 1, 2 UNION ALL VALUES (2), (3)", "SELECTs to the left and right of UNION ALL do not have the same number of result columns")]
    public void InvalidValues_AreRejected(string sql, string message)
    {
        Assert.Contains(message, _db.SqliteError(sql), StringComparison.Ordinal);
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(_db.Satsavi, sql));
        Assert.EndsWith(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValuesInInsertViewAndTrigger_MatchSqlite()
    {
        _db.ExecBoth(
            "CREATE TABLE s(a, b)",
            "INSERT INTO s VALUES (1, 2) UNION ALL VALUES (3, 4)",
            "INSERT INTO s VALUES (1, 2), (3, 4) UNION SELECT 5, 6",
            "CREATE VIEW v AS VALUES (1, 'a'), (2, 'b')",
            "CREATE VIEW u AS SELECT 1 AS z UNION ALL VALUES (2), (3)",
            "CREATE TABLE c AS VALUES (1, 2), (3, 4)",
            "CREATE TABLE log(x, y)",
            "CREATE TRIGGER tr AFTER INSERT ON t BEGIN " +
            "INSERT INTO log SELECT * FROM (VALUES (new.id, 'first'), (new.a, 'second')); " +
            "INSERT INTO log VALUES (new.id IN (VALUES (10), (12)), 'in') UNION ALL VALUES (new.b, 'last'); END",
            "INSERT INTO t VALUES (10, 11, 12), (13, 14, 15)");
        _db.AssertSameRows("SELECT * FROM s ORDER BY a, b");
        _db.AssertSameRows("SELECT column2, column1 FROM v WHERE column1 > 1");
        _db.AssertSameRows("SELECT z FROM u");
        _db.AssertSameRows("SELECT column1, column2 FROM c");
        _db.AssertSameRows("SELECT * FROM log ORDER BY rowid");
    }

    [Fact]
    public void ValuesColumns_AreNamedLikeSqlite()
    {
        foreach (string sql in new[] { "VALUES (1, 2)", "VALUES (1, 2), (3, 4)", "SELECT * FROM (VALUES (1, 2))" })
        {
            using var sqlite = _db.Sqlite.CreateCommand();
            sqlite.CommandText = sql;
            using var expected = sqlite.ExecuteReader();
            using var satsavi = _db.Satsavi.CreateCommand();
            satsavi.CommandText = sql;
            using var actual = satsavi.ExecuteReader();
            Assert.Equal(expected.GetName(0), actual.GetName(0));
            Assert.Equal(expected.GetName(1), actual.GetName(1));
        }
    }

    [Fact]
    public void ManyValuesRows_AreNotLimitedByTheCompoundTermLimit()
    {
        var sql = new System.Text.StringBuilder("SELECT count(*), sum(column1) FROM (VALUES (0)");
        for (int i = 1; i < 2000; i++)
            sql.Append(", (").Append(i).Append(')');
        _db.AssertSameRows(sql.Append(')').ToString());
        _db.AssertSameRows(sql.ToString().Replace("SELECT count(*), sum(column1) FROM (", "", StringComparison.Ordinal).TrimEnd(')') + ")");
    }
}
