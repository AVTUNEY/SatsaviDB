using SatsaviDB.Infrastructure.Threading;

namespace SatsaviDB.IO;

/// <summary>
/// Represents memory vfs.
/// </summary>
public sealed class MemoryVfs : IVirtualFileSystem
{
    /// <summary>
    /// Gets vfs name.
    /// </summary>
    public const string VfsName = "memdb";
    /// <summary>
    /// Gets instance.
    /// </summary>
    public static readonly MemoryVfs Instance = new();

    private MemoryVfs() { }

    /// <summary>
    /// Gets name.
    /// </summary>
    public string Name => VfsName;
    /// <summary>
    /// Gets max path length.
    /// </summary>
    public int MaxPathLength => 512;

    private static readonly Dictionary<string, MemStore> _shared = new(StringComparer.Ordinal);
    private static readonly SatsaviMutex _lock = MutexFactory.CreateRecursive();

    /// <summary>
    /// Opens the requested resource.
    /// </summary>
    public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut)
    {
        flagsOut = flags;
        file = null;

        if (!string.IsNullOrEmpty(path) && path[0] == '/')
        {
            using var _ = _lock.Lock();
            if (!_shared.TryGetValue(path, out var store))
            {
                if ((flags & OpenFlags.Create) == 0)
                    return ResultCode.CantOpen;
                store = new MemStore(path);
                _shared[path] = store;
            }
            else
            {
                store.AddRef();
            }
            file = new MemoryFile(store);
            return ResultCode.OK;
        }

        file = new MemoryFile(new MemStore(null));
        return ResultCode.OK;
    }

    /// <summary>
    /// Performs the delete operation.
    /// </summary>
    public ResultCode Delete(string path, bool syncDir)
    {
        using var _ = _lock.Lock();
        _shared.Remove(path);
        return ResultCode.OK;
    }

    /// <summary>
    /// Performs the access operation.
    /// </summary>
    public ResultCode Access(string path, AccessType access, out bool result)
    {
        using var _ = _lock.Lock();
        result = _shared.ContainsKey(path);
        return ResultCode.OK;
    }

    /// <summary>
    /// Performs the full pathname operation.
    /// </summary>
    public ResultCode FullPathname(string path, out string fullPath)
    {
        fullPath = path;
        return ResultCode.OK;
    }

    /// <summary>
    /// Performs the randomness operation.
    /// </summary>
    public ResultCode Randomness(Span<byte> buf)
    {
        System.Security.Cryptography.RandomNumberGenerator.Fill(buf);
        return ResultCode.OK;
    }

    /// <summary>
    /// Performs the sleep operation.
    /// </summary>
    public int Sleep(int microseconds) { Thread.Sleep(Math.Max(1, microseconds / 1000)); return microseconds; }

    /// <summary>
    /// Performs the current time int64 operation.
    /// </summary>
    public ResultCode CurrentTimeInt64(out long unixMs)
    {
        unixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return ResultCode.OK;
    }

    /// <summary>
    /// Gets last error.
    /// </summary>
    public int GetLastError() => 0;

    internal static void ReleaseShared(string name)
    {
        using var _ = _lock.Lock();
        if (_shared.TryGetValue(name, out var store))
        {
            if (store.Release() == 0)
                _shared.Remove(name);
        }
    }
}

internal sealed class MemStore
{
    private byte[] _data = Array.Empty<byte>();
    private long _size;
    private int _refCount;

    public readonly string? Name;
    public long MaxSize = long.MaxValue;

    private int _rdLocks;
    private bool _reservedLock;
    private bool _wrLock;
    private readonly object _sync = new();

    public MemStore(string? name) { Name = name; _refCount = 1; }

    public void AddRef() { Interlocked.Increment(ref _refCount); }
    public int Release() => Interlocked.Decrement(ref _refCount);

    public long Size { get { lock (_sync) return _size; } }

    public ResultCode Read(Span<byte> buf, int count, long offset)
    {
        lock (_sync)
        {
            if (offset + count > _size)
            {
                long avail = Math.Max(0, _size - offset);
                if (avail > 0) _data.AsSpan((int)offset, (int)avail).CopyTo(buf);
                buf.Slice((int)avail, count - (int)avail).Clear();
                return (ResultCode)ExtendedResultCode.IoErrShortRead;
            }
            _data.AsSpan((int)offset, count).CopyTo(buf);
            return ResultCode.OK;
        }
    }

    public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
    {
        lock (_sync)
        {
            long needed = offset + count;
            if (needed > MaxSize) return ResultCode.Full;
            EnsureCapacity(needed);
            buf.Slice(0, count).CopyTo(_data.AsSpan((int)offset));
            if (needed > _size) _size = needed;
            return ResultCode.OK;
        }
    }

    public ResultCode Truncate(long size)
    {
        lock (_sync)
        {
            if (size < _size)
                _data.AsSpan((int)size, (int)(_size - size)).Clear();
            _size = size;
            return ResultCode.OK;
        }
    }

    public (byte[] Data, long Size) TakeSnapshot()
    {
        lock (_sync)
        {
            var snap = new byte[(int)_size];
            if (_size > 0) _data.AsSpan(0, (int)_size).CopyTo(snap);
            return (snap, _size);
        }
    }

    public void RestoreSnapshot(byte[] data, long size)
    {
        lock (_sync)
        {
            if (size > 0) EnsureCapacity(size);
            if (size > 0) data.AsSpan(0, (int)size).CopyTo(_data.AsSpan(0, (int)size));
            if (size < _size) _data.AsSpan((int)size, (int)(_size - size)).Clear();
            _size = size;
        }
    }

    private void EnsureCapacity(long needed)
    {
        if (_data.Length >= needed) return;
        long newLen = Math.Max(needed, Math.Min(_data.Length * 2L + 4096, MaxSize));
        Array.Resize(ref _data, (int)newLen);
    }

    public bool TryLock(LockType requested, LockType current)
    {
        lock (_sync)
        {
            return requested switch
            {
                LockType.Shared => !_wrLock && Inc(ref _rdLocks),
                LockType.Reserved => !_reservedLock && !_wrLock && Set(ref _reservedLock),
                LockType.Exclusive => _rdLocks <= 1 && !_wrLock && Set(ref _wrLock),
                _ => true,
            };
        }
    }

    public void ReleaseLock(LockType from, LockType to)
    {
        lock (_sync)
        {
            if (from >= LockType.Exclusive && to < LockType.Exclusive) _wrLock = false;
            if (from >= LockType.Reserved && to < LockType.Reserved) _reservedLock = false;
            if (from >= LockType.Shared && to < LockType.Shared)
                _rdLocks = Math.Max(0, _rdLocks - 1);
        }
    }

    public bool HasWriteLock() { lock (_sync) return _reservedLock || _wrLock; }

    private static bool Inc(ref int v) { v++; return true; }
    private static bool Set(ref bool b) { b = true; return true; }
}

internal sealed class MemoryFile : IVirtualFile
{
    private readonly MemStore? _store;
    private LockType _lock = LockType.None;
    private bool _disposed;

    public MemoryFile(MemStore? store) => _store = store;

    private MemStore Store => _store ?? throw new InvalidOperationException("No backing store.");

    public ResultCode Read(Span<byte> buf, int count, long offset)
        => _store is null ? (ResultCode)ExtendedResultCode.IoErrRead : Store.Read(buf, count, offset);

    public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
        => _store is null ? ResultCode.IoErr : Store.Write(buf, count, offset);

    public ResultCode Truncate(long size)
        => _store is null ? ResultCode.IoErr : Store.Truncate(size);

    public ResultCode Sync(SyncFlags flags) => ResultCode.OK;

    public ResultCode FileSize(out long size)
    {
        size = _store?.Size ?? 0;
        return ResultCode.OK;
    }

    public ResultCode Lock(LockType lockType)
    {
        if (_store is null || lockType <= _lock) return ResultCode.OK;
        if (!Store.TryLock(lockType, _lock)) return ResultCode.Busy;
        _lock = lockType;
        return ResultCode.OK;
    }

    public ResultCode Unlock(LockType lockType)
    {
        if (_store is null || lockType >= _lock) return ResultCode.OK;
        Store.ReleaseLock(_lock, lockType);
        _lock = lockType;
        return ResultCode.OK;
    }

    public ResultCode CheckReservedLock(out bool reserved)
    {
        reserved = _store?.HasWriteLock() ?? false;
        return ResultCode.OK;
    }

    public ResultCode FileControl(int op, object? arg)
    {
        if (op == FileControlOp.SizeLimit && arg is long limit)
        {
            if (_store is not null) _store.MaxSize = limit;
            return ResultCode.OK;
        }
        return ResultCode.NotFound;
    }

    public (byte[] Data, long Size) TakeSnapshot()
        => _store?.TakeSnapshot() ?? (Array.Empty<byte>(), 0);

    public void RestoreSnapshot(byte[] data, long size)
        => _store?.RestoreSnapshot(data, size);

    public int SectorSize => 4096;
    public DeviceCharacteristics DeviceCharacteristics =>
        DeviceCharacteristics.AtomicWrites | DeviceCharacteristics.SafeAppend;

    public ResultCode ShmMap(int r, int rs, bool e, out Memory<byte> m) { m = Memory<byte>.Empty; return ResultCode.IoErr; }
    public ResultCode ShmLock(int o, int c, ShmLockFlags f) => ResultCode.IoErr;
    public void ShmBarrier() { }
    public ResultCode ShmUnmap(bool d) => ResultCode.OK;

    public ResultCode Fetch(long offset, int count, out Memory<byte> memory)
    {
        memory = Memory<byte>.Empty;
        return ResultCode.OK;
    }
    public ResultCode Unfetch(long offset, Memory<byte> memory) => ResultCode.OK;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_store is not null)
        {
            Store.ReleaseLock(_lock, LockType.None);
            if (_store.Name is not null) MemoryVfs.ReleaseShared(_store.Name);
        }
    }
}

