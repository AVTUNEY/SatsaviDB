using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class GroupCommitCoordinatorTests
{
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
            var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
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
            var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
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

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }
}
