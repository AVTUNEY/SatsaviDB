using SatsaviDB;
using SatsaviDB.IO;

namespace SatsaviDB.Tests;

internal sealed class WalHookVfs(IVirtualFileSystem inner) : IVirtualFileSystem
{
    private const int WalHeaderSize = 32;
    private Action? _atEndOfScan;
    private Action? _beforeFrameWrite;
    private Action? _beforeRead;
    private int _readsToSkip;
    private long _walSyncs;
    private int _failingWalSyncs;

    public bool ScanHookFired { get; private set; }
    public bool FrameWriteHookFired { get; private set; }
    public bool ReadHookFired { get; private set; }
    public long WalSyncCount => Interlocked.Read(ref _walSyncs);
    public string Name => "wal-hook-" + inner.Name;
    public int MaxPathLength => inner.MaxPathLength;

    public void ArmAtEndOfWalScan(Action action)
    {
        ScanHookFired = false;
        _atEndOfScan = action;
    }

    public void ArmBeforeFirstFrameWrite(Action action)
    {
        FrameWriteHookFired = false;
        _beforeFrameWrite = action;
    }

    public void ArmBeforeWalRead(Action action, int readsToSkip)
    {
        ReadHookFired = false;
        _readsToSkip = readsToSkip;
        _beforeRead = action;
    }

    public void FailNextWalSyncs(int count) => Volatile.Write(ref _failingWalSyncs, count);

    public static SatsaviConnection Open(string path, WalHookVfs vfs, int busyTimeout = 5_000)
    {
        SatsaviConnection.VirtualFileSystemFactory = _ => vfs;
        try
        {
            SatsaviConnection connection = new(path) { BusyTimeout = busyTimeout };
            connection.Open();
            return connection;
        }
        finally
        {
            SatsaviConnection.VirtualFileSystemFactory = null;
        }
    }

    internal void BeforeWalRead()
    {
        if (_beforeRead == null || _readsToSkip-- > 0)
            return;
        Action action = _beforeRead;
        _beforeRead = null;
        ReadHookFired = true;
        action();
    }

    internal void AfterWalRead(ResultCode rc)
    {
        if (rc == ResultCode.OK || Volatile.Read(ref _atEndOfScan) == null)
            return;
        Action? action = Interlocked.Exchange(ref _atEndOfScan, null);
        if (action == null)
            return;
        ScanHookFired = true;
        action();
    }

    internal void BeforeWalWrite(long offset)
    {
        if (offset < WalHeaderSize || Volatile.Read(ref _beforeFrameWrite) == null)
            return;
        Action? action = Interlocked.Exchange(ref _beforeFrameWrite, null);
        if (action == null)
            return;
        FrameWriteHookFired = true;
        action();
    }

    internal bool CountWalSyncAndShouldFail()
    {
        Interlocked.Increment(ref _walSyncs);
        while (true)
        {
            int remaining = Volatile.Read(ref _failingWalSyncs);
            if (remaining <= 0)
                return false;
            if (Interlocked.CompareExchange(ref _failingWalSyncs, remaining - 1, remaining) == remaining)
                return true;
        }
    }

    public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut)
    {
        ResultCode rc = inner.Open(path, flags, out IVirtualFile? opened, out flagsOut);
        bool wal = (flags & OpenFlags.Wal) != 0;
        file = opened == null || !wal ? opened : new WalHookFile(opened, this);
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

internal sealed class WalHookFile(IVirtualFile inner, WalHookVfs owner) : IVirtualFile
{
    public int SectorSize => inner.SectorSize;
    public DeviceCharacteristics DeviceCharacteristics => inner.DeviceCharacteristics;

    public ResultCode Read(Span<byte> buf, int count, long offset)
    {
        owner.BeforeWalRead();
        ResultCode rc = inner.Read(buf, count, offset);
        owner.AfterWalRead(rc);
        return rc;
    }

    public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
    {
        owner.BeforeWalWrite(offset);
        return inner.Write(buf, count, offset);
    }

    public ResultCode Sync(SyncFlags flags)
    {
        return owner.CountWalSyncAndShouldFail() ? ResultCode.IoErr : inner.Sync(flags);
    }

    public ResultCode Truncate(long size) => inner.Truncate(size);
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
