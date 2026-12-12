using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class DdlTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public DdlTests()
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
    public void CreateTable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER, name TEXT, age INTEGER)");
        var cols = DbHelper.Column(_conn, "PRAGMA table_info(users)", col: 1);
        Assert.Equal(3, cols.Count);
    }

    [Fact]
    public void AlterTableRename()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "ALTER TABLE users RENAME TO people");
        DbHelper.Exec(_conn, "ALTER TABLE people RENAME TO users");
        var cols = DbHelper.Column(_conn, "PRAGMA table_info(users)", col: 1);
        Assert.NotEmpty(cols);
    }
}

public sealed class ViewTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public ViewTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE emp (id INTEGER, name TEXT, salary REAL, dept_id INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (1,'Alice',90000,1),(2,'Bob',70000,1),(3,'Carol',80000,2),(4,'Dave',60000,2)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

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

    [Fact]
    public void AlterTable_DropConstraint_RemovesCheck()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER, price REAL)");
        DbHelper.Exec(_conn, "ALTER TABLE products ADD CONSTRAINT chk_price CHECK (price > 0)");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (1, 10.0)");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO products VALUES (2, -1.0)"));
        DbHelper.Exec(_conn, "ALTER TABLE products DROP CONSTRAINT chk_price");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (3, -5.0)");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM products");
        Assert.Equal("2", count);
    }

    [Fact]
    public void AlterTable_AlterColumn_SetNotNull()
    {
        DbHelper.Exec(_conn, "CREATE TABLE items (id INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (1, NULL)");
        DbHelper.Exec(_conn, "ALTER TABLE items ALTER COLUMN name SET NOT NULL");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO items VALUES (2, NULL)"));
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (3, 'valid')");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM items");
        Assert.Equal("2", count);
    }

    [Fact]
    public void AlterTable_AlterColumn_DropNotNull()
    {
        DbHelper.Exec(_conn, "CREATE TABLE tasks (id INTEGER, title TEXT NOT NULL)");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO tasks VALUES (1, NULL)"));
        DbHelper.Exec(_conn, "ALTER TABLE tasks ALTER COLUMN title DROP NOT NULL");
        DbHelper.Exec(_conn, "INSERT INTO tasks VALUES (2, NULL)");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM tasks");
        Assert.Equal("1", count);
    }

    [Fact]
    public void AlterTable_AddConstraintCheck_EnforcedOnInsert()
    {
        DbHelper.Exec(_conn, "CREATE TABLE scores (id INTEGER, val INTEGER)");
        DbHelper.Exec(_conn, "ALTER TABLE scores ADD CHECK (val >= 0)");
        DbHelper.Exec(_conn, "INSERT INTO scores VALUES (1, 5)");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO scores VALUES (2, -1)"));
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM scores");
        Assert.Equal("1", count);
    }

    [Fact]
    public void AlterTable_AddConstraintCheck_WithConstraintName()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ages (id INTEGER, age INTEGER)");
        DbHelper.Exec(_conn, "ALTER TABLE ages ADD CONSTRAINT chk_age CHECK (age BETWEEN 0 AND 150)");
        DbHelper.Exec(_conn, "INSERT INTO ages VALUES (1, 25)");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO ages VALUES (2, 200)"));
    }

    [Fact]
    public void CreateTable_AsSelect_CopiesSchema()
    {
        DbHelper.Exec(_conn, "CREATE TABLE src (id INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO src VALUES (1, 'alice'), (2, 'bob')");
        DbHelper.Exec(_conn, "CREATE TABLE dst AS SELECT * FROM src");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM dst");
        Assert.Equal("2", count);
    }

    [Fact]
    public void CreateTable_AsSelect_DataIsCorrect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER, price REAL)");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (1, 9.99), (2, 4.99)");
        DbHelper.Exec(_conn, "CREATE TABLE cheap AS SELECT * FROM products WHERE price < 5");
        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM cheap");
        Assert.Equal("1", count);
        var price = DbHelper.Scalar(_conn, "SELECT price FROM cheap");
        Assert.Equal("4.99", price);
    }

    [Fact]
    public void AlterTable_AddColumn_Default_NewRowsGetDefault()
    {
        DbHelper.Exec(_conn, "CREATE TABLE contractors (id INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "ALTER TABLE contractors ADD COLUMN bonus INTEGER DEFAULT 100");
        DbHelper.Exec(_conn, "INSERT INTO contractors (id, name) VALUES (1, 'alice')");
        var bonus = DbHelper.Scalar(_conn, "SELECT bonus FROM contractors WHERE id = 1");
        Assert.Equal("100", bonus);
    }

    [Fact]
    public void AlterTable_AddColumn_Default_ExistingRowsGetDefault()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'alice')");
        DbHelper.Exec(_conn, "ALTER TABLE users ADD COLUMN active INTEGER DEFAULT 1");
        var active = DbHelper.Scalar(_conn, "SELECT active FROM users WHERE id = 1");
        Assert.Equal("1", active);
    }

    [Fact]
    public void AlterTable_RenameTable_UpdatesViewReferences()
    {
        DbHelper.Exec(_conn, "CREATE TABLE employees (id INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO employees VALUES (1, 'alice')");
        DbHelper.Exec(_conn, "CREATE VIEW emp_view AS SELECT * FROM employees");
        DbHelper.Exec(_conn, "ALTER TABLE employees RENAME TO staff");

        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM emp_view");
        Assert.Equal("1", count);
    }

    [Fact]
    public void CreateIndex_OnExpression_BuildsWithoutError()
    {
        DbHelper.Exec(_conn, "CREATE TABLE contacts (id INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO contacts VALUES (1, 'Alice'), (2, 'BOB')");

        DbHelper.Exec(_conn, "CREATE INDEX idx_lower_name ON contacts(lower(name))");

        var count = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM contacts");
        Assert.Equal("2", count);
    }
}

public sealed class StrictTableTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public StrictTableTests()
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
    public void StrictTable_InsertValidInteger()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, name TEXT) STRICT");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1, 'hello')");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT id FROM t"));
    }

    [Fact]
    public void StrictTable_InsertInvalidType_Throws()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, name TEXT) STRICT");
        Assert.ThrowsAny<Exception>(() =>
            DbHelper.Exec(_conn, "INSERT INTO t VALUES('not_int', 'hello')"));
    }

    [Fact]
    public void StrictTable_UpdateInvalidType_Throws()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, score REAL) STRICT");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1, 3.14)");
        Assert.ThrowsAny<Exception>(() =>
            DbHelper.Exec(_conn, "UPDATE t SET score = 'bad' WHERE id = 1"));
    }

    [Fact]
    public void StrictTable_AnyColumnAcceptsAnything()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, val ANY) STRICT");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1, 42)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(2, 'text')");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(3, 3.14)");
        Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM t"));
    }

    [Fact]
    public void StrictTable_NullAllowedInNonNotNull()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, val TEXT) STRICT");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1, NULL)");
        Assert.Null(DbHelper.Scalar(_conn, "SELECT val FROM t"));
    }

    [Fact]
    public void StrictTable_InvalidColumnType_ThrowsAtCreate()
    {
        Assert.ThrowsAny<Exception>(() =>
            DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, val VARCHAR(100)) STRICT"));
    }

    [Fact]
    public void StrictTable_WithoutRowidStrict()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, val TEXT) WITHOUT ROWID, STRICT");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1, 'ok')");
        Assert.Equal("ok", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id = 1"));
    }
}

public sealed class AlterDropColumnTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public AlterDropColumnTests()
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
    public void DropColumn_RemovesColumnFromSchema()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, name TEXT, extra TEXT)");
        DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN extra");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1, 'alice')");
        Assert.Equal("alice", DbHelper.Scalar(_conn, "SELECT name FROM t WHERE id = 1"));
    }

    [Fact]
    public void DropColumn_DataIntegrity()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(a INTEGER, b TEXT, c REAL)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1, 'hello', 3.14)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(2, 'world', 2.71)");
        DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN b");
        var c1 = DbHelper.Scalar(_conn, "SELECT c FROM t WHERE a = 1");
        var c2 = DbHelper.Scalar(_conn, "SELECT c FROM t WHERE a = 2");
        Assert.NotNull(c1); Assert.NotNull(c2);
        Assert.Equal(3.14, double.Parse(c1!), 2);
        Assert.Equal(2.71, double.Parse(c2!), 2);
    }

    [Fact]
    public void DropColumn_OnlyColumn_Throws()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER)");
        Assert.ThrowsAny<Exception>(() =>
            DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN id"));
    }

    [Fact]
    public void DropColumn_PrimaryKey_Throws()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT)");
        Assert.ThrowsAny<Exception>(() =>
            DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN id"));
    }

    [Fact]
    public void DropColumn_IndexedColumn_Throws()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, name TEXT, age INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_name ON t(name)");
        Assert.ThrowsAny<Exception>(() =>
            DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN name"));
    }

    [Fact]
    public void DropColumn_NonExistent_Throws()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER, name TEXT)");
        Assert.ThrowsAny<Exception>(() =>
            DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN bogus"));
    }

    [Fact]
    public void DropColumn_UsedInGeneratedCol_Throws()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(a INTEGER, b INTEGER, c INTEGER GENERATED ALWAYS AS (a + b) STORED)");
        Assert.ThrowsAny<Exception>(() =>
            DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN a"));
    }

    [Fact]
    public void DropColumn_MiddleColumn_RemainingQueryable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(a INTEGER, b TEXT, c INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(10, 'mid', 30)");
        DbHelper.Exec(_conn, "ALTER TABLE t DROP COLUMN b");
        Assert.Equal("10", DbHelper.Scalar(_conn, "SELECT a FROM t"));
        Assert.Equal("30", DbHelper.Scalar(_conn, "SELECT c FROM t"));
    }
}
