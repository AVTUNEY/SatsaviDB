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
        string dbPath = Path.Combine(tempDir, "test.db");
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
    public void Reopen_AfterCrashAfterJournalDelete_KeepsCommittedWrite()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        string dbPath = Path.Combine(tempDir, "test.db");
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
}
