using SatsaviDB;
using SatsaviDB.IO;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class JournalPlaybackDurabilityTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public JournalPlaybackDurabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "playback.satsavi");
    }

    public void Dispose()
    {
        PagerCrashInjection.Clear();
        SatsaviConnection.VirtualFileSystemFactory = null;
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public void MemoryJournalMode_KeepsJournalOffDiskAndRollsBackFromMemory()
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            Assert.Equal("memory", DbHelper.Scalar(connection, "PRAGMA journal_mode=memory"));
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, payload TEXT)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES (1, 'baseline')");

            DbHelper.Exec(connection, "BEGIN");
            for (int id = 2; id <= 200; id++)
                DbHelper.Exec(connection, $"INSERT INTO t VALUES ({id}, '{new string('x', 500)}')");
            DbHelper.Exec(connection, "UPDATE t SET payload = 'changed' WHERE id = 1");
            Assert.False(File.Exists(_path + "-journal"));
            DbHelper.Exec(connection, "ROLLBACK");

            Assert.Equal("1", DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
            Assert.Equal("baseline", DbHelper.Scalar(connection, "SELECT payload FROM t WHERE id = 1"));

            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "INSERT INTO t VALUES (2, 'kept')");
            DbHelper.Exec(connection, "COMMIT");
            Assert.False(File.Exists(_path + "-journal"));
        }

        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal("2", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
    }

    [Fact]
    public void MemoryJournalMode_FailedCommitRollsBackDatabaseFromMemory()
    {
        var vfs = new FaultInjectingVfs(new DefaultVfs());
        SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            Assert.Equal("memory", DbHelper.Scalar(connection, "PRAGMA journal_mode=memory"));
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, payload TEXT)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES (1, 'baseline')");

            vfs.Arm(new FaultIoRule(FaultIoOperation.Write, Occurrence: 2,
                FileRole: FaultFileRole.MainDatabase));
            DbHelper.Exec(connection, "BEGIN");
            for (int id = 2; id <= 100; id++)
                DbHelper.Exec(connection, $"INSERT INTO t VALUES ({id}, '{new string('y', 500)}')");
            DbHelper.Exec(connection, "UPDATE t SET payload = 'changed' WHERE id = 1");
            Assert.ThrowsAny<SatsaviException>(() => DbHelper.Exec(connection, "COMMIT"));
            Assert.True(vfs.FaultInjected);
            vfs.Disarm();
            Assert.False(File.Exists(_path + "-journal"));
        }

        SatsaviConnection.VirtualFileSystemFactory = null;
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
        Assert.Equal("baseline", DbHelper.Scalar(reopened, "SELECT payload FROM t WHERE id = 1"));
    }

    [Fact]
    public void MemoryJournalMode_CrashDuringCommit_LeavesNoJournalOnDisk()
    {
        SatsaviConnection connection = DbHelper.OpenFile(_path);
        try
        {
            Assert.Equal("memory", DbHelper.Scalar(connection, "PRAGMA journal_mode=memory"));
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, payload TEXT)");
            DbHelper.Exec(connection, "BEGIN");
            for (int id = 1; id <= 50; id++)
                DbHelper.Exec(connection, $"INSERT INTO t VALUES ({id}, '{new string('m', 500)}')");
            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabasePageWrite);
            Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(connection, "COMMIT"));
            PagerCrashInjection.Clear();
            connection.SimulateCrashCloseForTests();

            Assert.False(File.Exists(_path + "-journal"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            try { connection.Dispose(); }
            catch (SatsaviException) { }
        }
    }

    [Theory]
    [InlineData("memory")]
    [InlineData("off")]
    public void ConnectionInNonFileJournalMode_RollsBackHotJournalLeftByCrashedWriter(string mode)
    {
        using (SatsaviConnection setup = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(setup, "CREATE TABLE t(id INTEGER PRIMARY KEY, payload TEXT)");
            DbHelper.Exec(setup, "INSERT INTO t VALUES (1, 'baseline')");
        }

        SatsaviConnection writer = DbHelper.OpenFile(_path);
        using SatsaviConnection reader = DbHelper.OpenFile(_path);
        Assert.Equal(mode, DbHelper.Scalar(reader, $"PRAGMA journal_mode={mode}"));
        try
        {
            DbHelper.Exec(writer, "BEGIN");
            for (int id = 2; id <= 120; id++)
                DbHelper.Exec(writer, $"INSERT INTO t VALUES ({id}, '{new string('z', 500)}')");
            DbHelper.Exec(writer, "UPDATE t SET payload = 'torn' WHERE id = 1");
            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabaseSync);
            var crash = Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(writer, "COMMIT"));
            Assert.Equal(PagerCrashPoint.AfterDatabaseSync, crash.Point);
            PagerCrashInjection.Clear();
            writer.SimulateCrashCloseForTests();
            Assert.True(File.Exists(_path + "-journal"));

            Assert.Equal("baseline", DbHelper.Scalar(reader, "SELECT payload FROM t WHERE id = 1"));
            Assert.Equal("1", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));
            Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
            Assert.False(File.Exists(_path + "-journal"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            try { writer.Dispose(); }
            catch (SatsaviException) { }
        }
    }
}
