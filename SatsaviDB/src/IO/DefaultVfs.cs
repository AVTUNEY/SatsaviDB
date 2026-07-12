using SatsaviDB.Utils;
using SatsaviDB.Utils.Common;

namespace SatsaviDB.IO;

public sealed class DefaultVfs : IVirtualFileSystem
{
    public const string VfsName = "default";
    public string Name => VfsName;
    public int MaxPathLength => 4096;

    public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file, out OpenFlags flagsOut)
    {
        flagsOut = flags;
        file = null;

        try
        {

            if (path == null || path == ":memory:" ||
                (flags & OpenFlags.Memory) != 0)
            {
                file = new MemoryFile(null);
                flagsOut = flags | OpenFlags.Memory;
                return ResultCode.OK;
            }

            var mode = FileMode.OpenOrCreate;
            var access = FileAccess.ReadWrite;
            var share = FileShare.ReadWrite | FileShare.Delete;
            var options = FileOptions.None;

            if ((flags & OpenFlags.ReadOnly) != 0 && (flags & OpenFlags.ReadWrite) == 0)
                access = FileAccess.Read;

            if ((flags & OpenFlags.Exclusive) != 0)
                share = FileShare.None;

            if ((flags & OpenFlags.DeleteOnClose) != 0)
                options |= FileOptions.DeleteOnClose;

            if ((flags & (OpenFlags.MainDb | OpenFlags.MainJournal)) != 0)
                options |= FileOptions.WriteThrough;

            var stream = new FileStream(path, mode, access, share, 4096, options);
            IDisposable? processOwnership = null;
            if ((flags & OpenFlags.MainDb) != 0)
            {
                processOwnership = ProcessFileOwnership.TryAcquire(path);
                if (processOwnership == null)
                {
                    stream.Dispose();
                    return ResultCode.Busy;
                }
            }

            file = new DefaultFile(path, stream, flags, processOwnership);
            return ResultCode.OK;
        }
        catch (UnauthorizedAccessException) { return ResultCode.Perm; }
        catch (DirectoryNotFoundException) { return ResultCode.CantOpen; }
        catch (IOException ex) when (IsLocked(ex)) { return ResultCode.Busy; }
        catch (IOException) { return ResultCode.CantOpen; }
    }

    public ResultCode Delete(string path, bool syncDir)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);

            return ResultCode.OK;
        }
        catch (IOException) { return ResultCode.IoErr; }
        catch (UnauthorizedAccessException) { return ResultCode.Perm; }
    }

    public ResultCode Access(string path, AccessType access, out bool result)
    {
        result = false;
        try
        {
            result = access switch
            {
                AccessType.Exists => File.Exists(path) || Directory.Exists(path),
                AccessType.ReadWrite => CanReadWrite(path),
                AccessType.Read => File.Exists(path),
                _ => false,
            };
            return ResultCode.OK;
        }
        catch { return ResultCode.IoErr; }
    }

    public ResultCode FullPathname(string path, out string fullPath)
    {
        try
        {
            fullPath = Path.GetFullPath(path);
            return ResultCode.OK;
        }
        catch
        {
            fullPath = path;
            return ResultCode.CantOpen;
        }
    }

    public ResultCode Randomness(Span<byte> buf)
    {
        SatsaviRandom.Instance.NextBytes(buf);
        return ResultCode.OK;
    }

    public int Sleep(int microseconds)
    {
        int ms = Math.Max(1, microseconds / 1000);
        Thread.Sleep(ms);
        return ms * 1000;
    }

    public ResultCode CurrentTimeInt64(out long unixMs)
    {

        unixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return ResultCode.OK;
    }

    public int GetLastError() => 0;

    private static bool IsLocked(IOException ex) =>
        ex.HResult == unchecked((int)0x80070020) ||
        ex.HResult == unchecked((int)0x80070021) ||
        (ex.Message.Contains("lock", StringComparison.OrdinalIgnoreCase));

    private static bool CanReadWrite(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch { return false; }
    }
}

internal sealed class DefaultFile : IVirtualFile
{
    private readonly string _path;
    private readonly FileStream _stream;
    private readonly OpenFlags _flags;
    private readonly IDisposable? _processOwnership;
    private LockType _lockLevel = LockType.None;
    private bool _disposed;

    internal DefaultFile(string path, FileStream stream, OpenFlags flags, IDisposable? processOwnership = null)
    {
        _path = path;
        _stream = stream;
        _flags = flags;
        _processOwnership = processOwnership;
    }

    private long _lastPosAfterIo = -1;

    public ResultCode Read(Span<byte> buf, int count, long offset)
    {
        try
        {
            if (_lastPosAfterIo != offset)
                _stream.Seek(offset, SeekOrigin.Begin);
            int read = _stream.Read(buf.Slice(0, count));
            _lastPosAfterIo = offset + read;
            if (read < count)
            {
                buf.Slice(read, count - read).Clear();
                return (ResultCode)ExtendedResultCode.IoErrShortRead;
            }
            return ResultCode.OK;
        }
        catch (IOException) { _lastPosAfterIo = -1; return ResultCode.IoErr; }
    }

    public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
    {
        try
        {
            if (_lastPosAfterIo != offset)
                _stream.Seek(offset, SeekOrigin.Begin);
            _stream.Write(buf.Slice(0, count));
            _lastPosAfterIo = offset + count;
            return ResultCode.OK;
        }
        catch (IOException) { _lastPosAfterIo = -1; return ResultCode.Full; }
    }

    public ResultCode Truncate(long size)
    {
        try { _stream.SetLength(size); return ResultCode.OK; }
        catch (IOException) { return ResultCode.IoErr; }
    }

    public ResultCode Sync(SyncFlags flags)
    {
        try
        {
            _stream.Flush(flushToDisk: (flags & SyncFlags.Full) != 0);
            return ResultCode.OK;
        }
        catch (IOException) { return ResultCode.IoErr; }
    }

    public ResultCode FileSize(out long size)
    {
        try { size = _stream.Length; return ResultCode.OK; }
        catch (IOException) { size = 0; return ResultCode.IoErr; }
    }

    public ResultCode Lock(LockType lockType)
    {
        if (lockType <= _lockLevel) return ResultCode.OK;

        bool ok = FileLockTable.TryAcquire(_path, lockType, _lockLevel);
        if (!ok) return lockType >= LockType.Exclusive ? ResultCode.Busy : ResultCode.Busy;
        _lockLevel = lockType;
        return ResultCode.OK;
    }

    public ResultCode Unlock(LockType lockType)
    {
        if (lockType >= _lockLevel) return ResultCode.OK;
        FileLockTable.Release(_path, _lockLevel, lockType);
        _lockLevel = lockType;
        return ResultCode.OK;
    }

    public ResultCode CheckReservedLock(out bool reserved)
    {
        reserved = FileLockTable.HasReservedLock(_path, this);
        return ResultCode.OK;
    }

    public ResultCode FileControl(int op, object? arg)
    {
        if (op == FileControlOp.SizeHint && arg is long hint)
        {
            try { _stream.SetLength(Math.Max(_stream.Length, hint)); }
            catch { }
            return ResultCode.OK;
        }
        if (op == FileControlOp.ChunkSize) return ResultCode.OK;
        return ResultCode.NotFound;
    }

    public int SectorSize => 4096;
    public DeviceCharacteristics DeviceCharacteristics => DeviceCharacteristics.SafeAppend;

    public ResultCode ShmMap(int region, int regionSize, bool extend, out Memory<byte> memory)
    {

        memory = Memory<byte>.Empty;
        return ResultCode.IoErr;
    }
    public ResultCode ShmLock(int offset, int count, ShmLockFlags flags) => ResultCode.IoErr;
    public void ShmBarrier() { }
    public ResultCode ShmUnmap(bool deleteFlag) => ResultCode.OK;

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
        FileLockTable.Release(_path, _lockLevel, LockType.None);
        _stream.Dispose();
        _processOwnership?.Dispose();
    }
}

internal static class ProcessFileOwnership
{
    private sealed class Entry
    {
        public required FileStream LockFile;
        public required string LockPath;
        public int RefCount;
    }

    private sealed class Lease : IDisposable
    {
        private readonly string _path;
        private bool _disposed;

        public Lease(string path) => _path = path;

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Release(_path);
        }
    }

    private static readonly object Sync = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.OrdinalIgnoreCase);

    public static IDisposable? TryAcquire(string path)
    {
        var fullPath = Path.GetFullPath(path);
        lock (Sync)
        {
            if (Entries.TryGetValue(fullPath, out var existing))
            {
                existing.RefCount++;
                return new Lease(fullPath);
            }

            var lockPath = LockPath(fullPath);
            FileStream lockFile;
            try
            {
                lockFile = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }

            Entries.Add(fullPath, new Entry { LockFile = lockFile, LockPath = lockPath, RefCount = 1 });
            return new Lease(fullPath);
        }
    }

    private static void Release(string fullPath)
    {
        lock (Sync)
        {
            if (!Entries.TryGetValue(fullPath, out var entry))
                return;

            entry.RefCount--;
            if (entry.RefCount > 0)
                return;

            Entries.Remove(fullPath);
            entry.LockFile.Dispose();
            try { File.Delete(entry.LockPath); }
            catch { }
        }
    }

    private static string LockPath(string fullPath)
    {
        var normalized = OperatingSystem.IsWindows()
            ? fullPath.ToUpperInvariant()
            : fullPath;
        var bytes = System.Text.Encoding.UTF8.GetBytes(normalized);
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return Path.Combine(Path.GetTempPath(), "SatsaviDB-" + Convert.ToHexString(hash) + ".lock");
    }
}

internal static class FileLockTable
{
    private sealed class Entry
    {
        public int SharedCount;
        public bool HasReserved;
        public bool HasPending;
        public bool HasExclusive;
        public readonly object Sync = new();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Entry>
        _table = new(StringComparer.Ordinal);

    public static bool TryAcquire(string path, LockType requested, LockType current)
    {
        var e = _table.GetOrAdd(path, _ => new Entry());
        lock (e.Sync)
        {
            return requested switch
            {
                LockType.Shared => !e.HasExclusive && !e.HasPending && TakeShared(e),
                LockType.Reserved => !e.HasReserved && !e.HasExclusive && TakeReserved(e),
                LockType.Pending => !e.HasExclusive && TakePending(e),
                LockType.Exclusive => e.SharedCount <= 1 && !e.HasExclusive && TakeExclusive(e),
                _ => false,
            };
        }
    }

    public static void Release(string path, LockType from, LockType to)
    {
        if (!_table.TryGetValue(path, out var e)) return;
        lock (e.Sync)
        {
            if (from >= LockType.Exclusive && to < LockType.Exclusive) e.HasExclusive = false;
            if (from >= LockType.Pending && to < LockType.Pending) e.HasPending = false;
            if (from >= LockType.Reserved && to < LockType.Reserved) e.HasReserved = false;
            if (from >= LockType.Shared && to < LockType.Shared) e.SharedCount = Math.Max(0, e.SharedCount - 1);
        }
    }

    public static bool HasReservedLock(string path, DefaultFile _)
    {
        if (!_table.TryGetValue(path, out var e)) return false;
        lock (e.Sync) return e.HasReserved || e.HasPending || e.HasExclusive;
    }

    private static bool TakeShared(Entry e) { e.SharedCount++; return true; }
    private static bool TakeReserved(Entry e) { e.HasReserved = true; return true; }
    private static bool TakePending(Entry e) { e.HasPending = true; return true; }
    private static bool TakeExclusive(Entry e) { e.HasExclusive = true; return true; }
}

