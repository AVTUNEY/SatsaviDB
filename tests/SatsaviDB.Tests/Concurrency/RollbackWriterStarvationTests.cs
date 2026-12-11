using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RollbackWriterStarvationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public RollbackWriterStarvationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "starve.satsavi");
    }

    public void Dispose()
    {
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public async Task OverlappingReaders_CannotStarveWriterWaitingForExclusiveLock()
    {
        using (SatsaviConnection setup = DbHelper.OpenFile(_path))
        {
            Assert.Equal("delete", DbHelper.Scalar(setup, "PRAGMA journal_mode"));
            DbHelper.Exec(setup, "CREATE TABLE t(x)");
            DbHelper.Exec(setup, "INSERT INTO t VALUES(1)");
        }

        using SatsaviConnection writer = DbHelper.OpenFile(_path);
        SatsaviConnection[] readers = { DbHelper.OpenFile(_path), DbHelper.OpenFile(_path) };
        bool[] reading = new bool[2];
        writer.BusyTimeout = 1_500;
        foreach (SatsaviConnection reader in readers)
            reader.BusyTimeout = 0;

        try
        {
            BeginRead(readers[0]);
            reading[0] = true;
            long contentionBefore = writer.GetStorageMetrics().LockContentions;
            Task<Exception?> write = Task.Factory.StartNew(() =>
            {
                try
                {
                    DbHelper.Exec(writer, "INSERT INTO t VALUES(2)");
                    return null;
                }
                catch (Exception ex)
                {
                    return ex;
                }
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.True(SpinWait.SpinUntil(
                () => writer.GetStorageMetrics().LockContentions > contentionBefore, 5_000));

            int holder = 0;
            int handoffs = 0;
            while (!write.IsCompleted && handoffs < 300)
            {
                int next = 1 - holder;
                try
                {
                    BeginRead(readers[next]);
                    reading[next] = true;
                }
                catch (SatsaviException ex) when (ex.ResultCode == ResultCode.Busy)
                {
                    TryRollback(readers[next]);
                    break;
                }

                DbHelper.Exec(readers[holder], "COMMIT");
                reading[holder] = false;
                holder = next;
                handoffs++;
                Thread.Sleep(10);
            }

            for (int i = 0; i < readers.Length; i++)
            {
                if (reading[i])
                    DbHelper.Exec(readers[i], "COMMIT");
                reading[i] = false;
            }

            Exception? writeError = await write.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(writeError);
            Assert.Equal("2", DbHelper.Scalar(writer, "SELECT count(*) FROM t"));
        }
        finally
        {
            foreach (SatsaviConnection reader in readers)
                reader.Dispose();
        }
    }

    [Fact]
    public void FailedBeginExclusive_DoesNotKeepBlockingNewReaders()
    {
        using (SatsaviConnection setup = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(setup, "CREATE TABLE t(x)");
            DbHelper.Exec(setup, "INSERT INTO t VALUES(1)");
        }

        using SatsaviConnection reader = DbHelper.OpenFile(_path);
        using SatsaviConnection exclusive = DbHelper.OpenFile(_path);
        using SatsaviConnection lateReader = DbHelper.OpenFile(_path);
        exclusive.BusyTimeout = 0;
        lateReader.BusyTimeout = 0;

        BeginRead(reader);
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(exclusive, "BEGIN EXCLUSIVE"));
        Assert.Equal(ResultCode.Busy, error.ResultCode);

        Assert.Equal("1", DbHelper.Scalar(lateReader, "SELECT count(*) FROM t"));
        DbHelper.Exec(reader, "COMMIT");
    }

    private static void BeginRead(SatsaviConnection reader)
    {
        DbHelper.Exec(reader, "BEGIN");
        Assert.NotNull(DbHelper.Scalar(reader, "SELECT count(*) FROM t"));
    }

    private static void TryRollback(SatsaviConnection reader)
    {
        try { DbHelper.Exec(reader, "ROLLBACK"); }
        catch (SatsaviException) { }
    }
}
