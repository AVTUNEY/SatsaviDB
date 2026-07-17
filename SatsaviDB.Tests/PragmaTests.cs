using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class PragmaTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public PragmaTests()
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
    public void TableInfo()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER, name TEXT, age INTEGER)");
        var cols = DbHelper.Column(_conn, "PRAGMA table_info(users)", col: 1);
        Assert.Equal(3, cols.Count);
        Assert.Contains("id", cols);
        Assert.Contains("name", cols);
        Assert.Contains("age", cols);
    }
}

public sealed class PragmaExtrasTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public PragmaExtrasTests()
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
    public void Pragma_ForeignKeys_Set()
    {
        DbHelper.Exec(_conn, "PRAGMA foreign_keys = ON");
        var r = DbHelper.Scalar(_conn, "PRAGMA foreign_keys");
        Assert.Equal("1", r);
    }

    [Fact]
    public void Pragma_JournalMode_Returns()
    {
        var r = DbHelper.Scalar(_conn, "PRAGMA journal_mode");
        Assert.NotNull(r);
    }

    [Fact]
    public void Pragma_CacheSize_SetGet()
    {
        Assert.Equal("2000", DbHelper.Scalar(_conn, "PRAGMA cache_size"));
        DbHelper.Exec(_conn, "PRAGMA cache_size = 200");
        var r = DbHelper.Scalar(_conn, "PRAGMA cache_size");
        Assert.Equal("200", r);
        Assert.Equal(200, _conn.PageCacheSizePages);
    }

    [Fact]
    public void PageCacheSizePages_AppliesBeforeOpenAndAgreesWithPragma()
    {
        using var connection = new SatsaviConnection(":memory:")
        {
            PageCacheSizePages = 500,
        };

        connection.Open();

        Assert.Equal(500, connection.PageCacheSizePages);
        Assert.Equal(500L, connection.ExecuteScalar("PRAGMA cache_size"));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            connection.PageCacheSizePages = 0);
    }

    [Fact]
    public void Pragma_Synchronous_Set()
    {
        DbHelper.Exec(_conn, "PRAGMA synchronous = NORMAL");
        Assert.Equal("1", DbHelper.Scalar(_conn, "PRAGMA synchronous"));
        DbHelper.Exec(_conn, "PRAGMA synchronous = FULL");
        Assert.Equal("2", DbHelper.Scalar(_conn, "PRAGMA synchronous"));
        DbHelper.Exec(_conn, "PRAGMA synchronous = OFF");
        Assert.Equal("0", DbHelper.Scalar(_conn, "PRAGMA synchronous"));
        DbHelper.Exec(_conn, "PRAGMA synchronous = 3");
        Assert.Equal("3", DbHelper.Scalar(_conn, "PRAGMA synchronous"));
    }

    [Fact]
    public void Pragma_PageSize_Returns()
    {
        var r = DbHelper.Scalar(_conn, "PRAGMA page_size");
        Assert.NotNull(r);
    }



    [Fact]
    public void CrossJoin_Cartesian()
    {
        DbHelper.Exec(_conn, "CREATE TEMP TABLE cj_a(v INT)");
        DbHelper.Exec(_conn, "CREATE TEMP TABLE cj_b(v INT)");
        DbHelper.Exec(_conn, "INSERT INTO cj_a VALUES(1),(2),(3)");
        DbHelper.Exec(_conn, "INSERT INTO cj_b VALUES(4),(5),(6)");
        var rows = DbHelper.Column(_conn,
            "SELECT a.v || ',' || b.v FROM cj_a a CROSS JOIN cj_b b ORDER BY 1");

        Assert.Equal(9, rows.Count);
    }



    [Fact]
    public void IsDistinctFrom_NonNull()
        => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT 1 IS DISTINCT FROM 2"));

    [Fact]
    public void IsDistinctFrom_Equal()
        => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT 1 IS DISTINCT FROM 1"));

    [Fact]
    public void IsDistinctFrom_NullVsValue()
        => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT NULL IS DISTINCT FROM 1"));

    [Fact]
    public void IsDistinctFrom_BothNull()
        => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT NULL IS DISTINCT FROM NULL"));

    [Fact]
    public void IsNotDistinctFrom_BothNull()
        => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT NULL IS NOT DISTINCT FROM NULL"));

    [Fact]
    public void IsNotDistinctFrom_Equal()
        => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT 42 IS NOT DISTINCT FROM 42"));

    [Fact]
    public void IsNotDistinctFrom_Differ()
        => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT 1 IS NOT DISTINCT FROM 2"));

    [Fact]
    public void JsonGroupArray_Basic()
    {
        var r = DbHelper.Scalar(_conn,
            "SELECT json_group_array(v) FROM (SELECT 1 AS v UNION ALL SELECT 2 UNION ALL SELECT 3)");
        Assert.Equal("[1,2,3]", r);
    }

    [Fact]
    public void JsonGroupObject_Basic()
    {

        var r = DbHelper.Scalar(_conn,
            "SELECT json_group_object(k,v) FROM (SELECT 'a' AS k, 1 AS v UNION ALL SELECT 'b',2)");
        Assert.NotNull(r);
        Assert.Contains("\"a\"", r!);
        Assert.Contains("\"b\"", r!);
    }

    [Fact]
    public void OrderByCollateNocase()
    {
        DbHelper.Exec(_conn, "CREATE TEMP TABLE coll_t(s TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO coll_t VALUES('banana'),('Apple'),('cherry'),('Apricot')");
        var rows = DbHelper.Column(_conn, "SELECT s FROM coll_t ORDER BY s COLLATE NOCASE");

        Assert.Equal("Apple", rows[0]);
        Assert.Equal("Apricot", rows[1]);
        Assert.Equal("banana", rows[2]);
        Assert.Equal("cherry", rows[3]);
    }
}

public sealed class PragmaHeaderTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public PragmaHeaderTests()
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
    public void PageSize_ReturnsActual()
    {
        var r = DbHelper.Scalar(_conn, "PRAGMA page_size");
        Assert.NotNull(r);
        Assert.True(int.Parse(r!) >= 512);
    }

    [Fact]
    public void PageCount_ReturnsNonZero()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pc_t(x)");
        DbHelper.Exec(_conn, "INSERT INTO pc_t VALUES(1)");
        var r = DbHelper.Scalar(_conn, "PRAGMA page_count");
        Assert.NotNull(r);
        Assert.True(int.Parse(r!) >= 1);
    }

    [Fact]
    public void UserVersion_RoundTrip()
    {
        var before = DbHelper.Scalar(_conn, "PRAGMA user_version");
        Assert.Equal("0", before);
        DbHelper.Exec(_conn, "PRAGMA user_version = 42");
        var after = DbHelper.Scalar(_conn, "PRAGMA user_version");
        Assert.Equal("42", after);
    }

    [Fact]
    public void ApplicationId_RoundTrip()
    {
        var before = DbHelper.Scalar(_conn, "PRAGMA application_id");
        Assert.Equal("0", before);
        DbHelper.Exec(_conn, "PRAGMA application_id = 12345");
        var after = DbHelper.Scalar(_conn, "PRAGMA application_id");
        Assert.Equal("12345", after);
    }

    [Fact]
    public void SchemaVersion_ReturnsValue()
    {
        var r = DbHelper.Scalar(_conn, "PRAGMA schema_version");
        Assert.NotNull(r);
        Assert.True(int.TryParse(r, out _));
    }

    [Fact]
    public void ForeignKeyCheck_Empty_WhenNoViolations()
    {
        DbHelper.Exec(_conn, "CREATE TABLE fk_parent(id INTEGER PRIMARY KEY)");
        DbHelper.Exec(_conn, "CREATE TABLE fk_child(id INTEGER, pid INTEGER REFERENCES fk_parent(id))");
        DbHelper.Exec(_conn, "INSERT INTO fk_parent VALUES(1),(2)");
        DbHelper.Exec(_conn, "INSERT INTO fk_child VALUES(10,1),(11,2)");
        var rows = DbHelper.Column(_conn, "PRAGMA foreign_key_check");
        Assert.Empty(rows);
    }
}

public class CaseSensitiveLikePragmaTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public CaseSensitiveLikePragmaTests()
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
    public void Like_CaseInsensitiveByDefault()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(v TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES('Hello'),('WORLD'),('foo')");
        var rows = DbHelper.Column(_conn, "SELECT v FROM t WHERE v LIKE 'h%'");
        Assert.Contains("Hello", rows);
    }

    [Fact]
    public void Like_CaseSensitiveAfterPragma()
    {
        DbHelper.Exec(_conn, "PRAGMA case_sensitive_like = 1");
        DbHelper.Exec(_conn, "CREATE TABLE t(v TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES('Hello'),('hello'),('HELLO')");
        var rows = DbHelper.Column(_conn, "SELECT v FROM t WHERE v LIKE 'hello'");
        Assert.Single(rows);
        Assert.Equal("hello", rows[0]);
    }

    [Fact]
    public void Like_ResetsToInsensitiveOnZero()
    {
        DbHelper.Exec(_conn, "PRAGMA case_sensitive_like = 1");
        DbHelper.Exec(_conn, "PRAGMA case_sensitive_like = 0");
        DbHelper.Exec(_conn, "CREATE TABLE t(v TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES('Hello'),('hello')");
        var rows = DbHelper.Column(_conn, "SELECT v FROM t WHERE v LIKE 'hello'");
        Assert.Equal(2, rows.Count);
    }
}

public class VacuumTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public VacuumTests()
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
    public void Vacuum_DoesNotThrow()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a'),(2,'b'),(3,'c')");
        DbHelper.Exec(_conn, "DELETE FROM t WHERE id = 2");
        DbHelper.Exec(_conn, "VACUUM");
        var rows = DbHelper.Column(_conn, "SELECT v FROM t ORDER BY id");
        Assert.Equal(new[] { "a", "c" }, rows);
    }

    [Fact]
    public void Vacuum_PreservesAllData()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
        for (int i = 1; i <= 20; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t VALUES({i},'row{i}')");
        DbHelper.Exec(_conn, "DELETE FROM t WHERE id % 3 = 0");
        DbHelper.Exec(_conn, "VACUUM");
        var count = DbHelper.Scalar(_conn, "SELECT count(*) FROM t");
        Assert.Equal("14", count);
    }
}

public class WithoutRowidTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public WithoutRowidTests()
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
    public void WithoutRowid_BasicInsertAndSelect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT) WITHOUT ROWID");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'alice'),(2,'bob'),(3,'charlie')");
        var rows = DbHelper.Column(_conn, "SELECT name FROM t ORDER BY id");
        Assert.Equal(new[] { "alice", "bob", "charlie" }, rows);
    }

    [Fact]
    public void WithoutRowid_SelectById()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, val TEXT) WITHOUT ROWID");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(10,'ten'),(20,'twenty')");
        var r = DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id = 10");
        Assert.Equal("ten", r);
    }

    [Fact]
    public void WithoutRowid_TableConstraintPk()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(a INTEGER, b TEXT, PRIMARY KEY(a)) WITHOUT ROWID");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(5,'five')");
        var r = DbHelper.Scalar(_conn, "SELECT b FROM t WHERE a = 5");
        Assert.Equal("five", r);
    }

    [Fact]
    public void WithoutRowid_Update()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT) WITHOUT ROWID");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'old')");
        DbHelper.Exec(_conn, "UPDATE t SET v = 'new' WHERE id = 1");
        var r = DbHelper.Scalar(_conn, "SELECT v FROM t WHERE id = 1");
        Assert.Equal("new", r);
    }
}

public class StatefulPragmaTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public StatefulPragmaTests()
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
    public void WritableSchema_GetAndSet()
    {
        var before = DbHelper.Scalar(_conn, "PRAGMA writable_schema");
        Assert.Equal(0L, Convert.ToInt64(before));
        DbHelper.Exec(_conn, "PRAGMA writable_schema = ON");
        var after = DbHelper.Scalar(_conn, "PRAGMA writable_schema");
        Assert.Equal(1L, Convert.ToInt64(after));
    }

    [Fact]
    public void RecursiveTriggers_GetAndSet()
    {
        DbHelper.Exec(_conn, "PRAGMA recursive_triggers = OFF");
        var val = DbHelper.Scalar(_conn, "PRAGMA recursive_triggers");
        Assert.Equal(0L, Convert.ToInt64(val));
        DbHelper.Exec(_conn, "PRAGMA recursive_triggers = ON");
        var val2 = DbHelper.Scalar(_conn, "PRAGMA recursive_triggers");
        Assert.Equal(1L, Convert.ToInt64(val2));
    }

    [Fact]
    public void ReadUncommitted_GetAndSet()
    {
        var before = DbHelper.Scalar(_conn, "PRAGMA read_uncommitted");
        Assert.Equal(0L, Convert.ToInt64(before));
        DbHelper.Exec(_conn, "PRAGMA read_uncommitted = 1");
        var after = DbHelper.Scalar(_conn, "PRAGMA read_uncommitted");
        Assert.Equal(1L, Convert.ToInt64(after));
    }

    [Fact]
    public void AutoVacuum_GetAndSet()
    {
        var before = DbHelper.Scalar(_conn, "PRAGMA auto_vacuum");
        Assert.Equal(0L, Convert.ToInt64(before));
        DbHelper.Exec(_conn, "PRAGMA auto_vacuum = FULL");
        var after = DbHelper.Scalar(_conn, "PRAGMA auto_vacuum");
        Assert.Equal(1L, Convert.ToInt64(after));
        DbHelper.Exec(_conn, "PRAGMA auto_vacuum = 0");
        var after2 = DbHelper.Scalar(_conn, "PRAGMA auto_vacuum");
        Assert.Equal(0L, Convert.ToInt64(after2));
    }

    [Fact]
    public void LockingMode_GetAndSet()
    {
        var before = DbHelper.Scalar(_conn, "PRAGMA locking_mode");
        Assert.Equal("normal", before?.ToString()?.ToLowerInvariant());
        DbHelper.Exec(_conn, "PRAGMA locking_mode = exclusive");
        var after = DbHelper.Scalar(_conn, "PRAGMA locking_mode");
        Assert.Equal("exclusive", after?.ToString()?.ToLowerInvariant());
    }

    [Fact]
    public void Encoding_GetAndSet()
    {
        var before = DbHelper.Scalar(_conn, "PRAGMA encoding");
        Assert.Contains("UTF", before?.ToString()?.ToUpperInvariant() ?? "");
        DbHelper.Exec(_conn, "PRAGMA encoding = 'UTF-16'");
        var after = DbHelper.Scalar(_conn, "PRAGMA encoding");
        Assert.Equal("UTF-16", after?.ToString()?.ToUpperInvariant());
    }

    [Fact]
    public void DeferForeignKeys_GetAndSet()
    {
        var before = DbHelper.Scalar(_conn, "PRAGMA defer_foreign_keys");
        Assert.Equal(0L, Convert.ToInt64(before));
        DbHelper.Exec(_conn, "PRAGMA defer_foreign_keys = ON");
        var after = DbHelper.Scalar(_conn, "PRAGMA defer_foreign_keys");
        Assert.Equal(1L, Convert.ToInt64(after));
    }
}
