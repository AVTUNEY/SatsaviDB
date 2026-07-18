using System.Threading;

namespace SatsaviDB.IO;

/// <summary>
/// Represents counting vfs.
/// </summary>
public sealed class CountingVfs : IVirtualFileSystem
{
    private readonly IVirtualFileSystem _inner;
    private readonly CountingVfsMetrics _metrics;

    /// <summary>
    /// Initializes a new instance of the counting vfs type.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="inner"/> or <paramref name="metrics"/> is null.</exception>
    public CountingVfs(IVirtualFileSystem inner, CountingVfsMetrics metrics)
    {
        ArgumentNullException.ThrowIfNull(inner);
        ArgumentNullException.ThrowIfNull(metrics);
        _inner = inner;
        _metrics = metrics;
    }

    /// <summary>
    /// Gets name.
    /// </summary>
    public string Name => "counting-" + _inner.Name;
    /// <summary>
    /// Gets max path length.
    /// </summary>
    public int MaxPathLength => _inner.MaxPathLength;
    /// <summary>
    /// Gets metrics.
    /// </summary>
    public CountingVfsMetrics Metrics => _metrics;

    /// <summary>
    /// Opens the requested resource.
    /// </summary>
    public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut)
    {
        Interlocked.Increment(ref _metrics.OpenCalls);
        var rc = _inner.Open(path, flags, out var innerFile, out flagsOut);
        file = innerFile is null ? null : new CountingFile(innerFile, _metrics);
        return rc;
    }

    /// <summary>
    /// Performs the delete operation.
    /// </summary>
    public ResultCode Delete(string path, bool syncDir)
    {
        Interlocked.Increment(ref _metrics.DeleteCalls);
        return _inner.Delete(path, syncDir);
    }

    /// <summary>
    /// Performs the access operation.
    /// </summary>
    public ResultCode Access(string path, AccessType access, out bool result)
    {
        Interlocked.Increment(ref _metrics.AccessCalls);
        return _inner.Access(path, access, out result);
    }

    /// <summary>
    /// Performs the full pathname operation.
    /// </summary>
    public ResultCode FullPathname(string path, out string fullPath) => _inner.FullPathname(path, out fullPath);
    /// <summary>
    /// Performs the randomness operation.
    /// </summary>
    public ResultCode Randomness(Span<byte> buf) => _inner.Randomness(buf);
    /// <summary>
    /// Performs the sleep operation.
    /// </summary>
    public int Sleep(int microseconds) => _inner.Sleep(microseconds);
    /// <summary>
    /// Performs the current time int64 operation.
    /// </summary>
    public ResultCode CurrentTimeInt64(out long unixMs) => _inner.CurrentTimeInt64(out unixMs);
    /// <summary>
    /// Gets last error.
    /// </summary>
    public int GetLastError() => _inner.GetLastError();

    private sealed class CountingFile : IVirtualFile
    {
        private readonly IVirtualFile _inner;
        private readonly CountingVfsMetrics _metrics;

        public CountingFile(IVirtualFile inner, CountingVfsMetrics metrics)
        {
            _inner = inner;
            _metrics = metrics;
        }

        public int SectorSize => _inner.SectorSize;
        public DeviceCharacteristics DeviceCharacteristics => _inner.DeviceCharacteristics;

        public ResultCode Read(Span<byte> buf, int count, long offset)
        {
            Interlocked.Increment(ref _metrics.ReadCalls);
            Interlocked.Add(ref _metrics.BytesRead, count);
            return _inner.Read(buf, count, offset);
        }

        public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
        {
            Interlocked.Increment(ref _metrics.WriteCalls);
            Interlocked.Add(ref _metrics.BytesWritten, count);
            UpdateMax(ref _metrics.MaxObservedFileSize, offset + count);
            return _inner.Write(buf, count, offset);
        }

        public ResultCode Truncate(long size)
        {
            Interlocked.Increment(ref _metrics.TruncateCalls);
            UpdateMax(ref _metrics.MaxObservedFileSize, size);
            return _inner.Truncate(size);
        }

        public ResultCode Sync(SyncFlags flags)
        {
            Interlocked.Increment(ref _metrics.SyncCalls);
            if (((SyncFlags)((int)flags & 0x0f)) == SyncFlags.Full)
                Interlocked.Increment(ref _metrics.FullSyncCalls);
            return _inner.Sync(flags);
        }

        public ResultCode FileSize(out long size)
        {
            Interlocked.Increment(ref _metrics.FileSizeCalls);
            var rc = _inner.FileSize(out size);
            if (rc == ResultCode.OK)
                UpdateMax(ref _metrics.MaxObservedFileSize, size);
            return rc;
        }

        public ResultCode Lock(LockType lockType)
        {
            Interlocked.Increment(ref _metrics.LockCalls);
            return _inner.Lock(lockType);
        }

        public ResultCode Unlock(LockType lockType)
        {
            Interlocked.Increment(ref _metrics.UnlockCalls);
            return _inner.Unlock(lockType);
        }

        public ResultCode CheckReservedLock(out bool reserved) => _inner.CheckReservedLock(out reserved);
        public ResultCode FileControl(int op, object? arg) => _inner.FileControl(op, arg);
        public ResultCode ShmMap(int region, int regionSize, bool extend, out Memory<byte> memory) => _inner.ShmMap(region, regionSize, extend, out memory);
        public ResultCode ShmLock(int offset, int count, ShmLockFlags flags) => _inner.ShmLock(offset, count, flags);
        public void ShmBarrier() => _inner.ShmBarrier();
        public ResultCode ShmUnmap(bool deleteFlag) => _inner.ShmUnmap(deleteFlag);
        public ResultCode Fetch(long offset, int count, out Memory<byte> memory) => _inner.Fetch(offset, count, out memory);
        public ResultCode Unfetch(long offset, Memory<byte> memory) => _inner.Unfetch(offset, memory);
        public void Dispose() => _inner.Dispose();

        private static void UpdateMax(ref long target, long value)
        {
            long current;
            do
            {
                current = Volatile.Read(ref target);
                if (value <= current)
                    return;
            } while (Interlocked.CompareExchange(ref target, value, current) != current);
        }
    }
}

/// <summary>
/// Represents counting vfs metrics.
/// </summary>
public sealed class CountingVfsMetrics
{
    /// <summary>
    /// Gets open calls.
    /// </summary>
    public long OpenCalls;
    /// <summary>
    /// Gets delete calls.
    /// </summary>
    public long DeleteCalls;
    /// <summary>
    /// Gets access calls.
    /// </summary>
    public long AccessCalls;
    /// <summary>
    /// Gets read calls.
    /// </summary>
    public long ReadCalls;
    /// <summary>
    /// Gets write calls.
    /// </summary>
    public long WriteCalls;
    /// <summary>
    /// Gets truncate calls.
    /// </summary>
    public long TruncateCalls;
    /// <summary>
    /// Gets sync calls.
    /// </summary>
    public long SyncCalls;
    /// <summary>
    /// Gets full sync calls.
    /// </summary>
    public long FullSyncCalls;
    /// <summary>
    /// Gets file size calls.
    /// </summary>
    public long FileSizeCalls;
    /// <summary>
    /// Gets lock calls.
    /// </summary>
    public long LockCalls;
    /// <summary>
    /// Gets unlock calls.
    /// </summary>
    public long UnlockCalls;
    /// <summary>
    /// Gets bytes read.
    /// </summary>
    public long BytesRead;
    /// <summary>
    /// Gets bytes written.
    /// </summary>
    public long BytesWritten;
    /// <summary>
    /// Gets max observed file size.
    /// </summary>
    public long MaxObservedFileSize;

    /// <summary>
    /// Performs the snapshot operation.
    /// </summary>
    public CountingVfsSnapshot Snapshot()
        => new(
            OpenCalls,
            DeleteCalls,
            AccessCalls,
            ReadCalls,
            WriteCalls,
            TruncateCalls,
            SyncCalls,
            FullSyncCalls,
            FileSizeCalls,
            LockCalls,
            UnlockCalls,
            BytesRead,
            BytesWritten,
            MaxObservedFileSize);
}

/// <summary>
/// Represents counting vfs snapshot.
/// </summary>
public readonly record struct CountingVfsSnapshot(
    long OpenCalls,
    long DeleteCalls,
    long AccessCalls,
    long ReadCalls,
    long WriteCalls,
    long TruncateCalls,
    long SyncCalls,
    long FullSyncCalls,
    long FileSizeCalls,
    long LockCalls,
    long UnlockCalls,
    long BytesRead,
    long BytesWritten,
    long MaxObservedFileSize)
{
    /// <summary>
    /// Performs the operator - operation.
    /// </summary>
    public static CountingVfsSnapshot operator -(CountingVfsSnapshot right, CountingVfsSnapshot left)
        => new(
            right.OpenCalls - left.OpenCalls,
            right.DeleteCalls - left.DeleteCalls,
            right.AccessCalls - left.AccessCalls,
            right.ReadCalls - left.ReadCalls,
            right.WriteCalls - left.WriteCalls,
            right.TruncateCalls - left.TruncateCalls,
            right.SyncCalls - left.SyncCalls,
            right.FullSyncCalls - left.FullSyncCalls,
            right.FileSizeCalls - left.FileSizeCalls,
            right.LockCalls - left.LockCalls,
            right.UnlockCalls - left.UnlockCalls,
            right.BytesRead - left.BytesRead,
            right.BytesWritten - left.BytesWritten,
            Math.Max(0, right.MaxObservedFileSize - left.MaxObservedFileSize));
}
