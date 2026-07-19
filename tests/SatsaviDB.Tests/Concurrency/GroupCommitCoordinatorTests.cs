using SatsaviDB.Storage;
using SatsaviDB.Storage.Concurrency;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class GroupCommitCoordinatorTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 0)]
    [InlineData(2, 100)]
    [InlineData(7, 100)]
    [InlineData(8, 500)]
    [InlineData(32, 500)]
    public void RecommendedCollectionDelay_TracksWriterPressure(
        int waitingWriters, int expectedMicroseconds)
    {
        var coordinator = new GroupCommitCoordinator();

        Assert.Equal(expectedMicroseconds,
            coordinator.RecommendedCollectionDelayMicroseconds(waitingWriters));
    }

    [Fact]
    public async Task StagedGroupLeaderWaitsForItsFairQueueTurnPastBusyTimeout()
    {
        string directory = Path.Combine(Path.GetTempPath(),
            $"SatsaviDB_GroupCommitTimeout_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "batch.satsavi");
        var connections = new SatsaviConnection[4];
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

            const int writerCount = 4;
            const int rowsPerWriter = 100;
            for (int writer = 0; writer < writerCount; writer++)
            {
                connections[writer] = new SatsaviConnection(path) { BusyTimeout = 1 };
                connections[writer].Open();
                connections[writer].Synchronous = 2;
            }
            using var ready = new CountdownEvent(writerCount);
            using var start = new ManualResetEventSlim();
            var tasks = Enumerable.Range(0, writerCount).Select(writer => StartLongRunning(() =>
            {
                var connection = connections[writer];
                ready.Signal();
                start.Wait();

                for (int retry = 0; ; retry++)
                {
                    try
                    {
                        DbHelper.Exec(connection, "BEGIN IMMEDIATE");
                        break;
                    }
                    catch (SatsaviException ex) when (
                        ex.SatsaviErrorCode == (int)ResultCode.Busy && retry < 2_000)
                    {
                        Thread.Sleep(1);
                    }
                }
                for (int row = 0; row < rowsPerWriter; row++)
                {
                    int id = writer * 10_000 + row;
                    DbHelper.Exec(connection,
                        $"INSERT INTO commits VALUES ({id}, {writer})");
                }
                DbHelper.Exec(connection, "COMMIT");
            })).ToArray();

            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            start.Set();
            await Task.WhenAll(tasks);

            using var verifier = DbHelper.OpenFile(path);
            Assert.Equal((writerCount * rowsPerWriter).ToString(),
                DbHelper.Scalar(verifier, "SELECT COUNT(*) FROM commits"));
            Assert.Equal("ok", DbHelper.Scalar(verifier, "PRAGMA integrity_check"));
        }
        finally
        {
            foreach (var connection in connections) connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public async Task FileBackedConcurrentCommitsUseFewerDurabilityBarriersThanCommits()
    {
        string directory = Path.Combine(Path.GetTempPath(),
            $"SatsaviDB_GroupCommitIntegration_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "batch.satsavi");
        const int writerCount = 4;
        var connections = new SatsaviConnection[writerCount];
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

            var syncBefore = new long[writerCount];
            for (int writer = 0; writer < writerCount; writer++)
            {
                connections[writer] = new SatsaviConnection(path) { BusyTimeout = 5_000 };
                connections[writer].Open();
                connections[writer].Synchronous = 2;
                syncBefore[writer] = connections[writer].GetStorageMetrics().SyncCalls;
            }

            using var ready = new CountdownEvent(writerCount);
            using var start = new ManualResetEventSlim();
            var tasks = Enumerable.Range(0, writerCount).Select(writer => StartLongRunning(() =>
            {
                ready.Signal();
                start.Wait();
                DbHelper.Exec(connections[writer],
                    $"INSERT INTO commits VALUES ({writer + 1}, {writer})");
            })).ToArray();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            start.Set();
            await Task.WhenAll(tasks);

            long syncs = connections.Select((connection, writer) =>
                connection.GetStorageMetrics().SyncCalls - syncBefore[writer]).Sum();
            Assert.InRange(syncs, 1, writerCount - 1);
            var metrics = connections[0].GetStorageMetrics();
            Assert.Equal(writerCount, metrics.GroupCommitSubmissions);
            Assert.InRange(metrics.GroupCommitBatches, 1, writerCount - 1);
            Assert.Equal(0, metrics.GroupCommitDirectCommits);
            Assert.InRange(metrics.GroupCommitMaxBatchSize, 2, writerCount);
            Assert.True(metrics.GroupCommitBarrierMilliseconds >= 0);
            using var verifier = DbHelper.OpenFile(path);
            Assert.Equal(writerCount.ToString(),
                DbHelper.Scalar(verifier, "SELECT COUNT(*) FROM commits"));
        }
        finally
        {
            foreach (var connection in connections) connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public async Task ConfiguredMaximumStartsAdditionalBatches()
    {
        string directory = Path.Combine(Path.GetTempPath(),
            $"SatsaviDB_GroupCommitLimit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "batch.satsavi");
        File.WriteAllBytes(path, Array.Empty<byte>());
        var environment = DatabaseEnvironment.Acquire(path);
        try
        {
            using var ready = new CountdownEvent(6);
            using var start = new ManualResetEventSlim();
            var tasks = Enumerable.Range(0, 6).Select(_ => StartLongRunning(() =>
            {
                ready.Signal();
                start.Wait();
                return environment.CoordinateGroupCommit(
                    () => NoopDisposable.Instance,
                    () => ResultCode.OK,
                    collectionWindowMilliseconds: 25,
                    maxBatchSize: 2);
            })).ToArray();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            start.Set();
            var results = await Task.WhenAll(tasks);

            Assert.All(results, result => Assert.Equal(ResultCode.OK, result));
            var metrics = environment.Metrics();
            Assert.Equal(6, metrics.GroupCommitSubmissions);
            Assert.Equal(3, metrics.GroupCommitBatches);
            Assert.Equal(2, metrics.GroupCommitMaxBatchSize);
        }
        finally
        {
            environment.Release();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public async Task ConcurrentParticipantsShareOneFreezeAndDurabilityBarrier()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_GroupCommit_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "batch.satsavi");
        File.WriteAllBytes(path, Array.Empty<byte>());
        var environment = DatabaseEnvironment.Acquire(path);
        try
        {
            int freezes = 0;
            int barriers = 0;
            using var ready = new CountdownEvent(8);
            using var start = new ManualResetEventSlim();
            var tasks = Enumerable.Range(0, 8).Select(_ => StartLongRunning(() =>
            {
                ready.Signal();
                start.Wait();
                return environment.CoordinateGroupCommit(
                    () =>
                    {
                        Interlocked.Increment(ref freezes);
                        return NoopDisposable.Instance;
                    },
                    () =>
                    {
                        Interlocked.Increment(ref barriers);
                        return ResultCode.OK;
                    },
                    collectionWindowMilliseconds: 25);
            })).ToArray();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            start.Set();

            var results = await Task.WhenAll(tasks);
            Assert.All(results, result => Assert.Equal(ResultCode.OK, result));
            Assert.Equal(1, freezes);
            Assert.Equal(1, barriers);
        }
        finally
        {
            environment.Release();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public async Task BarrierFailureIsReturnedToEveryParticipant()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_GroupCommitFail_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "batch.satsavi");
        File.WriteAllBytes(path, Array.Empty<byte>());
        var environment = DatabaseEnvironment.Acquire(path);
        try
        {
            using var ready = new CountdownEvent(4);
            using var start = new ManualResetEventSlim();
            var tasks = Enumerable.Range(0, 4).Select(_ => StartLongRunning(() =>
            {
                ready.Signal();
                start.Wait();
                return environment.CoordinateGroupCommit(
                    () => NoopDisposable.Instance,
                    () => ResultCode.IoErr,
                    collectionWindowMilliseconds: 25);
            })).ToArray();
            Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
            start.Set();

            var results = await Task.WhenAll(tasks);
            Assert.All(results, result => Assert.Equal(ResultCode.IoErr, result));
        }
        finally
        {
            environment.Release();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public async Task ExistingWriterObservesEveryPublishedConcurrentCommit(
        int groupCommitMaxBatchSize)
    {
        string directory = Path.Combine(Path.GetTempPath(),
            $"SatsaviDB_GroupCommitVisibility_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "visibility.satsavi");
        const int writerCount = 8;
        const int rowsPerWriter = 100;
        var connections = new SatsaviConnection[writerCount];
        try
        {
            using (var setup = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(setup, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(setup, "PRAGMA synchronous=FULL");
                DbHelper.Exec(setup,
                    "CREATE TABLE commits(id INTEGER PRIMARY KEY, writer INTEGER)");
            }

            for (int writer = 0; writer < connections.Length; writer++)
            {
                connections[writer] = new SatsaviConnection(path) { BusyTimeout = 30_000 };
                connections[writer].Open();
                connections[writer].Synchronous = 2;
                connections[writer].GroupCommitMaxBatchSize = groupCommitMaxBatchSize;
            }

            using (var ready = new CountdownEvent(writerCount))
            using (var start = new ManualResetEventSlim())
            {
                var tasks = Enumerable.Range(0, writerCount).Select(writer => StartLongRunning(() =>
                {
                    ready.Signal();
                    start.Wait();
                    for (int row = 0; row < rowsPerWriter; row++)
                    {
                        long id = writer * 1_000_000_000L + row + 1;
                        DbHelper.Exec(connections[writer],
                            $"INSERT INTO commits VALUES ({id}, {writer})");
                    }
                })).ToArray();
                Assert.True(ready.Wait(TimeSpan.FromSeconds(5)));
                start.Set();
                await Task.WhenAll(tasks);
            }

            long expected = writerCount * rowsPerWriter;
            Assert.Equal(expected.ToString(),
                DbHelper.Scalar(connections[0], "SELECT COUNT(*) FROM commits"));
            using var verifier = DbHelper.OpenFile(path);
            Assert.Equal(expected.ToString(),
                DbHelper.Scalar(verifier, "SELECT COUNT(*) FROM commits"));
            Assert.Equal("ok", DbHelper.Scalar(verifier, "PRAGMA integrity_check"));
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

    private static Task<T> StartLongRunning<T>(Func<T> action)
        => Task.Factory.StartNew(action, CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
