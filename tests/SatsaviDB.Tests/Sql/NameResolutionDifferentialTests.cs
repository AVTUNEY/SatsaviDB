using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class NameResolutionDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialHarness _db = new();

    public NameResolutionDifferentialTests()
    {
        _db.ExecBoth(
            "CREATE TABLE d(a INTEGER, b TEXT)",
            "CREATE TABLE c(id INTEGER PRIMARY KEY, a INTEGER, pid INTEGER)",
            "CREATE TABLE p(id INTEGER PRIMARY KEY, name TEXT)",
            "INSERT INTO d VALUES (1, 'x'), (2, 'y')",
            "INSERT INTO c VALUES (10, 1, 100), (11, 2, 101)",
            "INSERT INTO p VALUES (100, 'p1'), (101, 'p2')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT nosuchcol FROM d", "no such column: nosuchcol")]
    [InlineData("SELECT d.nosuch FROM d", "no such column: d.nosuch")]
    [InlineData("SELECT p.name FROM c", "no such column: p.name")]
    [InlineData("SELECT d.a FROM d AS x", "no such column: d.a")]
    [InlineData("SELECT a FROM d WHERE nosuch = 1", "no such column: nosuch")]
    [InlineData("SELECT a FROM d ORDER BY nosuch", "no such column: nosuch")]
    [InlineData("SELECT count(*) FROM d GROUP BY nosuch", "no such column: nosuch")]
    [InlineData("SELECT a FROM d GROUP BY a HAVING max(nosuch) > 0", "no such column: nosuch")]
    [InlineData("SELECT (SELECT nosuch FROM p) FROM d", "no such column: nosuch")]
    [InlineData("SELECT a FROM d WHERE a IN (SELECT nosuch FROM p)", "no such column: nosuch")]
    [InlineData("SELECT a FROM d WHERE EXISTS (SELECT 1 FROM p WHERE p.nosuch = d.a)", "no such column: p.nosuch")]
    [InlineData("SELECT x FROM (SELECT a FROM d)", "no such column: x")]
    [InlineData("WITH w(k) AS (SELECT a FROM d) SELECT a FROM w", "no such column: a")]
    [InlineData("SELECT nosuch", "no such column: nosuch")]
    [InlineData("SELECT d.a FROM d JOIN c ON d.a = c.nosuch", "no such column: c.nosuch")]
    [InlineData("SELECT a FROM d, c", "ambiguous column name: a")]
    [InlineData("SELECT d.a FROM d, c WHERE a = 1", "ambiguous column name: a")]
    [InlineData("SELECT id FROM c JOIN p ON c.pid = p.id", "ambiguous column name: id")]
    [InlineData("UPDATE d SET nosuch = 1", "no such column: nosuch")]
    [InlineData("UPDATE d SET a = nosuch", "no such column: nosuch")]
    [InlineData("UPDATE d SET a = 1 WHERE nosuch = 2", "no such column: nosuch")]
    [InlineData("DELETE FROM d WHERE nosuch = 1", "no such column: nosuch")]
    [InlineData("INSERT INTO d(nosuch) VALUES (1)", "table d has no column named nosuch")]
    [InlineData("INSERT INTO d VALUES (nosuch, 1)", "no such column: nosuch")]
    [InlineData("INSERT INTO d SELECT nosuch, 1 FROM p", "no such column: nosuch")]
    [InlineData("CREATE TABLE t_bad AS SELECT nosuch FROM d", "no such column: nosuch")]
    public void UnknownOrAmbiguousColumn_FailsAtPrepareLikeSqlite(string sql, string expectedMessage)
    {
        _db.AssertSameError(sql, expectedMessage);
    }

    [Fact]
    public void FailedStatements_DoNotChangeData()
    {
        foreach (string sql in new[]
        {
            "UPDATE d SET nosuch = 1",
            "UPDATE d SET a = nosuch",
            "DELETE FROM d WHERE nosuch = 1",
            "INSERT INTO d(nosuch) VALUES (1)",
        })
        {
            _db.SqliteError(sql);
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(_db.Satsavi, sql));
        }

        _db.AssertSameRows("SELECT a, b FROM d ORDER BY a");
    }

    [Theory]
    [InlineData("SELECT a AS x FROM d ORDER BY x")]
    [InlineData("SELECT d.a AS a FROM d, c WHERE d.a = c.a ORDER BY a")]
    [InlineData("SELECT a AS x FROM d WHERE x = 1")]
    [InlineData("SELECT a AS x, count(*) FROM d GROUP BY x ORDER BY x")]
    [InlineData("SELECT a AS x FROM d GROUP BY a HAVING x > 1")]
    [InlineData("SELECT \"a\", \"b\" FROM d ORDER BY a")]
    [InlineData("SELECT d.a, x.a FROM d, d AS x ORDER BY 1, 2")]
    [InlineData("SELECT main.d.a FROM d ORDER BY a")]
    [InlineData("SELECT c.rowid, oid, _rowid_ FROM c ORDER BY 1")]
    [InlineData("SELECT d.rowid, d.oid FROM d ORDER BY 1")]
    [InlineData("SELECT c.a, (SELECT name FROM p WHERE p.id = c.pid) FROM c ORDER BY c.a")]
    [InlineData("SELECT a FROM d WHERE EXISTS (SELECT 1 FROM c WHERE c.a = d.a) ORDER BY a")]
    [InlineData("SELECT k FROM (SELECT a AS k FROM d) ORDER BY k")]
    [InlineData("SELECT s.k FROM (SELECT a AS k FROM d) AS s ORDER BY 1")]
    [InlineData("WITH w(k) AS (SELECT a FROM d) SELECT k FROM w ORDER BY k")]
    [InlineData("WITH w AS (SELECT a, b FROM d) SELECT w.b FROM w ORDER BY 1")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 3) SELECT n FROM r")]
    [InlineData("SELECT a FROM d UNION SELECT a FROM c ORDER BY a")]
    [InlineData("SELECT c.id, p.id FROM c JOIN p ON c.pid = p.id ORDER BY 1")]
    [InlineData("SELECT name FROM c JOIN p ON pid = p.id ORDER BY 1")]
    [InlineData("SELECT a, row_number() OVER (ORDER BY b) FROM d ORDER BY a")]
    public void ValidNameReferences_StillWork(string sql)
    {
        _db.AssertSameRows(sql);
    }

    [Theory]
    [InlineData("SELECT \"no such\" FROM d ORDER BY a")]
    [InlineData("SELECT a FROM d WHERE b = \"y\"")]
    [InlineData("SELECT \"a\", \"Mixed Case\" FROM d ORDER BY a")]
    public void UnresolvedDoubleQuotedIdentifier_IsStringLiteral_WithSqliteDefaultDqs(string sql)
    {
        const int SqliteDbConfigDqsDml = 1013;
        Assert.Equal(0, SQLitePCL.raw.sqlite3_db_config(_db.Sqlite.Handle, SqliteDbConfigDqsDml, 1, out int _));
        _db.AssertSameRows(sql);
    }

    [Fact]
    public void ValidDmlNameReferences_StillWork()
    {
        _db.ExecBoth(
            "UPDATE d SET b = b || '!' WHERE a = 1",
            "DELETE FROM d WHERE b = 'y'",
            "INSERT INTO d(a, b) SELECT id, name FROM p WHERE id = 100",
            "INSERT INTO c(id, a, pid) VALUES (20, 3, 100)");
        _db.AssertSameRows("SELECT a, b FROM d ORDER BY a");
        _db.AssertSameRows("SELECT id, a, pid FROM c ORDER BY id");
    }
}
