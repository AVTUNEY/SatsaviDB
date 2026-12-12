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

    [Fact]
    public void PowerLoss_AfterHotJournalRecovery_KeepsRolledBackDatabase()
    {
        SeedBaseline();
        var vfs = new UnsyncedDatabaseLossVfs(new DefaultVfs(), _path);
        SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
        SatsaviConnection writer = DbHelper.OpenFile(_path);
        try
        {
            WriteUncommittedRows(writer);
            PagerCrashInjection.Configure(point => point == PagerCrashPoint.AfterDatabaseSync);
            Assert.Throws<PagerCrashInjectionException>(() => DbHelper.Exec(writer, "COMMIT"));
            PagerCrashInjection.Clear();
            writer.SimulateCrashCloseForTests();
            Assert.True(File.Exists(_path + "-journal"));

            using (SatsaviConnection recovering = DbHelper.OpenFile(_path))
                Assert.Equal("1", DbHelper.Scalar(recovering, "SELECT count(*) FROM t"));
            Assert.False(File.Exists(_path + "-journal"));
        }
        finally
        {
            PagerCrashInjection.Clear();
            try { writer.Dispose(); }
            catch (SatsaviException) { }
        }

        vfs.DiscardUnsyncedDatabaseWrites();
        AssertBaselineAfterPowerLoss();
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("truncate")]
    public void PowerLoss_AfterRollbackOfFailedCommit_KeepsRolledBackDatabase(string mode)
    {
        FaultIoOperation finalize = mode == "delete" ? FaultIoOperation.Delete : FaultIoOperation.Truncate;
        SeedBaseline();
        var loss = new UnsyncedDatabaseLossVfs(new DefaultVfs(), _path);
        var faults = new FaultInjectingVfs(loss);
        SatsaviConnection.VirtualFileSystemFactory = _ => faults;
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            Assert.Equal(mode, DbHelper.Scalar(connection, $"PRAGMA journal_mode={mode}"));
            WriteUncommittedRows(connection);
            faults.Arm(new FaultIoRule(finalize, FileRole: FaultFileRole.MainJournal));
            Assert.ThrowsAny<SatsaviException>(() => DbHelper.Exec(connection, "COMMIT"));
            Assert.True(faults.FaultInjected);
            faults.Disarm();

            Assert.Equal("1", DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
        }

        loss.DiscardUnsyncedDatabaseWrites();
        AssertBaselineAfterPowerLoss();
    }

    private void SeedBaseline()
    {
        using SatsaviConnection setup = DbHelper.OpenFile(_path);
        DbHelper.Exec(setup, "CREATE TABLE t(id INTEGER PRIMARY KEY, payload TEXT)");
        DbHelper.Exec(setup, "INSERT INTO t VALUES (1, 'baseline')");
    }

    private static void WriteUncommittedRows(SatsaviConnection connection)
    {
        DbHelper.Exec(connection, "BEGIN");
        for (int id = 2; id <= 120; id++)
            DbHelper.Exec(connection, $"INSERT INTO t VALUES ({id}, '{new string('p', 500)}')");
        DbHelper.Exec(connection, "UPDATE t SET payload = 'uncommitted' WHERE id = 1");
    }

    private void AssertBaselineAfterPowerLoss()
    {
        SatsaviConnection.VirtualFileSystemFactory = null;
        using SatsaviConnection reopened = DbHelper.OpenFile(_path);
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        Assert.Equal("1", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
        Assert.Equal("baseline", DbHelper.Scalar(reopened, "SELECT payload FROM t WHERE id = 1"));
    }

    private sealed class UnsyncedDatabaseLossVfs(IVirtualFileSystem inner, string databasePath) : IVirtualFileSystem
    {
        private byte[]? _syncedImage;

        public string Name => "unsynced-database-loss-" + inner.Name;
        public int MaxPathLength => inner.MaxPathLength;

        public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut)
        {
            var rc = inner.Open(path, flags, out var opened, out flagsOut);
            bool database = path != null && Path.GetFullPath(path) == Path.GetFullPath(databasePath);
            if (database && opened != null && _syncedImage == null)
                _syncedImage = File.ReadAllBytes(databasePath);
            file = opened == null ? null : database ? new SyncCapturingFile(opened, this) : opened;
            return rc;
        }

        public void CaptureSyncedImage() => _syncedImage = File.ReadAllBytes(databasePath);

        public void DiscardUnsyncedDatabaseWrites()
        {
            Assert.NotNull(_syncedImage);
            File.WriteAllBytes(databasePath, _syncedImage!);
        }

        public ResultCode Delete(string path, bool syncDir) => inner.Delete(path, syncDir);
        public ResultCode Access(string path, AccessType access, out bool result) => inner.Access(path, access, out result);
        public ResultCode FullPathname(string path, out string fullPath) => inner.FullPathname(path, out fullPath);
        public ResultCode Randomness(Span<byte> buf) => inner.Randomness(buf);
        public int Sleep(int microseconds) => inner.Sleep(microseconds);
        public ResultCode CurrentTimeInt64(out long unixMs) => inner.CurrentTimeInt64(out unixMs);
        public int GetLastError() => inner.GetLastError();
    }

    private sealed class SyncCapturingFile(IVirtualFile inner, UnsyncedDatabaseLossVfs owner) : IVirtualFile
    {
        public int SectorSize => inner.SectorSize;
        public DeviceCharacteristics DeviceCharacteristics => inner.DeviceCharacteristics;
        public ResultCode Read(Span<byte> buf, int count, long offset) => inner.Read(buf, count, offset);
        public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset) => inner.Write(buf, count, offset);
        public ResultCode Truncate(long size) => inner.Truncate(size);

        public ResultCode Sync(SyncFlags flags)
        {
            var rc = inner.Sync(flags);
            if (rc == ResultCode.OK)
                owner.CaptureSyncedImage();
            return rc;
        }

        public ResultCode FileSize(out long size) => inner.FileSize(out size);
        public ResultCode Lock(LockType lockType) => inner.Lock(lockType);
        public ResultCode Unlock(LockType lockType) => inner.Unlock(lockType);
        public ResultCode CheckReservedLock(out bool reserved) => inner.CheckReservedLock(out reserved);
        public ResultCode FileControl(int op, object? arg) => inner.FileControl(op, arg);
        public ResultCode ShmMap(int region, int regionSize, bool extend, out Memory<byte> memory) => inner.ShmMap(region, regionSize, extend, out memory);
        public ResultCode ShmLock(int offset, int count, ShmLockFlags flags) => inner.ShmLock(offset, count, flags);
        public void ShmBarrier() => inner.ShmBarrier();
        public ResultCode ShmUnmap(bool deleteFlag) => inner.ShmUnmap(deleteFlag);
        public ResultCode Fetch(long offset, int count, out Memory<byte> memory) => inner.Fetch(offset, count, out memory);
        public ResultCode Unfetch(long offset, Memory<byte> memory) => inner.Unfetch(offset, memory);
        public void Dispose() => inner.Dispose();
    }
}
