using System;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PagerCrashInjectionTests
{
    [Fact]
    public void WriteTransaction_CanBeInterruptedAtJournalHeader()
    {
        var (conn, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE crash_probe(id INTEGER PRIMARY KEY, name TEXT)");

            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterJournalHeaderWrite);

            var ex = Assert.Throws<PagerCrashInjectionException>(() =>
                DbHelper.Exec(conn, "INSERT INTO crash_probe VALUES (1, 'Alice')"));

            Assert.Equal(PagerCrashPoint.AfterJournalHeaderWrite, ex.Point);
        }
        finally
        {
            PagerCrashInjection.Clear();
            conn.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }
}
