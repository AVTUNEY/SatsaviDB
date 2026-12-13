using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalIndexStateReadTests
{
    [Fact]
    public async Task PublishedState_NeverGoesBackWhileOthersPublish()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_WalState_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using var index = new WalIndexFile(Path.Combine(directory, "state.satsavi"));
            ulong first = index.Publish(1, 7, 9, 0, 1).Sequence;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            Task publisher = Task.Factory.StartNew(() =>
            {
                for (uint frame = 1; !stop.IsCancellationRequested; frame++)
                    index.Publish(1, 7, 9, frame, 1);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            Task<string?>[] readers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
            {
                ulong latest = first;
                while (!stop.IsCancellationRequested)
                {
                    WalIndexState state = index.ReadState();
                    if (state.Sequence < latest)
                        return $"read sequence {state.Sequence} after {latest}";
                    latest = state.Sequence;
                }

                return null;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

            string?[] problems = await Task.WhenAll(readers);
            stop.Cancel();
            await publisher;
            Assert.All(problems, Assert.Null);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }
}
