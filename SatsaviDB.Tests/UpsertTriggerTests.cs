using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class UpsertReturningTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public UpsertReturningTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 'original')");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void InsertOrIgnoreKeepsExisting()
    {
        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO t VALUES (1, 'ignored')");
        Assert.Equal("original", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }

    [Fact]
    public void InsertOrReplaceOverwrites()
    {
        DbHelper.Exec(_conn, "INSERT OR REPLACE INTO t VALUES (1, 'replaced')");
        Assert.Equal("replaced", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }

    [Fact]
    public void InsertOrIgnoreNewRow()
    {
        DbHelper.Exec(_conn, "INSERT OR IGNORE INTO t VALUES (2, 'new')");
        Assert.Equal("new", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=2"));
    }

    [Fact]
    public void OnConflictDoUpdateInsertNew()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (3, 'first') ON CONFLICT(id) DO UPDATE SET val='upserted'");
        Assert.Equal("first", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=3"));
    }

    [Fact]
    public void OnConflictDoUpdateExisting()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (3, 'first') ON CONFLICT(id) DO UPDATE SET val='upserted'");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (3, 'second') ON CONFLICT(id) DO UPDATE SET val='upserted'");
        Assert.Equal("upserted", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=3"));
    }

    [Fact]
    public void InsertReturning()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ret (id INTEGER PRIMARY KEY, name TEXT)");
        var rows = new List<string>();
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "INSERT INTO ret VALUES (10, 'alice') RETURNING name";
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read()) rows.Add(rdr.GetValue(0)?.ToString() ?? "null");
        Assert.Equal(["alice"], rows);
    }
}

public sealed class ExcludedUpsertTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    public ExcludedUpsertTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT PRIMARY KEY, val INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,10)");
    }
    public void Dispose() => _conn.Dispose();

    [Fact]
    public void Excluded_UsesInsertedValue()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,99) ON CONFLICT(id) DO UPDATE SET val=excluded.val");
        Assert.Equal("99", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }

    [Fact]
    public void DoUpdateWhere_UpdatesWhenTrue()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,200) ON CONFLICT(id) DO UPDATE SET val=excluded.val WHERE excluded.val > t.val");
        Assert.Equal("200", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }

    [Fact]
    public void DoUpdateWhere_SkipsWhenFalse()
    {
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,5) ON CONFLICT(id) DO UPDATE SET val=excluded.val WHERE excluded.val > t.val");
        Assert.Equal("10", DbHelper.Scalar(_conn, "SELECT val FROM t WHERE id=1"));
    }
}

public class TriggerTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public TriggerTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE target (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE audit_log (msg TEXT)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER trg_after_insert
            AFTER INSERT ON target FOR EACH ROW
            BEGIN INSERT INTO audit_log VALUES ('inserted'); END");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void TriggerFiresOnInsert()
    {
        DbHelper.Exec(_conn, "INSERT INTO target VALUES (1, 'alice')");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM audit_log WHERE msg='inserted'"));
    }

    [Fact]
    public void DroppedTriggerDoesNotFire()
    {
        DbHelper.Exec(_conn, "INSERT INTO target VALUES (1, 'alice')");
        DbHelper.Exec(_conn, "DROP TRIGGER IF EXISTS trg_after_insert");
        DbHelper.Exec(_conn, "INSERT INTO target VALUES (2, 'bob')");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM audit_log WHERE msg='inserted'"));
    }
}

public sealed class RaiseFunctionTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    public RaiseFunctionTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE items(id INT PRIMARY KEY, val INT)");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES(1,10)");
        DbHelper.Exec(_conn, @"CREATE TRIGGER chk_val BEFORE INSERT ON items
            BEGIN SELECT RAISE(ABORT,'negative val') WHERE NEW.val < 0; END");
    }
    public void Dispose() => _conn.Dispose();

    [Fact]
    public void RaiseAbort_ThrowsOnBadInsert()
    {
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO items VALUES(2,-1)"));
    }

    [Fact]
    public void RaiseAbort_AllowsGoodInsert()
    {
        DbHelper.Exec(_conn, "INSERT INTO items VALUES(2,5)");
        Assert.Equal("5", DbHelper.Scalar(_conn, "SELECT val FROM items WHERE id=2"));
    }
}
