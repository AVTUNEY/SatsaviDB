using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class DdlTests
{
    [Fact]
    public void CreateTable()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE users (id INTEGER, name TEXT, age INTEGER)");
        var cols = DbHelper.Column(conn, "PRAGMA table_info(users)", col: 1);
        Assert.Equal(3, cols.Count);
    }

    [Fact]
    public void AlterTableRename()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE users (id INTEGER, name TEXT)");
        DbHelper.Exec(conn, "ALTER TABLE users RENAME TO people");
        DbHelper.Exec(conn, "ALTER TABLE people RENAME TO users");
        var cols = DbHelper.Column(conn, "PRAGMA table_info(users)", col: 1);
        Assert.NotEmpty(cols);
    }
}

public sealed class ViewTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public ViewTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE emp (id INTEGER, name TEXT, salary REAL, dept_id INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (1,'Alice',90000,1),(2,'Bob',70000,1),(3,'Carol',80000,2),(4,'Dave',60000,2)");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void CreateView_SimpleSelect()
    {
        DbHelper.Exec(_conn, "CREATE VIEW high_earners AS SELECT name, salary FROM emp WHERE salary >= 80000");
        var rows = DbHelper.Column(_conn, "SELECT name FROM high_earners ORDER BY name");
        Assert.Equal(["Alice", "Carol"], rows);
    }

    [Fact]
    public void CreateView_WithFilter_RowCount()
    {
        DbHelper.Exec(_conn, "CREATE VIEW dept1 AS SELECT * FROM emp WHERE dept_id = 1");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM dept1");
        Assert.Equal("2", count);
    }

    [Fact]
    public void DropView_RemovesView()
    {
        DbHelper.Exec(_conn, "CREATE VIEW v AS SELECT id FROM emp");
        DbHelper.Exec(_conn, "DROP VIEW v");
        Assert.ThrowsAny<Exception>(() => DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM v"));
    }

    [Fact]
    public void DropView_IfExists_NoError()
    {
        DbHelper.Exec(_conn, "DROP VIEW IF EXISTS nonexistent_view");
    }

    [Fact]
    public void CreateView_IfNotExists_NoDuplicate()
    {
        DbHelper.Exec(_conn, "CREATE VIEW IF NOT EXISTS v AS SELECT id FROM emp");
        DbHelper.Exec(_conn, "CREATE VIEW IF NOT EXISTS v AS SELECT id FROM emp");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM v");
        Assert.Equal("4", count);
    }

    [Fact]
    public void View_WithAggregate()
    {
        DbHelper.Exec(_conn, "CREATE VIEW dept_stats AS SELECT dept_id, COUNT(*) AS cnt, AVG(salary) AS avg_sal FROM emp GROUP BY dept_id");
        var rows = DbHelper.Query(_conn, "SELECT dept_id, cnt FROM dept_stats ORDER BY dept_id");
        Assert.Equal(2, rows.Count);
        Assert.Equal("2", rows[0][1]);
        Assert.Equal("2", rows[1][1]);
    }
}
