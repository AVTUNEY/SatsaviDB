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

    [Fact]
    public void Savepoint_OutsideTransaction_HidesChangesUntilOutermostRelease()
    {
        string path = Path.Combine(_tempDir, "test.satsavi");
        using var reader = DbHelper.OpenFile(path);
        DbHelper.Exec(_conn, "SAVEPOINT outer_sp");
        Assert.True(_conn.InExplicitTransaction);
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a')");
        DbHelper.Exec(_conn, "SAVEPOINT inner_sp");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(2,'b')");
        DbHelper.Exec(_conn, "RELEASE inner_sp");
        Assert.Equal("0", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));

        DbHelper.Exec(_conn, "RELEASE outer_sp");

        Assert.False(_conn.InExplicitTransaction);
        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));
        _conn.Dispose();
        using var reopened = DbHelper.OpenFile(path);
        Assert.Equal(new[] { "1", "2" }, DbHelper.Column(reopened, "SELECT id FROM t ORDER BY id"));
    }

    [Fact]
    public void Savepoint_OpenDoesNotCopyTheEntireFileBackedPageCache()
    {
        var payload = new string('x', 1000);
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 400; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t VALUES({i},'{payload}')");
        DbHelper.Exec(_conn, "COMMIT");

        using (var scan = _conn.CreateCommand())
        {
            scan.CommandText = "SELECT v FROM t";
            using var reader = scan.ExecuteReader();
            while (reader.Read())
                _ = reader.GetBlobLength(0);
        }

        DbHelper.Exec(_conn, "BEGIN");
        long before = GC.GetAllocatedBytesForCurrentThread();
        DbHelper.Exec(_conn, "SAVEPOINT allocation_probe");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        DbHelper.Exec(_conn, "ROLLBACK");

        Assert.True(allocated < 32 * 1024,
            $"Opening the savepoint allocated {allocated:N0} bytes.");
    }
}
