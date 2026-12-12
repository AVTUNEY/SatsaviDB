using SatsaviDB;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[Collection("VFS fault serialization")]
public sealed class GroupCommitDurabilityBarrierTests
{
    private const int WriterCount = 4;

    [Fact]
    public async Task FileBackedConcurrentCommitsUseFewerDurabilityBarriersThanCommits()
    {
        string directory = Path.Combine(Path.GetTempPath(),
            $"SatsaviDB_GroupCommitIntegration_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "batch.satsavi");
        var connections = new SatsaviConnection[WriterCount];
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA synchronous=FULL");
                DbHelper.Exec(setup, "PRAGMA wal_autocheckpoint=0");
                DbHelper.Exec(setup,
                    "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER)");
            }

            WalHookVfs vfs = new(new DefaultVfs());
            for (int writer = 0; writer < WriterCount; writer++)
            {
                connections[writer] = WalHookVfs.Open(path, vfs, busyTimeout: 30_000);
                connections[writer].Synchronous = 2;
                connections[writer].WalAutoCheckpoint = 0;
            }

            bool othersQueuedBehindFirstCommit = false;
            vfs.ArmBeforeFirstFrameWrite(() => othersQueuedBehindFirstCommit = SpinWait.SpinUntil(
                () => connections[0].GetStorageMetrics().WaitingWriters >= WriterCount - 1,
                TimeSpan.FromSeconds(30)));
            long barriersBefore = vfs.WalSyncCount;

            using var ready = new CountdownEvent(WriterCount);
            using var start = new ManualResetEventSlim();
            var tasks = Enumerable.Range(0, WriterCount).Select(writer => StartLongRunning(() =>
            {
                ready.Signal();
                start.Wait();
                DbHelper.Exec(connections[writer],
                    $"INSERT INTO commits VALUES ({writer + 1}, {writer})");
            })).ToArray();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            start.Set();
            await Task.WhenAll(tasks);

            Assert.True(vfs.FrameWriteHookFired);
            Assert.True(othersQueuedBehindFirstCommit,
                "the other writers did not queue behind the first commit");
            long barriers = vfs.WalSyncCount - barriersBefore;
            Assert.Equal(1, barriers);
            var metrics = connections[0].GetStorageMetrics();
            Assert.Equal(WriterCount, metrics.GroupCommitSubmissions);
            Assert.InRange(metrics.GroupCommitBatches, 1, WriterCount - 1);
            Assert.Equal(0, metrics.GroupCommitDirectCommits);
            Assert.InRange(metrics.GroupCommitMaxBatchSize, 2, WriterCount);
            Assert.True(metrics.GroupCommitBarrierMilliseconds >= 0);
            using var verifier = DbHelper.OpenFile(path);
            Assert.Equal(WriterCount.ToString(),
                DbHelper.Scalar(verifier, "SELECT COUNT(*) FROM commits"));
        }
        finally
        {
            foreach (var connection in connections) connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static Task StartLongRunning(Action action)
        => Task.Factory.StartNew(action, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
