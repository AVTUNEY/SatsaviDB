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
}
