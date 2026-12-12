using Xunit;

namespace SatsaviDB.Tests;

public sealed class SyntaxCoverageDifferentialTests
{
    [Fact]
    public void ViewColumnLists()
        => SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INTEGER, b TEXT COLLATE NOCASE)",
            "INSERT INTO t VALUES(1, 'x'), (2, 'Y')",
            "CREATE VIEW v(p, q) AS SELECT a, b FROM t",
            "CREATE VIEW w(total) AS SELECT sum(a) FROM t UNION ALL SELECT 0",
            "CREATE VIEW c(n) AS WITH k AS (SELECT a FROM t) SELECT a * 2 FROM k",
            "CREATE TEMP VIEW z(r) AS SELECT b || '!' FROM t",
            "SELECT p, q FROM v ORDER BY q",
            "SELECT * FROM v WHERE q = 'y'",
            "SELECT v.p, t.b FROM v JOIN t ON t.a = v.p",
            "SELECT * FROM w",
            "SELECT * FROM c",
            "SELECT * FROM z",
            "SELECT a FROM v",
            "CREATE TRIGGER vi INSTEAD OF INSERT ON v BEGIN INSERT INTO t VALUES(new.p, new.q); END",
            "INSERT INTO v(q, p) VALUES('new', 9)",
            "SELECT * FROM t");

    [Fact]
    public void DeleteAndInsertAliases()
        => SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b)",
            "CREATE INDEX t_b ON t(b)",
            "INSERT INTO t VALUES(1, 1), (2, 2), (3, 3), (4, 4)",
            "DELETE FROM t AS z WHERE z.a = 1",
            "DELETE FROM t AS z WHERE z.b = 2 RETURNING z.a",
            "DELETE FROM t AS z WHERE z.b = 2 RETURNING t.a, b",
            "DELETE FROM t AS z WHERE EXISTS (SELECT 1 FROM t WHERE t.a = z.a + 1)",
            "DELETE FROM t AS z WHERE t.a = 4",
            "INSERT INTO t AS z VALUES(4, 10) ON CONFLICT(a) DO UPDATE SET b = z.b + excluded.b WHERE z.b < 100",
            "INSERT INTO t AS z VALUES(4, 10) ON CONFLICT(a) DO UPDATE SET b = t.b",
            "SELECT * FROM t");

    [Fact]
    public void CastTypesWithSeveralWords()
        => SqliteScriptDifferential.AssertSameTranscript(
            "SELECT CAST('1.5' AS DOUBLE PRECISION), typeof(CAST('2' AS DOUBLE PRECISION))",
            "SELECT CAST(1.9 AS UNSIGNED BIG INT), CAST(5 AS VARYING CHARACTER(255)), typeof(CAST(5 AS NATIVE CHARACTER (70)))",
            "SELECT CAST('3' AS DECIMAL(10, 5)), CAST('4' AS INT)");

    [Theory]
    [InlineData("SELECT * FROM (a JOIN b ON a.i = b.i)")]
    [InlineData("SELECT a.i, c.k FROM (a JOIN b ON a.i = b.i) JOIN c ON c.i = b.i")]
    [InlineData("SELECT a.i, b.j, c.k FROM (a LEFT JOIN b ON a.i = b.i) LEFT JOIN c ON c.i = a.i")]
    [InlineData("SELECT a.i, c.k FROM a JOIN (b JOIN c ON b.i = c.i) ON a.i = b.i")]
    [InlineData("SELECT a.i, c.k FROM a, (b JOIN c ON b.i = c.i) WHERE a.i = b.i")]
    [InlineData("SELECT count(*) FROM ((a CROSS JOIN b))")]
    [InlineData("SELECT * FROM (a)")]
    [InlineData("SELECT s.i FROM (a JOIN (SELECT i FROM b WHERE j > 1) s ON a.i = s.i)")]
    public void ParenthesizedJoins(string sql)
    {
        using var db = new SqliteDifferentialPair();
        db.Exec(
            "CREATE TABLE a(i)", "CREATE TABLE b(i, j)", "CREATE TABLE c(i, k)",
            "INSERT INTO a VALUES (1), (2), (3)", "INSERT INTO b VALUES (1, 1), (2, 2)", "INSERT INTO c VALUES (2, 'x'), (3, 'y')");
        db.AssertSameRowsUnordered(sql);
    }

    [Fact]
    public void ViewColumnList_SurvivesReopen()
    {
        string path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"SatsaviDB_Test_{System.Guid.NewGuid():N}.satsavi");
        try
        {
            using (SatsaviConnection first = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(first, "CREATE TABLE t(a)");
                DbHelper.Exec(first, "INSERT INTO t VALUES(7)");
                DbHelper.Exec(first, "CREATE VIEW v(x) AS SELECT a FROM t");
            }

            using SatsaviConnection second = DbHelper.OpenFile(path);
            Assert.Equal("7", DbHelper.Scalar(second, "SELECT x FROM v"));
        }
        finally
        {
            System.IO.File.Delete(path);
        }
    }
}
