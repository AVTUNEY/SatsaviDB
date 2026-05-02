using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class JoinTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public JoinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE dept (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE emp  (id INTEGER PRIMARY KEY, name TEXT, dept_id INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO dept VALUES (1,'Engineering'),(2,'Sales'),(3,'HR')");
        DbHelper.Exec(_conn, "INSERT INTO emp  VALUES (1,'Alice',1),(2,'Bob',1),(3,'Carol',2)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void InnerJoinOn()
        => Assert.Equal(["Alice", "Bob", "Carol"],
            DbHelper.ColumnTimeout(_conn, "SELECT e.name FROM emp e JOIN dept d ON e.dept_id = d.id ORDER BY e.id"));

    [Fact]
    public void LeftJoinAllDepts()
    {
        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT d.name FROM dept d LEFT JOIN emp e ON e.dept_id = d.id ORDER BY d.id, e.id");
        Assert.Contains("HR", rows);
        Assert.Contains("Engineering", rows);
        Assert.Contains("Sales", rows);
    }

    [Fact]
    public void LeftJoinNullExtension()
    {
        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT d.name, e.name FROM dept d LEFT JOIN emp e ON d.id = e.dept_id ORDER BY d.id, e.id",
            col: 1);
        Assert.Contains("Alice", rows);
        Assert.Contains("null", rows);
    }

    [Fact]
    public void InnerJoinFilter()
    {
        var count = DbHelper.ColumnTimeout(_conn, "SELECT COUNT(*) FROM emp e JOIN dept d ON e.dept_id = d.id WHERE d.name = 'Engineering'");
        Assert.Equal(["2"], count);
    }
}

public sealed class RightJoinTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public RightJoinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE a(id INT, v TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE b(id INT, w TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO a VALUES(1,'a1'),(2,'a2')");
        DbHelper.Exec(_conn, "INSERT INTO b VALUES(2,'b2'),(3,'b3')");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void RightJoin_IncludesUnmatchedRight()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT b.id FROM a RIGHT JOIN b ON a.id=b.id ORDER BY b.id");
        Assert.Equal(new[] { "2", "3" }, rows);
    }

    [Fact]
    public void RightJoin_NullLeftForUnmatched()
    {
        var r = DbHelper.Scalar(_conn,
            "SELECT a.v FROM a RIGHT JOIN b ON a.id=b.id WHERE b.id=3");
        Assert.Null(r);
    }
}

public sealed class FullOuterJoinTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public FullOuterJoinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE a(id INT)");
        DbHelper.Exec(_conn, "CREATE TABLE b(id INT)");
        DbHelper.Exec(_conn, "INSERT INTO a VALUES(1),(2)");
        DbHelper.Exec(_conn, "INSERT INTO b VALUES(2),(3)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void FullOuterJoin_AllRows()
    {
        var r = DbHelper.Scalar(_conn,
            "SELECT COUNT(*) FROM a FULL OUTER JOIN b ON a.id=b.id");
        Assert.Equal("3", r);
    }
}

