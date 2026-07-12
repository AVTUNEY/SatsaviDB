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

    private static string CreateDirectory()
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_WalIndex_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        return directory;
    }
}
