using System;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PagerCrashInjectionTests
{
    [Theory]
    [InlineData((int)PagerCrashPoint.AfterJournalHeaderWrite)]
    [InlineData((int)PagerCrashPoint.AfterJournalRecordWrite)]
    [InlineData((int)PagerCrashPoint.AfterDatabasePageWrite)]
    [InlineData((int)PagerCrashPoint.AfterDatabaseSync)]
    [InlineData((int)PagerCrashPoint.AfterJournalSync)]
    [InlineData((int)PagerCrashPoint.BeforeJournalDelete)]
    [InlineData((int)PagerCrashPoint.AfterJournalDelete)]
    public void WriteTransaction_CanBeInterruptedAtCrashPoint(int crashPointValue)
    {
        var crashPoint = (PagerCrashPoint)crashPointValue;
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE crash_probe(id INTEGER PRIMARY KEY, name TEXT)");

            PagerCrashInjection.Configure(point => point == crashPoint);

            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO crash_probe VALUES (1, 'Alice')"));

            Assert.Equal(crashPoint, ex.Point);
        }
        finally
        {
            PagerCrashInjection.Clear();
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }
}
