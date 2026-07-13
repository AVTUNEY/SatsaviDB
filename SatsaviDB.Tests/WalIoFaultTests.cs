using SatsaviDB;
using SatsaviDB.IO;
using Xunit;

namespace SatsaviDB.Tests;

[CollectionDefinition("VFS fault serialization", DisableParallelization = true)]
public sealed class VfsFaultCollection;

[Collection("VFS fault serialization")]
public sealed class WalIoFaultTests
{
    [Theory]
    [InlineData(FailureMode.DiskFull)]
    [InlineData(FailureMode.Sync)]
    [InlineData(FailureMode.Permission)]
    [InlineData(FailureMode.PartialWrite)]
    [InlineData(FailureMode.DeleteBeforeSync)]
    public void FailedWalCommit_IsNotAcknowledgedOrRecovered(FailureMode mode)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_WalIo_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, "fault.satsavi");
        var vfs = new WalFailureVfs(new DefaultVfs());
        SatsaviConnection? connection = null;
        try
        {
            SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
            connection = new SatsaviConnection(path);
            connection.Open();
            DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
            DbHelper.Exec(connection, "PRAGMA wal_autocheckpoint=0");
            DbHelper.Exec(connection, "CREATE TABLE durable(id INTEGER PRIMARY KEY, value TEXT)");
            DbHelper.Exec(connection, "INSERT INTO durable VALUES (1, 'baseline')");
            DbHelper.Query(connection, "PRAGMA wal_checkpoint(TRUNCATE)");

            vfs.Mode = mode;
            Assert.Throws<SatsaviException>(() =>
                DbHelper.Exec(connection, "INSERT INTO durable VALUES (2, 'must-not-commit')"));
            vfs.Mode = FailureMode.None;
            connection.SimulateCrashCloseForTests();
            connection.Dispose();
            connection = null;

            SatsaviConnection.VirtualFileSystemFactory = null;
            using var recovered = new SatsaviConnection(path) { VerifyIntegrityOnOpen = true };
            recovered.Open();
            Assert.Equal("baseline", DbHelper.Scalar(recovered,
                "SELECT value FROM durable WHERE id = 1"));
            Assert.Null(DbHelper.Scalar(recovered,
                "SELECT value FROM durable WHERE id = 2"));
            Assert.Equal("ok", DbHelper.Scalar(recovered, "PRAGMA integrity_check"));
        }
        finally
        {
            vfs.Mode = FailureMode.None;
            SatsaviConnection.VirtualFileSystemFactory = null;
            connection?.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    public enum FailureMode
    {
        None,
        DiskFull,
        Sync,
        Permission,
        PartialWrite,
        DeleteBeforeSync,
    }

    private sealed class WalFailureVfs(IVirtualFileSystem inner) : IVirtualFileSystem
    {
        public FailureMode Mode { get; set; }
        public string? WalPath { get; private set; }
        public string Name => "wal-failure-" + inner.Name;
        public int MaxPathLength => inner.MaxPathLength;
        public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut)
        {
            var rc = inner.Open(path, flags, out var opened, out flagsOut);
            bool wal = path?.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) == true;
            if (wal) WalPath = path;
            file = opened == null ? null : new WalFailureFile(opened, wal, this);
            return rc;
        }
        public ResultCode Delete(string path, bool syncDir) => inner.Delete(path, syncDir);
        public ResultCode Access(string path, AccessType access, out bool result) => inner.Access(path, access, out result);
        public ResultCode FullPathname(string path, out string fullPath) => inner.FullPathname(path, out fullPath);
        public ResultCode Randomness(Span<byte> buf) => inner.Randomness(buf);
        public int Sleep(int microseconds) => inner.Sleep(microseconds);
        public ResultCode CurrentTimeInt64(out long unixMs) => inner.CurrentTimeInt64(out unixMs);
        public int GetLastError() => inner.GetLastError();
    }

    private sealed class WalFailureFile(IVirtualFile inner, bool wal, WalFailureVfs owner) : IVirtualFile
    {
        public int SectorSize => inner.SectorSize;
        public DeviceCharacteristics DeviceCharacteristics => inner.DeviceCharacteristics;
        public ResultCode Read(Span<byte> buf, int count, long offset) => inner.Read(buf, count, offset);
        public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
        {
            if (wal && owner.Mode == FailureMode.DiskFull) return ResultCode.Full;
            if (wal && owner.Mode == FailureMode.Permission) return ResultCode.Perm;
            if (wal && owner.Mode == FailureMode.PartialWrite)
            {
                int partial = Math.Max(1, count / 2);
                var rc = inner.Write(buf, partial, offset);
                return rc == ResultCode.OK ? ResultCode.IoErr : rc;
            }
            return inner.Write(buf, count, offset);
        }
        public ResultCode Truncate(long size) => inner.Truncate(size);
        public ResultCode Sync(SyncFlags flags)
        {
            if (wal && owner.Mode == FailureMode.Sync) return ResultCode.IoErr;
            if (wal && owner.Mode == FailureMode.DeleteBeforeSync)
            {
                if (owner.WalPath != null)
                {
                    try
                    {
                        File.Delete(owner.WalPath);
                    }
                    catch (IOException)
                    {
                        // Windows may reject deleting an open WAL. IOERR below still
                        // exercises the same failed durability boundary.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Treat platform permission behavior as the injected fault.
                    }
                }
                return ResultCode.IoErr;
            }
            return inner.Sync(flags);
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
