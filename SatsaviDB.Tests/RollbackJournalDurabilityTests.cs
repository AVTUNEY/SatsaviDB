using System;
using System.IO;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RollbackJournalDurabilityTests
{
    [Fact]
    public void RollbackJournalCommit_WritesDirtyPagesInsteadOfEntireCache()
    {
        var metrics = new CountingVfsMetrics();
        SatsaviConnection.VirtualFileSystemFactory = _ =>
            new CountingVfs(new DefaultVfs(), metrics);
        var tempDir = Path.Combine(
            Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "dirty-pages.satsavi");
        SatsaviConnection? conn = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(conn, "PRAGMA cache_size=100");
            DbHelper.Exec(conn,
                "CREATE TABLE dirty_page_probe(id INTEGER PRIMARY KEY, payload TEXT)");

            using (var transaction = conn.BeginTransaction())
            {
                for (int i = 1; i <= 400; i++)
                    DbHelper.Exec(conn,
                        $"INSERT INTO dirty_page_probe VALUES ({i}, '{new string('x', 1000)}')");
                transaction.Commit();
            }

            Assert.Equal("400", DbHelper.Scalar(conn,
                "SELECT COUNT(*) FROM dirty_page_probe"));
            Assert.Equal(new string('x', 1000), DbHelper.Scalar(conn,
                "SELECT payload FROM dirty_page_probe WHERE id=200"));

            using (var scan = conn.CreateCommand())
            {
                scan.CommandText = "SELECT payload FROM dirty_page_probe";
                using var reader = scan.ExecuteReader();
                while (reader.Read())
                    _ = reader.GetBlobLength(0);
            }

            var before = metrics.Snapshot();
            DbHelper.Exec(conn,
                "UPDATE dirty_page_probe SET payload='changed' WHERE id=200");
            var delta = metrics.Snapshot() - before;

            Assert.True(delta.WriteCalls <= 20,
                $"One-row update issued {delta.WriteCalls} writes.");
            Assert.Equal("changed", DbHelper.Scalar(conn,
                "SELECT payload FROM dirty_page_probe WHERE id=200"));
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
            conn?.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void RollbackJournalCommit_UsesFullSyncForJournalAndDatabase()
    {
        var metrics = new CountingVfsMetrics();
        SatsaviConnection.VirtualFileSystemFactory = _ => new CountingVfs(new DefaultVfs(), metrics);
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? conn = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            Assert.Equal("delete", DbHelper.Scalar(conn, "PRAGMA journal_mode"));
            DbHelper.Exec(conn, "CREATE TABLE durability_probe(id INTEGER PRIMARY KEY, value TEXT)");

            var before = metrics.Snapshot();
            DbHelper.Exec(conn, "INSERT INTO durability_probe VALUES (1, 'durable')");
            var delta = metrics.Snapshot() - before;

            Assert.True(delta.SyncCalls >= 2);
            Assert.Equal(delta.SyncCalls, delta.FullSyncCalls);
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
            conn?.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalCommit_NormalPublishesWithoutPerCommitSync()
    {
        var metrics = new CountingVfsMetrics();
        SatsaviConnection.VirtualFileSystemFactory = _ => new CountingVfs(new DefaultVfs(), metrics);
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? conn = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(conn, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(conn, "PRAGMA synchronous=NORMAL");
            DbHelper.Exec(conn, "CREATE TABLE normal_sync_probe(id INTEGER PRIMARY KEY, value TEXT)");

            var before = metrics.Snapshot();
            DbHelper.Exec(conn, "INSERT INTO normal_sync_probe VALUES (1, 'visible')");
            var delta = metrics.Snapshot() - before;

            Assert.Equal(0, delta.SyncCalls);
            Assert.Equal(0, delta.FullSyncCalls);
            Assert.Equal("visible", DbHelper.Scalar(conn,
                "SELECT value FROM normal_sync_probe WHERE id = 1"));
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
            conn?.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void WalCommit_OffDoesNotSync()
    {
        var metrics = new CountingVfsMetrics();
        SatsaviConnection.VirtualFileSystemFactory = _ => new CountingVfs(new DefaultVfs(), metrics);
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? conn = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(conn, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(conn, "PRAGMA synchronous=OFF");
            DbHelper.Exec(conn, "CREATE TABLE off_sync_probe(id INTEGER PRIMARY KEY)");

            var before = metrics.Snapshot();
            DbHelper.Exec(conn, "INSERT INTO off_sync_probe VALUES (1)");
            var delta = metrics.Snapshot() - before;

            Assert.Equal(0, delta.SyncCalls);
            Assert.Equal("1", DbHelper.Scalar(conn, "SELECT COUNT(*) FROM off_sync_probe"));
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
            conn?.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void RollbackJournalCommit_PropagatesJournalRecordCountWriteFailure()
    {
        var vfs = new FailJournalRecordCountWriteVfs(new DefaultVfs());
        SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        SatsaviConnection? conn = null;

        try
        {
            conn = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(conn, "CREATE TABLE journal_write_failure(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(conn, "INSERT INTO journal_write_failure VALUES (1, 'seed')");

            vfs.FailJournalRecordCountWrite = true;
            Assert.Throws<SatsaviException>(() =>
                DbHelper.Exec(conn, "UPDATE journal_write_failure SET value = 'must fail' WHERE id = 1"));
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
            conn?.Dispose();
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    private sealed class FailJournalRecordCountWriteVfs : IVirtualFileSystem
    {
        private readonly IVirtualFileSystem _inner;

        public FailJournalRecordCountWriteVfs(IVirtualFileSystem inner) => _inner = inner;
        public bool FailJournalRecordCountWrite { get; set; }
        public string Name => "fail-journal-nrec-" + _inner.Name;
        public int MaxPathLength => _inner.MaxPathLength;

        public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut)
        {
            var rc = _inner.Open(path, flags, out var innerFile, out flagsOut);
            var isJournal = path?.EndsWith("-journal", StringComparison.OrdinalIgnoreCase) == true;
            file = innerFile is null ? null : new FailJournalRecordCountWriteFile(innerFile, isJournal, this);
            return rc;
        }

        public ResultCode Delete(string path, bool syncDir) => _inner.Delete(path, syncDir);
        public ResultCode Access(string path, AccessType access, out bool result) => _inner.Access(path, access, out result);
        public ResultCode FullPathname(string path, out string fullPath) => _inner.FullPathname(path, out fullPath);
        public ResultCode Randomness(Span<byte> buf) => _inner.Randomness(buf);
        public int Sleep(int microseconds) => _inner.Sleep(microseconds);
        public ResultCode CurrentTimeInt64(out long unixMs) => _inner.CurrentTimeInt64(out unixMs);
        public int GetLastError() => _inner.GetLastError();
    }

    private sealed class FailJournalRecordCountWriteFile : IVirtualFile
    {
        private readonly IVirtualFile _inner;
        private readonly bool _isJournal;
        private readonly FailJournalRecordCountWriteVfs _owner;

        public FailJournalRecordCountWriteFile(IVirtualFile inner, bool isJournal, FailJournalRecordCountWriteVfs owner)
        {
            _inner = inner;
            _isJournal = isJournal;
            _owner = owner;
        }

        public int SectorSize => _inner.SectorSize;
        public DeviceCharacteristics DeviceCharacteristics => _inner.DeviceCharacteristics;
        public ResultCode Read(Span<byte> buf, int count, long offset) => _inner.Read(buf, count, offset);

        public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
        {
            if (_owner.FailJournalRecordCountWrite && _isJournal && count == 4)
                return ResultCode.IoErr;
            return _inner.Write(buf, count, offset);
        }

        public ResultCode Truncate(long size) => _inner.Truncate(size);
        public ResultCode Sync(SyncFlags flags) => _inner.Sync(flags);
        public ResultCode FileSize(out long size) => _inner.FileSize(out size);
        public ResultCode Lock(LockType lockType) => _inner.Lock(lockType);
        public ResultCode Unlock(LockType lockType) => _inner.Unlock(lockType);
        public ResultCode CheckReservedLock(out bool reserved) => _inner.CheckReservedLock(out reserved);
        public ResultCode FileControl(int op, object? arg) => _inner.FileControl(op, arg);
        public ResultCode ShmMap(int region, int regionSize, bool extend, out Memory<byte> memory) => _inner.ShmMap(region, regionSize, extend, out memory);
        public ResultCode ShmLock(int offset, int count, ShmLockFlags flags) => _inner.ShmLock(offset, count, flags);
        public void ShmBarrier() => _inner.ShmBarrier();
        public ResultCode ShmUnmap(bool deleteFlag) => _inner.ShmUnmap(deleteFlag);
        public ResultCode Fetch(long offset, int count, out Memory<byte> memory) => _inner.Fetch(offset, count, out memory);
        public ResultCode Unfetch(long offset, Memory<byte> memory) => _inner.Unfetch(offset, memory);
        public void Dispose() => _inner.Dispose();
    }
}
