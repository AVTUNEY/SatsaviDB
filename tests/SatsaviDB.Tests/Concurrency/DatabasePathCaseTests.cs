using System;
using System.IO;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class DatabasePathCaseTests : IDisposable
{
    private readonly string _tempDir;

    public DatabasePathCaseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public void PathsDifferingOnlyInCase_ShareWriterRoleOnlyWhenTheyNameTheSameFile()
    {
        string lowerPath = Path.Combine(_tempDir, "case.satsavi");
        string upperPath = Path.Combine(_tempDir, "CASE.satsavi");
        using SatsaviConnection lower = DbHelper.OpenFile(lowerPath);
        bool sameFile = File.Exists(upperPath);
        using SatsaviConnection upper = DbHelper.OpenFile(upperPath);
        lower.BusyTimeout = 0;
        upper.BusyTimeout = 0;
        DbHelper.Exec(lower, "PRAGMA journal_mode=wal");
        if (!sameFile)
            DbHelper.Exec(upper, "PRAGMA journal_mode=wal");
        DbHelper.Exec(lower, "CREATE TABLE IF NOT EXISTS t(x)");
        DbHelper.Exec(upper, "CREATE TABLE IF NOT EXISTS t(x)");

        DbHelper.Exec(lower, "BEGIN IMMEDIATE");
        try
        {
            if (sameFile)
            {
                var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(upper, "BEGIN IMMEDIATE"));
                Assert.Equal(ResultCode.Busy, error.ResultCode);
            }
            else
            {
                DbHelper.Exec(upper, "BEGIN IMMEDIATE");
                DbHelper.Exec(upper, "INSERT INTO t VALUES('upper')");
                DbHelper.Exec(upper, "COMMIT");
                Assert.True(File.Exists(upperPath + "-shm.writer-lock"));
                Assert.Equal(1, upper.GetStorageMetrics().ActiveConnections);
            }
        }
        finally
        {
            DbHelper.Exec(lower, "ROLLBACK");
        }

        Assert.Equal(sameFile ? 2 : 1, lower.GetStorageMetrics().ActiveConnections);
    }
}
