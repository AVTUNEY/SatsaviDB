using System.IO;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalCrashRecoveryTests
{
    [Fact]
    public void Reopen_AfterWalFrameHeaderCrash_IgnoresIncompleteFrame()
    {
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.db");
        SatsaviConnection? recovered = null;

        try
        {
            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterWalFrameHeaderWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'pending')"));
            Assert.Equal(PagerCrashPoint.AfterWalFrameHeaderWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterWalFrameDataCrash_KeepsSingleFrameCommit()
    {
        var (conn, tempDir) = OpenSeededWalDatabase();
        string dbPath = Path.Combine(tempDir, "test.db");
        SatsaviConnection? recovered = null;

        try
        {
            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterWalFrameDataWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (2, 'committed')"));
            Assert.Equal(PagerCrashPoint.AfterWalFrameDataWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 1"));
            Assert.Equal("committed", DbHelper.Scalar(recovered, "SELECT name FROM wal_crash WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterFirstWalFrameDataCrash_IgnoresPartialMultiPageCommit()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.db");
        SatsaviConnection? recovered = null;

        try
        {
            Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
            DbHelper.Exec(conn, "CREATE TABLE wal_a(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "CREATE TABLE wal_b(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO wal_a VALUES (1, 'a-baseline')");
            DbHelper.Exec(conn, "INSERT INTO wal_b VALUES (1, 'b-baseline')");
            DbHelper.Query(conn, "PRAGMA wal_checkpoint");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterWalFrameDataWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
            {
                DbHelper.Exec(conn, "BEGIN");
                DbHelper.Exec(conn, "INSERT INTO wal_a VALUES (2, 'a-pending')");
                DbHelper.Exec(conn, "INSERT INTO wal_b VALUES (2, 'b-pending')");
                DbHelper.Exec(conn, "COMMIT");
            });
            Assert.Equal(PagerCrashPoint.AfterWalFrameDataWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("a-baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_a WHERE id = 1"));
            Assert.Equal("b-baseline", DbHelper.Scalar(recovered, "SELECT name FROM wal_b WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM wal_a WHERE id = 2"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM wal_b WHERE id = 2"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    private static (SatsaviConnection Conn, string TempDir) OpenSeededWalDatabase()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        Assert.Equal("wal", DbHelper.Scalar(conn, "PRAGMA journal_mode = wal"));
        DbHelper.Exec(conn, "CREATE TABLE wal_crash(id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO wal_crash VALUES (1, 'baseline')");
        DbHelper.Query(conn, "PRAGMA wal_checkpoint");
        Assert.Equal("baseline", DbHelper.Scalar(conn, "SELECT name FROM wal_crash WHERE id = 1"));
        return (conn, tempDir);
    }
}
