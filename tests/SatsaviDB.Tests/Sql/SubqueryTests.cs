using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class UnionSubqueryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public UnionSubqueryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE ua (v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO ua VALUES (1)");
        DbHelper.Exec(_conn, "INSERT INTO ua VALUES (2)");
        DbHelper.Exec(_conn, "INSERT INTO ua VALUES (3)");
        DbHelper.Exec(_conn, "CREATE TABLE ub (v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO ub VALUES (3)");
        DbHelper.Exec(_conn, "INSERT INTO ub VALUES (4)");
        DbHelper.Exec(_conn, "INSERT INTO ub VALUES (5)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void UnionAll()
        => Assert.Equal(["1", "2", "3", "3", "4", "5"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ua UNION ALL SELECT v FROM ub"));

    [Fact]
    public void UnionDedup()
        => Assert.Equal(["1", "2", "3", "4", "5"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ua UNION SELECT v FROM ub"));

    [Fact]
    public void ScalarSubqueryCount()
        => Assert.Equal("3", DbHelper.ScalarTimeout(_conn, "SELECT (SELECT COUNT(*) FROM ua)"));

    [Fact]
    public void ScalarSubqueryInWhere()
        => Assert.Equal(["2", "3"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ua WHERE v > (SELECT MIN(v) FROM ua)"));

    [Fact]
    public void CorrelatedScalarSumSubquery_UsesIndexedProbeSemantics()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales (id INTEGER PRIMARY KEY, ua_v INTEGER, amount REAL)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_ua_v ON sales(ua_v)");
        DbHelper.Exec(_conn, "INSERT INTO sales VALUES (1, 1, 10.5), (2, 1, 4.5), (3, 3, 7.0), (4, 3, NULL)");

        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT (SELECT SUM(s.amount) FROM sales s WHERE s.ua_v = ua.v) FROM ua ORDER BY ua.v");

        Assert.Equal(["15.0", "null", "7.0"], rows);
    }

    [Fact]
    public void InSubquery()
        => Assert.Equal(["3"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ub WHERE v IN (SELECT v FROM ua)"));

    [Fact]
    public void UniqueInSubquery_RewritesToIndexedSemiJoin()
    {
        DbHelper.Exec(_conn, "CREATE TABLE outer_rows (id INTEGER PRIMARY KEY, category INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup (category INTEGER PRIMARY KEY, label TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_outer_rows_category ON outer_rows(category)");
        DbHelper.Exec(_conn, "INSERT INTO outer_rows VALUES (1, 1), (2, 2), (3, 3), (4, 4), (5, 5)");
        DbHelper.Exec(_conn, "INSERT INTO lookup VALUES (1, 'a'), (3, 'c'), (5, 'e')");

        var rows = DbHelper.ColumnTimeout(_conn, """
            SELECT id
            FROM outer_rows
            WHERE category IN (SELECT category FROM lookup WHERE category < 5)
            ORDER BY id
        """);

        Assert.Equal(["1", "3"], rows);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT id
            FROM outer_rows
            WHERE category IN (SELECT category FROM lookup WHERE category < 5)
            ORDER BY id
        """, col: 1);

        Assert.DoesNotContain("SubQueryEval", opcodes);
        Assert.Contains("Seek", string.Join(",", opcodes));
    }

    [Fact]
    public void NonUniqueInSubquery_DoesNotRewriteToDuplicateProducingJoin()
    {
        DbHelper.Exec(_conn, "CREATE TABLE outer_rows (id INTEGER PRIMARY KEY, category INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup_dupes (category INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO outer_rows VALUES (1, 1), (2, 2), (3, 3)");
        DbHelper.Exec(_conn, "INSERT INTO lookup_dupes VALUES (1), (1), (3)");

        var rows = DbHelper.ColumnTimeout(_conn, """
            SELECT id
            FROM outer_rows
            WHERE category IN (SELECT category FROM lookup_dupes)
            ORDER BY id
        """);

        Assert.Equal(["1", "3"], rows);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT id
            FROM outer_rows
            WHERE category IN (SELECT category FROM lookup_dupes)
            ORDER BY id
        """, col: 1);

        Assert.Contains("SubQueryEval", opcodes);
    }

    [Fact]
    public void NotInSubquery()
        => Assert.Equal(["4", "5"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ub WHERE v NOT IN (SELECT v FROM ua)"));

    [Fact]
    public void InListLiteral()
        => Assert.Equal(["1", "3"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ua WHERE v IN (1, 3)"));

    [Fact]
    public void NotInListLiteral()
        => Assert.Equal(["2"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ua WHERE v NOT IN (1, 3)"));

    [Fact]
    public void Exists()
        => Assert.Equal(["3"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ua WHERE EXISTS (SELECT 1 FROM ub WHERE ub.v = ua.v)"));

    [Fact]
    public void UniqueExistsSubquery_RewritesToIndexedSemiJoin()
    {
        DbHelper.Exec(_conn, "CREATE TABLE outer_rows (id INTEGER PRIMARY KEY, category INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup (category INTEGER PRIMARY KEY, label TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO outer_rows VALUES (1, 1), (2, 2), (3, 3), (4, 4), (5, 5)");
        DbHelper.Exec(_conn, "INSERT INTO lookup VALUES (1, 'a'), (3, 'c'), (5, 'e')");

        var rows = DbHelper.ColumnTimeout(_conn, """
            SELECT id
            FROM outer_rows o
            WHERE EXISTS (
                SELECT 1
                FROM lookup l
                WHERE l.category = o.category AND l.category < 5
            )
            ORDER BY id
        """);

        Assert.Equal(["1", "3"], rows);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT id
            FROM outer_rows o
            WHERE EXISTS (
                SELECT 1
                FROM lookup l
                WHERE l.category = o.category AND l.category < 5
            )
            ORDER BY id
        """, col: 1);

        Assert.DoesNotContain("SubQueryEval", opcodes);
    }

    [Fact]
    public void NotExists()
        => Assert.Equal(["1", "2"],
            DbHelper.ColumnTimeout(_conn, "SELECT v FROM ua WHERE NOT EXISTS (SELECT 1 FROM ub WHERE ub.v = ua.v)"));

    [Fact]
    public void NotExistsAgainstIntegerPrimaryKey_UsesRowidProbe()
    {
        DbHelper.Exec(_conn, "CREATE TABLE outer_rows (id INTEGER PRIMARY KEY, category INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup_pk (category INTEGER PRIMARY KEY, label TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO outer_rows VALUES (1, 1), (2, NULL), (3, 9)");
        DbHelper.Exec(_conn, "INSERT INTO lookup_pk VALUES (1, 'a'), (2, 'b')");

        var rows = DbHelper.ColumnTimeout(_conn, """
            SELECT id
            FROM outer_rows o
            WHERE NOT EXISTS (
                SELECT 1
                FROM lookup_pk l
                WHERE l.category = o.category
            )
            ORDER BY id
        """);

        Assert.Equal(["2", "3"], rows);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT id
            FROM outer_rows o
            WHERE NOT EXISTS (
                SELECT 1
                FROM lookup_pk l
                WHERE l.category = o.category
            )
            ORDER BY id
        """, col: 1);

        Assert.Contains("NotExists", opcodes);
        Assert.Contains("MustBeInt", opcodes);
        Assert.DoesNotContain("SubQueryEval", opcodes);
    }
}

public sealed class RecursiveCteTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public RecursiveCteTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void RecursiveCte_CountsTo5()
    {
        var r = DbHelper.Scalar(_conn,
            "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<5) SELECT MAX(n) FROM cnt");
        Assert.Equal("5", r);
    }

    [Fact]
    public void RecursiveCte_MaxCounter_UsesConstantFastPath()
    {
        var sql = "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<1000) SELECT MAX(n) FROM cnt";

        Assert.Equal("1000", DbHelper.Scalar(_conn, sql));

        var rows = DbHelper.Query(_conn, "EXPLAIN " + sql);
        Assert.DoesNotContain(rows, row => row.Length > 1 && row[1] == "OpenEphemeral");
        Assert.DoesNotContain(rows, row => row.Length > 1 && row[1] == "MakeRecord");
    }

    [Fact]
    public void RecursiveCte_SumCounter_UsesClosedFormFastPath()
    {
        var sql = "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<1000) SELECT SUM(n) FROM cnt";

        Assert.Equal("500500", DbHelper.Scalar(_conn, sql));

        var rows = DbHelper.Query(_conn, "EXPLAIN " + sql);
        Assert.DoesNotContain(rows, row => row.Length > 1 && row[1] == "OpenEphemeral");
        Assert.DoesNotContain(rows, row => row.Length > 1 && row[1] == "AggStep");
    }

    [Fact]
    public void RecursiveCte_SumSquare_WithNonUnitStep_UsesClosedFormFastPath()
    {
        var sql = "WITH RECURSIVE cnt(n) AS (SELECT 2 UNION ALL SELECT n+3 FROM cnt WHERE n<10) SELECT SUM(n*n) FROM cnt";

        Assert.Equal("214", DbHelper.Scalar(_conn, sql));

        var rows = DbHelper.Query(_conn, "EXPLAIN " + sql);
        Assert.DoesNotContain(rows, row => row.Length > 1 && row[1] == "OpenEphemeral");
        Assert.DoesNotContain(rows, row => row.Length > 1 && row[1] == "Multiply");
    }

    [Fact]
    public void RecursiveCte_CounterAndSquareProjection_UsesDirectLoop()
    {
        var sql = "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<4) SELECT n,n*n FROM cnt";

        var rows = DbHelper.Query(_conn, sql);
        Assert.Equal(new[]
        {
            new[] { "1", "1" },
            new[] { "2", "4" },
            new[] { "3", "9" },
            new[] { "4", "16" },
        }, rows);

        var plan = DbHelper.Query(_conn, "EXPLAIN " + sql);
        Assert.Contains(plan, row => row.Length > 1 && row[1] == "Multiply");
        Assert.DoesNotContain(plan, row => row.Length > 1 && row[1] == "OpenEphemeral");
        Assert.DoesNotContain(plan, row => row.Length > 1 && row[1] == "MakeRecord");
    }

    [Fact]
    public void RecursiveCte_Fibonacci()
    {
        var rows = DbHelper.Column(_conn,
            "WITH RECURSIVE fib(a,b) AS (SELECT 0,1 UNION ALL SELECT b,a+b FROM fib WHERE a<10) SELECT a FROM fib");
        Assert.Equal(new[] { "0", "1", "1", "2", "3", "5", "8", "13" }, rows);
    }

    [Fact]
    public void RecursiveCte_TreeHierarchy()
    {
        DbHelper.Exec(_conn, "CREATE TABLE nodes(id INT, parent INT)");
        DbHelper.Exec(_conn, "INSERT INTO nodes VALUES(1,NULL),(2,1),(3,1),(4,2)");
        var rows = DbHelper.Column(_conn,
            @"WITH RECURSIVE tree(id) AS (
                SELECT id FROM nodes WHERE parent IS NULL
                UNION ALL
                SELECT n.id FROM nodes n JOIN tree t ON n.parent=t.id
              ) SELECT id FROM tree ORDER BY id");
        Assert.Equal(new[] { "1", "2", "3", "4" }, rows);
    }

    [Fact]
    public void RecursiveCte_Explain_UsesFrontierRegistersInsteadOfEphCount()
    {
        var rows = DbHelper.Query(_conn,
            "EXPLAIN WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<5) SELECT n FROM cnt");

        Assert.Contains(rows, row => row.Length > 1 && row[1] == "EphSeekFrom");
        Assert.DoesNotContain(rows, row => row.Length > 1 && row[1] == "EphCount");
    }
}
