using System;
using System.IO;
using System.Diagnostics;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class TransactionIsolationAndLockingTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public TransactionIsolationAndLockingTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Isolation_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.satsavi");

        using var conn = Open();
        DbHelper.Exec(conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, value TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES (1, 'one')");
    }

    public void Dispose()
    {
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public void BeginImmediate_BlocksSecondWriter()
    {
        using var first = Open();
        using var second = Open();

        DbHelper.Exec(first, "BEGIN IMMEDIATE");

        Assert.Throws<SatsaviException>(() => DbHelper.Exec(second, "BEGIN IMMEDIATE"));

        DbHelper.Exec(first, "ROLLBACK");
    }

    [Fact]
    public void BusyTimeout_WaitsBeforeReturningBusy()
    {
        using var first = Open();
        using var second = Open();
        second.BusyTimeout = 75;
        DbHelper.Exec(first, "BEGIN IMMEDIATE");

        var elapsed = Stopwatch.StartNew();
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(second, "BEGIN IMMEDIATE"));
        elapsed.Stop();

        Assert.True(elapsed.ElapsedMilliseconds >= 50, $"Busy timeout returned after {elapsed.ElapsedMilliseconds} ms.");
        DbHelper.Exec(first, "ROLLBACK");
    }

    [Fact]
    public void BusyTimeout_Pragma_SetGet()
    {
        using var connection = Open();

        DbHelper.Exec(connection, "PRAGMA busy_timeout=125");

        Assert.Equal("125", DbHelper.Scalar(connection, "PRAGMA busy_timeout"));
        Assert.Equal(125, connection.BusyTimeout);
    }

    [Fact]
    public void BeginExclusive_BlockedByActiveReader()
    {
        using var reader = Open();
        using var writer = Open();

        DbHelper.Exec(reader, "BEGIN");
        Assert.Equal("1", DbHelper.Scalar(reader, "SELECT COUNT(*) FROM items"));

        Assert.Throws<SatsaviException>(() => DbHelper.Exec(writer, "BEGIN EXCLUSIVE"));

        DbHelper.Exec(reader, "ROLLBACK");
    }

    [Fact]
    public void UncommittedWrite_IsNotVisibleAcrossConnections()
    {
        using var writer = Open();
        using var reader = Open();

        DbHelper.Exec(writer, "BEGIN IMMEDIATE");
        DbHelper.Exec(writer, "INSERT INTO items VALUES (2, 'two')");

        Assert.Equal("1", DbHelper.Scalar(reader, "SELECT COUNT(*) FROM items"));

        DbHelper.Exec(writer, "ROLLBACK");
    }

    [Fact]
    public void CommittedWrite_IsVisibleAcrossConnections()
    {
        using var writer = Open();
        using var reader = Open();

        DbHelper.Exec(writer, "BEGIN IMMEDIATE");
        DbHelper.Exec(writer, "INSERT INTO items VALUES (2, 'two')");
        DbHelper.Exec(writer, "COMMIT");

        Assert.Equal("2", DbHelper.Scalar(reader, "SELECT COUNT(*) FROM items"));
    }

    [Fact]
    public void ActiveDeferredReadTransaction_KeepsStableSnapshotAcrossStatements()
    {
        using (var setup = Open())
            DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");

        using var reader = Open();
        using var writer = Open();

        DbHelper.Exec(reader, "BEGIN");
        Assert.Equal("1", DbHelper.Scalar(reader, "SELECT COUNT(*) FROM items"));

        DbHelper.Exec(writer, "BEGIN IMMEDIATE");
        DbHelper.Exec(writer, "INSERT INTO items VALUES (2, 'two')");
        DbHelper.Exec(writer, "COMMIT");

        Assert.Equal("1", DbHelper.Scalar(reader, "SELECT COUNT(*) FROM items"));

        DbHelper.Exec(reader, "ROLLBACK");
    }

    [Fact]
    public void RollbackJournalCommit_IsBlockedByActiveReadTransaction()
    {
        using var reader = Open();
        using var writer = Open();

        DbHelper.Exec(reader, "BEGIN");
        Assert.Equal("1", DbHelper.Scalar(reader, "SELECT COUNT(*) FROM items"));

        DbHelper.Exec(writer, "BEGIN IMMEDIATE");
        DbHelper.Exec(writer, "INSERT INTO items VALUES (2, 'two')");
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(writer, "COMMIT"));

        Assert.Equal("1", DbHelper.Scalar(reader, "SELECT COUNT(*) FROM items"));
        DbHelper.Exec(reader, "ROLLBACK");
    }

    [Fact]
    public void FailedStatement_DoesNotAbortExplicitTransaction()
    {
        using var conn = Open();

        DbHelper.Exec(conn, "BEGIN");
        DbHelper.Exec(conn, "INSERT INTO items VALUES (2, 'two')");

        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(conn, "THIS IS NOT SQL"));

        DbHelper.Exec(conn, "INSERT INTO items VALUES (3, 'three')");
        DbHelper.Exec(conn, "COMMIT");

        Assert.Equal("3", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM items"));
    }

    [Fact]
    public void SavepointRollbackInsideExplicitTransaction_PreservesOuterChanges()
    {
        using var conn = Open();

        DbHelper.Exec(conn, "BEGIN");
        DbHelper.Exec(conn, "INSERT INTO items VALUES (2, 'two')");
        DbHelper.Exec(conn, "SAVEPOINT inner_sp");
        DbHelper.Exec(conn, "INSERT INTO items VALUES (3, 'three')");
        DbHelper.Exec(conn, "ROLLBACK TO SAVEPOINT inner_sp");
        DbHelper.Exec(conn, "RELEASE SAVEPOINT inner_sp");
        DbHelper.Exec(conn, "COMMIT");

        Assert.Equal("1,2", string.Join(",", DbHelper.Column(conn, "SELECT id FROM items ORDER BY id")));
    }

    [Fact]
    public void Reopen_AfterCrashCommittingExplicitTransactionWithSavepointRollback_RollsBackTransaction()
    {
        SatsaviConnection? conn = null;
        SatsaviConnection? recovered = null;

        try
        {
            conn = Open();
            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "INSERT INTO items VALUES (2, 'outer')");
            DbHelper.Exec(conn, "SAVEPOINT inner_sp");
            DbHelper.Exec(conn, "INSERT INTO items VALUES (3, 'inner')");
            DbHelper.Exec(conn, "ROLLBACK TO SAVEPOINT inner_sp");
            DbHelper.Exec(conn, "RELEASE SAVEPOINT inner_sp");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(conn, "COMMIT"));
            Assert.Equal(PagerCrashPoint.AfterDatabasePageWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();
            conn = null;

            recovered = Open();

            Assert.Equal("1", DbHelper.Scalar(recovered, "SELECT COUNT(*) FROM items"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT value FROM items WHERE id = 2"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT value FROM items WHERE id = 3"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            conn?.Dispose();
        }
    }

    private SatsaviConnection Open() => DbHelper.OpenFile(_dbPath);
}
