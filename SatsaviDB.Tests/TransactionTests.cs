using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SavepointTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public SavepointTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT, v TEXT)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Savepoint_RollbackTo_DiscardsSinceSavepoint()
    {
        DbHelper.Exec(_conn, "BEGIN");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a')");
        DbHelper.Exec(_conn, "SAVEPOINT sp1");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(2,'b')");
        DbHelper.Exec(_conn, "ROLLBACK TO SAVEPOINT sp1");
        DbHelper.Exec(_conn, "COMMIT");
        var rows = DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id");
        Assert.Equal(new[] { "1" }, rows);
    }

    [Fact]
    public void Savepoint_Release_CommitsSavepoint()
    {
        DbHelper.Exec(_conn, "BEGIN");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a')");
        DbHelper.Exec(_conn, "SAVEPOINT sp1");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(2,'b')");
        DbHelper.Exec(_conn, "RELEASE SAVEPOINT sp1");
        DbHelper.Exec(_conn, "COMMIT");
        var rows = DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id");
        Assert.Equal(new[] { "1", "2" }, rows);
    }

    [Fact]
    public void Savepoint_NestedRollback()
    {
        DbHelper.Exec(_conn, "BEGIN");
        DbHelper.Exec(_conn, "SAVEPOINT sp1");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a')");
        DbHelper.Exec(_conn, "SAVEPOINT sp2");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(2,'b')");
        DbHelper.Exec(_conn, "ROLLBACK TO SAVEPOINT sp2");
        DbHelper.Exec(_conn, "RELEASE sp1");
        DbHelper.Exec(_conn, "COMMIT");
        var rows = DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id");
        Assert.Equal(new[] { "1" }, rows);
    }
}
