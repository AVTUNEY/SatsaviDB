using System;
using System.IO;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PagerCrashRecoveryTests
{
    [Theory]
    [InlineData((int)PagerCrashPoint.AfterJournalHeaderWrite)]
    [InlineData((int)PagerCrashPoint.AfterJournalRecordWrite)]
    [InlineData((int)PagerCrashPoint.AfterJournalSync)]
    [InlineData((int)PagerCrashPoint.AfterDatabasePageWrite)]
    [InlineData((int)PagerCrashPoint.AfterDatabaseSync)]
    [InlineData((int)PagerCrashPoint.BeforeJournalDelete)]
    public void Reopen_AfterCrashBeforeJournalDelete_RollsBackUncommittedWrite(int crashPointValue)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE crash_recovery(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO crash_recovery VALUES (1, 'baseline')");
            conn.Dispose();
            conn = DbHelper.OpenFile(dbPath);

            PagerCrashInjection.Configure(point => point == crashPoint);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO crash_recovery VALUES (2, 'pending')"));
            Assert.Equal(crashPoint, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM crash_recovery WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM crash_recovery WHERE id = 2"));
            Assert.False(File.Exists(dbPath + "-journal"));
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
    public void Reopen_AfterHotJournalRecovery_ReportsRecoveryDiagnostic()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;
        SatsaviConnection? clean = null;
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE crash_diag(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO crash_diag VALUES (1, 'baseline')");
            conn.Dispose();
            conn = DbHelper.OpenFile(dbPath);

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO crash_diag VALUES (2, 'pending')"));
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            var events = new List<SatsaviDiagnosticEvent>();
            recovered = new SatsaviConnection(dbPath) { DiagnosticListener = events.Add };
            recovered.Open();
            SatsaviDiagnosticEvent recovery = Assert.Single(events, e => e.Kind == SatsaviDiagnosticKind.Recovery);
            Assert.Equal("open", recovery.Operation);
            Assert.Equal(1L, recovered.GetStorageMetrics().Recoveries);
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM crash_diag WHERE id = 2"));
            recovered.Dispose();
            recovered = null;

            var cleanEvents = new List<SatsaviDiagnosticEvent>();
            clean = new SatsaviConnection(dbPath) { DiagnosticListener = cleanEvents.Add };
            clean.Open();
            Assert.DoesNotContain(cleanEvents, e => e.Kind == SatsaviDiagnosticKind.Recovery);
        }
        finally
        {
            PagerCrashInjection.Clear();
            recovered?.Dispose();
            clean?.Dispose();
            try { conn.Dispose(); }
            catch { }
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void Reopen_AfterCrashAfterJournalDelete_KeepsCommittedWrite()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            DbHelper.Exec(conn, "CREATE TABLE crash_commit(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO crash_commit VALUES (1, 'baseline')");
            conn.Dispose();
            conn = DbHelper.OpenFile(dbPath);

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterJournalDelete);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO crash_commit VALUES (2, 'committed')"));
            Assert.Equal(PagerCrashPoint.AfterJournalDelete, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);

            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM crash_commit WHERE id = 1"));
            Assert.Equal("committed", DbHelper.Scalar(recovered, "SELECT name FROM crash_commit WHERE id = 2"));
            Assert.False(File.Exists(dbPath + "-journal"));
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
    public void Reopen_AfterTinyCacheCrashDuringDirtyPageFlush_RollsBackTransaction()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            DbHelper.Exec(conn, "PRAGMA cache_size = 1");
            DbHelper.Exec(conn, "CREATE TABLE tiny_crash(id INTEGER PRIMARY KEY, name TEXT)");
            DbHelper.Exec(conn, "INSERT INTO tiny_crash VALUES (1, 'baseline')");

            DbHelper.Exec(conn, "BEGIN");
            for (int i = 2; i <= 140; i++)
                DbHelper.Exec(conn, $"INSERT INTO tiny_crash VALUES ({i}, 'pending-{i}')");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "COMMIT"));
            Assert.Equal(PagerCrashPoint.AfterDatabasePageWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(recovered, "PRAGMA cache_size = 1");

            Assert.Equal("1", DbHelper.Scalar(recovered, "SELECT count(*) FROM tiny_crash"));
            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT name FROM tiny_crash WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(recovered, "SELECT name FROM tiny_crash WHERE id = 140"));
            Assert.False(File.Exists(dbPath + "-journal"));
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
    public void Reopen_AfterCrashDuringSplitHeavyCommit_RollsBackTransaction()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? recovered = null;

        try
        {
            DbHelper.Exec(conn, "PRAGMA cache_size = 4");
            DbHelper.Exec(conn, "CREATE TABLE split_crash(id INTEGER PRIMARY KEY, payload TEXT)");
            DbHelper.Exec(conn, "INSERT INTO split_crash VALUES (1, 'baseline')");

            DbHelper.Exec(conn, "BEGIN");
            for (int i = 2; i <= 900; i++)
                DbHelper.Exec(conn, $"INSERT INTO split_crash VALUES ({i}, 'payload-{i}-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx')");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "COMMIT"));
            Assert.Equal(PagerCrashPoint.AfterDatabasePageWrite, ex.Point);
            PagerCrashInjection.Clear();
            conn.SimulateCrashCloseForTests();

            recovered = DbHelper.OpenFile(dbPath);
            Assert.Equal("1", DbHelper.Scalar(recovered, "SELECT count(*) FROM split_crash"));
            Assert.Equal("baseline", DbHelper.Scalar(recovered, "SELECT payload FROM split_crash WHERE id = 1"));
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
            Assert.False(File.Exists(dbPath + "-journal"));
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
}
