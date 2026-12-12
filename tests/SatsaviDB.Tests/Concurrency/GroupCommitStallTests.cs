using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class GroupCommitStallTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public GroupCommitStallTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "stall.satsavi");
    }

    public void Dispose()
    {
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public async Task CommitDoesNotWaitForExplicitTransactionQueuedBehindIt()
    {
        using (SatsaviConnection setup = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(setup, "CREATE TABLE t(id INTEGER PRIMARY KEY, owner TEXT)");
        }

        using SatsaviConnection first = DbHelper.OpenFile(_path);
        using SatsaviConnection second = DbHelper.OpenFile(_path);
        first.BusyTimeout = 10_000;
        second.BusyTimeout = 10_000;
        first.Synchronous = 2;
        second.Synchronous = 2;

        DbHelper.Exec(first, "BEGIN IMMEDIATE");
        DbHelper.Exec(first, "INSERT INTO t VALUES(1, 'first')");

        Task secondBegin = Task.Factory.StartNew(
            () => DbHelper.Exec(second, "BEGIN IMMEDIATE"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Assert.True(SpinWait.SpinUntil(() => first.GetStorageMetrics().WaitingWriters >= 1, 5_000));

        Task firstCommit = Task.Factory.StartNew(
            () => DbHelper.Exec(first, "COMMIT"),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await secondBegin.WaitAsync(TimeSpan.FromSeconds(10));
        DbHelper.Exec(second, "INSERT INTO t VALUES(2, 'second')");

        Stopwatch waited = Stopwatch.StartNew();
        bool firstCommitFinished = await Task.WhenAny(firstCommit, Task.Delay(TimeSpan.FromSeconds(3))) == firstCommit;
        waited.Stop();
        DbHelper.Exec(second, "COMMIT");
        await firstCommit.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(firstCommitFinished,
            $"COMMIT of the first transaction waited {waited.ElapsedMilliseconds} ms for the next writer's transaction");
        using SatsaviConnection verifier = DbHelper.OpenFile(_path);
        Assert.Equal("2", DbHelper.Scalar(verifier, "SELECT count(*) FROM t"));
        Assert.Equal("ok", DbHelper.Scalar(verifier, "PRAGMA integrity_check"));
    }
}
