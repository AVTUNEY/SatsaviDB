using System;
using System.IO;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ExplicitTransactionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly SatsaviConnection _conn;

    public ExplicitTransactionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(_dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT, v TEXT)");
    }

    public void Dispose()
    {
        try { _conn.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void BeginCommitTransaction_PersistsRowsAfterReopen()
    {
        DbHelper.Exec(_conn, "BEGIN TRANSACTION");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a')");
        DbHelper.Exec(_conn, "COMMIT TRANSACTION");

        _conn.Dispose();

        using var reopened = DbHelper.OpenFile(_dbPath);
        Assert.Equal(new[] { "1" }, DbHelper.Column(reopened, "SELECT id FROM t"));
    }

    [Fact]
    public void BeginRollbackTransaction_DiscardsRowsAfterReopen()
    {
        DbHelper.Exec(_conn, "BEGIN TRANSACTION");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a')");
        DbHelper.Exec(_conn, "ROLLBACK TRANSACTION");

        _conn.Dispose();

        using var reopened = DbHelper.OpenFile(_dbPath);
        Assert.Empty(DbHelper.Column(reopened, "SELECT id FROM t"));
    }

    [Fact]
    public void BeginInsideActiveTransaction_Throws()
    {
        DbHelper.Exec(_conn, "BEGIN");

        var ex = Assert.Throws<SatsaviException>(() => DbHelper.Exec(_conn, "BEGIN TRANSACTION"));
        Assert.Contains("cannot start a transaction within a transaction", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CommitWithoutActiveTransaction_Throws()
    {
        var ex = Assert.Throws<SatsaviException>(() => DbHelper.Exec(_conn, "COMMIT"));
        Assert.Contains("cannot commit - no transaction is active", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RollbackWithoutActiveTransaction_Throws()
    {
        var ex = Assert.Throws<SatsaviException>(() => DbHelper.Exec(_conn, "ROLLBACK"));
        Assert.Contains("cannot rollback - no transaction is active", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ApiTransaction_CompletesWhenCommittedViaSql()
    {
        var tx = _conn.BeginTransaction();
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a')");

        DbHelper.Exec(_conn, "COMMIT");

        Assert.False(tx.IsActive);

        using var tx2 = _conn.BeginTransaction();
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(2,'b')");
        tx2.Commit();

        Assert.Equal(new[] { "1", "2" }, DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id"));
    }

    [Fact]
    public void ExecuteNonQuery_ScriptRunsAllStatements()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            BEGIN;
            INSERT INTO t VALUES(1,'a');
            INSERT INTO t VALUES(2,'b');
            COMMIT;
            """;

        var changes = cmd.ExecuteNonQuery();

        Assert.Equal(2, changes);
        Assert.Equal(new[] { "1", "2" }, DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id"));
    }

    [Fact]
    public void ExecuteNonQuery_ScriptRollbackLeavesNoRows()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = """
            BEGIN;
            INSERT INTO t VALUES(1,'a');
            ROLLBACK;
            """;

        var changes = cmd.ExecuteNonQuery();

        Assert.Equal(1, changes);
        Assert.Empty(DbHelper.Column(_conn, "SELECT id FROM t"));
    }

    [Fact]
    public void DisposingConnection_RollsBackActiveTransaction()
    {
        DbHelper.Exec(_conn, "BEGIN");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,'a')");

        _conn.Dispose();

        using var reopened = DbHelper.OpenFile(_dbPath);
        Assert.Empty(DbHelper.Column(reopened, "SELECT id FROM t"));
    }
}
