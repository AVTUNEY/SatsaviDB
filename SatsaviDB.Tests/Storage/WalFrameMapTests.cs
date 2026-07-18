using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalFrameMapTests
{
    [Fact]
    public void PublishedFrameMap_IsVisibleAcrossIndexHandles()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"satsavi-wal-map-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string database = Path.Combine(dir, "map.satsavi");
        try
        {
            using var writer = new WalIndexFile(database);
            var frames = new List<(uint FrameNo, uint Pgno)>
            {
                (1, 11), (2, 12), (3, 11), (4, 99),
            };
            var published = writer.Publish(7, 101, 202, 4, 120, frames);

            using var reader = new WalIndexFile(database);
            var observed = reader.ReadState();
            Assert.Equal(published, observed);

            var changes = new List<WalFrameMapEntry>();
            Assert.True(reader.TryReadFrameMap(observed, 1, changes));
            Assert.Equal(new[]
            {
                new WalFrameMapEntry(2, 12),
                new WalFrameMapEntry(3, 11),
                new WalFrameMapEntry(4, 99),
            }, changes);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(dir);
        }
    }

    [Fact]
    public void FrameMap_RejectsSnapshotAfterLaterPublication()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"satsavi-wal-map-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string database = Path.Combine(dir, "map.satsavi");
        try
        {
            using var index = new WalIndexFile(database);
            var frames = new List<(uint FrameNo, uint Pgno)> { (1, 4) };
            var stale = index.Publish(1, 10, 20, 1, 3, frames);
            frames.Add((2, 5));
            index.Publish(1, 10, 20, 2, 3, frames);

            var changes = new List<WalFrameMapEntry>();
            Assert.False(index.TryReadFrameMap(stale, 0, changes));
            Assert.Empty(changes);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(dir);
        }
    }

    [Fact]
    public void IncrementalCommitPublication_PreservesEarlierFrameMappings()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"satsavi-wal-map-delta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string database = Path.Combine(dir, "map.satsavi");
        try
        {
            using var index = new WalIndexFile(database);
            var frames = new List<(uint FrameNo, uint Pgno)>
            {
                (1, 10), (2, 20),
            };
            var first = index.Publish(3, 100, 200, 2, 8, frames);
            frames.Add((3, 30));
            frames.Add((4, 20));

            Assert.True(index.TryPublish(first.Sequence, 3, 100, 200, 4, 9,
                out var second, frames));

            var changes = new List<WalFrameMapEntry>();
            Assert.True(index.TryReadFrameMap(second, 1, changes));
            Assert.Equal(new[]
            {
                new WalFrameMapEntry(2, 20),
                new WalFrameMapEntry(3, 30),
                new WalFrameMapEntry(4, 20),
            }, changes);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(dir);
        }
    }

    [Fact]
    public void CommitFence_RejectsStalePublicationSequence()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"satsavi-wal-fence-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string database = Path.Combine(dir, "fence.satsavi");
        try
        {
            using var index = new WalIndexFile(database);
            var first = index.Publish(1, 10, 20, 1, 2);
            var second = index.Publish(1, 10, 20, 2, 2);

            Assert.False(index.TryPublish(first.Sequence, 1, 10, 20, 3, 2,
                out var observed));
            Assert.Equal(second.Sequence, observed.Sequence);
            Assert.Equal((uint)2, observed.CommittedFrame);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(dir);
        }
    }
}
