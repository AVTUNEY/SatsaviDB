using SatsaviDB;
using SatsaviDB.IO;

namespace SatsaviDB.Tests;

internal sealed class SharedLockHookVfs(IVirtualFileSystem inner) : IVirtualFileSystem
{
    private Action? _pending;
    private int _locksToSkip;

    public bool Fired { get; private set; }
    public string Name => "shared-lock-hook-" + inner.Name;
    public int MaxPathLength => inner.MaxPathLength;

    public void ArmOnce(Action action, int skipSharedLocks = 0)
    {
        Fired = false;
        _locksToSkip = skipSharedLocks;
        _pending = action;
    }

    public void BeforeSharedLock()
    {
        if (Volatile.Read(ref _pending) == null)
            return;
        if (_locksToSkip > 0)
        {
            _locksToSkip--;
            return;
        }

        Action? action = Interlocked.Exchange(ref _pending, null);
        if (action == null)
            return;
        Fired = true;
        action();
    }

    public static SatsaviConnection Open(string path, SharedLockHookVfs vfs)
    {
        SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
        try
        {
            return DbHelper.OpenFile(path);
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
        }
    }

    public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut)
    {
        ResultCode rc = inner.Open(path, flags, out IVirtualFile? opened, out flagsOut);
        bool mainDatabase = (flags & OpenFlags.MainDb) != 0;
        file = opened == null || !mainDatabase ? opened : new SharedLockHookFile(opened, this);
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

internal sealed class SharedLockHookFile(IVirtualFile inner, SharedLockHookVfs owner) : IVirtualFile
{
    public int SectorSize => inner.SectorSize;
    public DeviceCharacteristics DeviceCharacteristics => inner.DeviceCharacteristics;
    public ResultCode Read(Span<byte> buf, int count, long offset) => inner.Read(buf, count, offset);
    public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset) => inner.Write(buf, count, offset);
    public ResultCode Truncate(long size) => inner.Truncate(size);
    public ResultCode Sync(SyncFlags flags) => inner.Sync(flags);
    public ResultCode FileSize(out long size) => inner.FileSize(out size);

    public ResultCode Lock(LockType lockType)
    {
        if (lockType == LockType.Shared)
            owner.BeforeSharedLock();
        return inner.Lock(lockType);
    }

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
