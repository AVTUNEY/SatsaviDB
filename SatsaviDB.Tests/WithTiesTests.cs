using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class WithTiesTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public WithTiesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); } catch { }
    }

    [Fact]
    public void Parser_LimitWithTies_SetsFlag()
    {
        var stmt = new Parser("SELECT x FROM t ORDER BY x LIMIT 3 WITH TIES").ParseAll()[0];
        var sel = Assert.IsType<Select>(stmt);
        Assert.True(sel.WithTies);
        Assert.Equal(3L, sel.Limit!.IntVal);
    }

    [Fact]
    public void Parser_FetchFirstRowsWithTies_SetsFlag()
    {
        var stmt = new Parser("SELECT x FROM t ORDER BY x FETCH FIRST 2 ROWS WITH TIES").ParseAll()[0];
        var sel = Assert.IsType<Select>(stmt);
        Assert.True(sel.WithTies);
        Assert.Equal(2L, sel.Limit!.IntVal);
    }

    [Fact]
    public void Parser_FetchNextRowOnly_NoTies()
    {
        var stmt = new Parser("SELECT x FROM t ORDER BY x FETCH NEXT 5 ROWS ONLY").ParseAll()[0];
        var sel = Assert.IsType<Select>(stmt);
        Assert.False(sel.WithTies);
        Assert.Equal(5L, sel.Limit!.IntVal);
    }

    [Fact]
    public void Parser_PlainLimit_NoTies()
    {
        var stmt = new Parser("SELECT x FROM t ORDER BY x LIMIT 10").ParseAll()[0];
        var sel = Assert.IsType<Select>(stmt);
        Assert.False(sel.WithTies);
    }

    [Fact]
    public void WithTies_NoTiesAtBoundary_ReturnsSameAsLimit()
    {
        DbHelper.Exec(_conn, "CREATE TABLE scores (id INTEGER PRIMARY KEY, val INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO scores VALUES (1,10),(2,20),(3,30),(4,40),(5,50)");

        var rows = DbHelper.Column(_conn, "SELECT val FROM scores ORDER BY val LIMIT 3 WITH TIES");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "10", "20", "30" }, rows);
    }

    [Fact]
    public void WithTies_TiesAtBoundary_ReturnsExtraRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, score INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1,10),(2,20),(3,30),(4,30),(5,40)");

        var rows = DbHelper.Column(_conn, "SELECT score FROM t ORDER BY score LIMIT 3 WITH TIES");

        Assert.Equal(4, rows.Count);
        Assert.Equal(new[] { "10", "20", "30", "30" }, rows);
    }

    [Fact]
    public void WithTies_MultipleTiedAtBoundary_AllIncluded()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t2 (id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t2 VALUES (1,1),(2,2),(3,3),(4,3),(5,3),(6,4)");

        var rows = DbHelper.Column(_conn, "SELECT v FROM t2 ORDER BY v LIMIT 2 WITH TIES");

        Assert.Equal(2, rows.Count);

        rows = DbHelper.Column(_conn, "SELECT v FROM t2 ORDER BY v LIMIT 3 WITH TIES");
        Assert.Equal(5, rows.Count);
        Assert.Equal(new[] { "1", "2", "3", "3", "3" }, rows);
    }

    [Fact]
    public void WithTies_AllRowsTied_AllReturned()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t3 (id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t3 VALUES (1,5),(2,5),(3,5),(4,5)");

        var rows = DbHelper.Column(_conn, "SELECT v FROM t3 ORDER BY v LIMIT 1 WITH TIES");

        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal("5", r));
    }

    [Fact]
    public void WithTies_FewerRowsThanLimit_ReturnsAll()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t4 (id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t4 VALUES (1,1),(2,2)");

        var rows = DbHelper.Column(_conn, "SELECT v FROM t4 ORDER BY v LIMIT 10 WITH TIES");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "1", "2" }, rows);
    }

    [Fact]
    public void WithTies_FetchFirstSyntax_Works()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t5 (id INTEGER PRIMARY KEY, score INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t5 VALUES (1,100),(2,200),(3,200),(4,300)");

        var rows = DbHelper.Column(_conn, "SELECT score FROM t5 ORDER BY score FETCH FIRST 2 ROWS WITH TIES");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "100", "200", "200" }, rows);
    }

    [Fact]
    public void WithTies_DescOrdering_Works()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t6 (id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t6 VALUES (1,10),(2,20),(3,20),(4,30)");

        var rows = DbHelper.Column(_conn, "SELECT v FROM t6 ORDER BY v DESC LIMIT 2 WITH TIES");

        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "30", "20", "20" }, rows);
    }

    [Fact]
    public void WithTies_EmptyTable_ReturnsEmpty()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t7 (id INTEGER PRIMARY KEY, v INTEGER)");

        var rows = DbHelper.Column(_conn, "SELECT v FROM t7 ORDER BY v LIMIT 3 WITH TIES");

        Assert.Empty(rows);
    }
}
