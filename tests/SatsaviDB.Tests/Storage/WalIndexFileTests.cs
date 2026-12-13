using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalIndexFileTests
{
    [Fact]
    public void Publish_UsesNewestValidRedundantHeader()
    {
        string directory = CreateDirectory();
        string database = Path.Combine(directory, "index.satsavi");
        try
        {
            using (var index = new WalIndexFile(database))
            {
                index.Publish(3, 11, 12, 40, 9);
                index.Publish(3, 11, 12, 55, 10);
                Assert.Equal((uint)55, index.ReadState().CommittedFrame);
            }

            using (var file = new FileStream(database + "-shm", FileMode.Open, FileAccess.Write,
                       FileShare.ReadWrite))
            {
                file.Position = 0;
                file.Write(new byte[64]);
                file.Flush(true);
            }

            using var reopened = new WalIndexFile(database);
            Assert.Equal((uint)40, reopened.ReadState().CommittedFrame);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void ReaderSlots_ExposeOldestSnapshotAndReleaseCleanly()
    {
        string directory = CreateDirectory();
        string database = Path.Combine(directory, "readers.satsavi");
        try
        {
            using var index = new WalIndexFile(database);
            using var newer = index.RegisterReader(new WalReaderSnapshot(7, 90), 1000, default);
            using (var older = index.RegisterReader(new WalReaderSnapshot(7, 40), 1000, default))
                Assert.Equal((uint)40, index.OldestReaderFrame(7, 120));
            Assert.Equal((uint)90, index.OldestReaderFrame(7, 120));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void WriterLock_SerializesIndependentIndexHandles()
    {
        string directory = CreateDirectory();
        string database = Path.Combine(directory, "writer.satsavi");
        try
        {
            using var first = new WalIndexFile(database);
            using var second = new WalIndexFile(database);
            using var lease = first.AcquireWriter(1000, default);
            var busy = Assert.Throws<SatsaviException>(() => second.AcquireWriter(20, default));
            Assert.Equal((int)ResultCode.Busy, busy.SatsaviErrorCode);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void StagedHead_RemainsInvisibleUntilAtomicPromotion()
    {
        string directory = CreateDirectory();
        string database = Path.Combine(directory, "staged.satsavi");
        try
        {
            using var index = new WalIndexFile(database);
            var initial = index.Publish(4, 21, 22, 1, 3,
                new[] { (FrameNo: 1u, Pgno: 1u) });
            var frames = new[]
            {
                (FrameNo: 1u, Pgno: 1u),
                (FrameNo: 2u, Pgno: 7u),
            };

            Assert.True(index.TryStage(initial.Sequence, 4, 21, 22, 2, 4,
                out var staged, frames));

            var stillPublished = index.ReadState();
            Assert.Equal(initial.Sequence, stillPublished.Sequence);
            Assert.Equal((uint)1, stillPublished.CommittedFrame);
            Assert.Equal((uint)2, index.ReadStagedState().CommittedFrame);

            Assert.True(index.TryPromoteStaged(initial.Sequence, staged.Sequence,
                out var promoted, frames));
            Assert.Equal((uint)2, promoted.CommittedFrame);
            Assert.Equal((uint)4, promoted.DatabasePages);
            Assert.True(index.ReadStagedState().IsEmpty);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void StagedPromotion_RejectsAChangedPublishedBaseline()
    {
        string directory = CreateDirectory();
        string database = Path.Combine(directory, "staged-cas.satsavi");
        try
        {
            using var index = new WalIndexFile(database);
            var initial = index.Publish(2, 31, 32, 1, 2,
                new[] { (FrameNo: 1u, Pgno: 1u) });
            var frames = new[]
            {
                (FrameNo: 1u, Pgno: 1u),
                (FrameNo: 2u, Pgno: 2u),
            };
            Assert.True(index.TryStage(initial.Sequence, 2, 31, 32, 2, 2,
                out var staged, frames));
            var competing = index.Publish(2, 31, 32, 1, 3,
                new[] { (FrameNo: 1u, Pgno: 1u) });

            Assert.False(index.TryPromoteStaged(initial.Sequence, staged.Sequence,
                out var observed, frames));
            Assert.Equal(competing.Sequence, observed.Sequence);
            Assert.Equal((uint)1, index.ReadState().CommittedFrame);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void StagedBatch_AppendsCommitsInOrderAndPromotesOnlyLatestHead()
    {
        string directory = CreateDirectory();
        string database = Path.Combine(directory, "staged-batch.satsavi");
        try
        {
            using var index = new WalIndexFile(database);
            var initialFrames = new[] { (FrameNo: 1u, Pgno: 1u) };
            var initial = index.Publish(6, 41, 42, 1, 3, initialFrames);
            var firstCommitFrames = new[]
            {
                (FrameNo: 1u, Pgno: 1u),
                (FrameNo: 2u, Pgno: 7u),
            };
            var secondCommitFrames = new[]
            {
                (FrameNo: 1u, Pgno: 1u),
                (FrameNo: 2u, Pgno: 7u),
                (FrameNo: 3u, Pgno: 9u),
            };

            Assert.True(index.TryStage(initial.Sequence, 6, 41, 42, 2, 4,
                out var first, firstCommitFrames));
            Assert.True(index.TryStage(initial.Sequence, 6, 41, 42, 3, 5,
                out var second, secondCommitFrames));

            Assert.True(second.Sequence > first.Sequence);
            Assert.Equal(initial.Sequence, second.BasePublishedSequence);
            Assert.Equal((uint)2, second.CommitCount);
            Assert.Equal(initial.Sequence, index.ReadState().Sequence);
            var stagedChanges = new List<WalFrameMapEntry>();
            Assert.True(index.TryReadStagedFrameMap(second, 1, stagedChanges));
            Assert.Equal(new[] { 2u, 3u }, stagedChanges.Select(change => change.FrameNo));
            Assert.Equal(new[] { 7u, 9u }, stagedChanges.Select(change => change.PageNo));
            Assert.False(index.TryPromoteStaged(initial.Sequence, first.Sequence,
                out _, firstCommitFrames));

            Assert.True(index.TryPromoteStaged(initial.Sequence, second.Sequence,
                out var promoted, secondCommitFrames));
            Assert.Equal((uint)3, promoted.CommittedFrame);
            Assert.Equal((uint)5, promoted.DatabasePages);
            Assert.True(index.ReadStagedState().IsEmpty);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void LatestStagedPromotion_MergesDeltaWithPublishedFrameMap()
    {
        string directory = CreateDirectory();
        string database = Path.Combine(directory, "staged-delta.satsavi");
        try
        {
            using var index = new WalIndexFile(database);
            var frames = new List<(uint FrameNo, uint Pgno)>
            {
                (1, 11), (2, 12),
            };
            var initial = index.Publish(8, 51, 52, 2, 3, frames);

            frames.Add((3, 13));
            Assert.True(index.TryStage(initial.Sequence, 8, 51, 52, 3, 4,
                out var first, frames));
            Assert.Equal((uint)3, first.FirstMappedFrame);

            frames.Add((4, 14));
            Assert.True(index.TryStage(initial.Sequence, 8, 51, 52, 4, 5,
                out var second, frames));
            Assert.Equal((uint)3, second.FirstMappedFrame);
            Assert.True(index.TryPromoteLatestStaged(out var promoted));
            Assert.Equal((uint)1, promoted.FirstMappedFrame);
            Assert.Equal((uint)4, promoted.MappedFrameCount);

            var changes = new List<WalFrameMapEntry>();
            Assert.True(index.TryReadFrameMap(promoted, 0, changes));
            Assert.Equal(new[] { 1u, 2u, 3u, 4u },
                changes.Select(change => change.FrameNo));
            Assert.Equal(new[] { 11u, 12u, 13u, 14u },
                changes.Select(change => change.PageNo));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    [Fact]
    public void CorruptSharedHeaders_AreReconstructedFromCommittedWal()
    {
        string directory = CreateDirectory();
        string database = Path.Combine(directory, "recover-index.satsavi");
        try
        {
            using (var connection = DbHelper.OpenFile(database))
            {
                DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
                DbHelper.Exec(connection, "PRAGMA wal_autocheckpoint=0");
                DbHelper.Exec(connection, "CREATE TABLE recovered(id INTEGER PRIMARY KEY, value TEXT)");
                DbHelper.Exec(connection, "INSERT INTO recovered VALUES (1, 'from-wal')");
            }

            using (var shared = new FileStream(database + "-shm", FileMode.Open,
                       FileAccess.Write, FileShare.ReadWrite))
            {
                shared.Position = 0;
                shared.Write(new byte[128]);
                shared.Flush(true);
            }

            using var reopened = new SatsaviConnection(database) { VerifyIntegrityOnOpen = true };
            reopened.Open();
            Assert.Equal("from-wal", DbHelper.Scalar(reopened,
                "SELECT value FROM recovered WHERE id = 1"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
            using var index = new WalIndexFile(database);
            Assert.True(index.ReadState().Sequence > 0);
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static string CreateDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_WalIndex_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    public void StagedBatch_KeepsItsFrameMapAfterACommitWithoutPages(uint publishedFrame)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            using var index = new WalIndexFile(Path.Combine(directory, "shared.db"));
            var frames = new[]
            {
                (FrameNo: 1u, Pgno: 1u),
                (FrameNo: 2u, Pgno: 7u),
                (FrameNo: 3u, Pgno: 9u),
            };
            var initial = index.Publish(6, 41, 42, publishedFrame, 3, frames[..(int)publishedFrame]);

            Assert.True(index.TryStage(initial.Sequence, 6, 41, 42, publishedFrame, 3,
                out _, frames[..(int)publishedFrame]));
            Assert.True(index.TryStage(initial.Sequence, 6, 41, 42, 3, 5, out var second, frames));

            var changes = new List<WalFrameMapEntry>();
            Assert.True(index.TryReadStagedFrameMap(second, publishedFrame, changes));
            Assert.Equal(frames[(int)publishedFrame..], changes.Select(change => (change.FrameNo, change.PageNo)));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }
}
