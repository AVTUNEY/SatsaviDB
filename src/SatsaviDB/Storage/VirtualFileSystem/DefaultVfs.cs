using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Common;
using System.Runtime.InteropServices;

namespace SatsaviDB.IO;

/// <summary>
/// Represents default vfs.
/// </summary>
public sealed class DefaultVfs : IVirtualFileSystem
{
    /// <summary>
    /// Gets vfs name.
    /// </summary>
    public const string VfsName = "default";
    /// <summary>
    /// Gets name.
    /// </summary>
    public string Name => VfsName;
    /// <summary>
    /// Gets max path length.
    /// </summary>
    public int MaxPathLength => 4096;

    /// <summary>
    /// Opens the requested resource.
    /// </summary>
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

            var mode = (flags & OpenFlags.Create) != 0
                ? FileMode.OpenOrCreate
                : FileMode.Open;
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
            CrossProcessFileLock? crossProcessLock = null;
            if ((flags & OpenFlags.MainDb) != 0)
            {
                try
                {
                    crossProcessLock = new CrossProcessFileLock(path);
                }
                catch
                {
                    stream.Dispose();
                    throw;
                }
            }

            file = new DefaultFile(path, stream, flags, crossProcessLock);
            return ResultCode.OK;
        }
        catch (UnauthorizedAccessException ex) { VfsErrorState.Capture(ex); return ResultCode.Perm; }
        catch (DirectoryNotFoundException ex) { VfsErrorState.Capture(ex); return ResultCode.CantOpen; }
        catch (IOException ex) when (IsLocked(ex)) { VfsErrorState.Capture(ex); return ResultCode.Busy; }
        catch (IOException ex) { VfsErrorState.Capture(ex); return ResultCode.CantOpen; }
    }

    /// <summary>
    /// Performs the delete operation.
    /// </summary>
    public ResultCode Delete(string path, bool syncDir)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
            if (syncDir && !DirectoryMetadataSync.Flush(
                Path.GetDirectoryName(Path.GetFullPath(path))!))
                return ResultCode.IoErr;
            return ResultCode.OK;
        }
        catch (IOException ex) { VfsErrorState.Capture(ex); return ResultCode.IoErr; }
        catch (UnauthorizedAccessException ex) { VfsErrorState.Capture(ex); return ResultCode.Perm; }
    }

    /// <summary>
    /// Performs the access operation.
    /// </summary>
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
        catch (IOException ex) { VfsErrorState.Capture(ex); return ResultCode.IoErr; }
        catch (UnauthorizedAccessException ex) { VfsErrorState.Capture(ex); return ResultCode.Perm; }
        catch (ArgumentException ex) { VfsErrorState.Capture(ex); return ResultCode.IoErr; }
    }

    /// <summary>
    /// Performs the full pathname operation.
    /// </summary>
    public ResultCode FullPathname(string path, out string fullPath)
    {
        try
        {
            fullPath = Path.GetFullPath(path);
            return ResultCode.OK;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
            or PathTooLongException or UnauthorizedAccessException)
        {
            VfsErrorState.Capture(ex);
            fullPath = path;
            return ResultCode.CantOpen;
        }
    }

    /// <summary>
    /// Performs the randomness operation.
    /// </summary>
    public ResultCode Randomness(Span<byte> buf)
    {
        SatsaviRandom.Instance.NextBytes(buf);
        return ResultCode.OK;
    }

    /// <summary>
    /// Performs the sleep operation.
    /// </summary>
    public int Sleep(int microseconds)
    {
        int ms = Math.Max(1, microseconds / 1000);
        Thread.Sleep(ms);
        return ms * 1000;
    }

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
    public int GetLastError() => VfsErrorState.LastError;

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
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}

internal static class DirectoryMetadataSync
{
    internal static bool Flush(string directory)
    {
        if (OperatingSystem.IsWindows())
            return true;
        int descriptor = Open(directory, 0);
        if (descriptor < 0) return false;
        try { return Fsync(descriptor) == 0; }
        finally { Close(descriptor); }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open(string path, int flags);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int descriptor);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int descriptor);
}

internal static class CanonicalFilePath
{
    internal static string Resolve(string path)
    {
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
            return full;
        IntPtr resolved = RealPath(full, IntPtr.Zero);
        if (resolved == IntPtr.Zero)
            return full;
        try
        {
            return Marshal.PtrToStringUTF8(resolved) ?? full;
        }
        finally
        {
            Free(resolved);
        }
    }

    [DllImport("libc", EntryPoint = "realpath", SetLastError = true)]
    private static extern IntPtr RealPath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr resolved);

    [DllImport("libc", EntryPoint = "free")]
    private static extern void Free(IntPtr pointer);
}

internal static class VfsErrorState
{
    [ThreadStatic]
    private static int t_lastError;

    internal static int LastError => t_lastError;
    internal static void Capture(Exception exception) => t_lastError = exception.HResult;
    internal static void CaptureNative() => t_lastError = Marshal.GetLastPInvokeError();
}

internal sealed class DefaultFile : IVirtualFile
{
    private readonly string _path;
    private readonly FileStream _stream;
    private readonly OpenFlags _flags;
    private readonly CrossProcessFileLock? _crossProcessLock;
    private LockType _lockLevel = LockType.None;
    private bool _disposed;
    private bool _directorySynced;

    internal DefaultFile(string path, FileStream stream, OpenFlags flags, CrossProcessFileLock? crossProcessLock = null)
    {
        _path = path;
        _stream = stream;
        _flags = flags;
        _crossProcessLock = crossProcessLock;
    }

    public ResultCode Read(Span<byte> buf, int count, long offset)
    {
        try
        {
            int read = RandomAccess.Read(_stream.SafeFileHandle, buf.Slice(0, count), offset);
            if (read < count)
            {
                buf.Slice(read, count - read).Clear();
                return (ResultCode)ExtendedResultCode.IoErrShortRead;
            }
            return ResultCode.OK;
        }
        catch (IOException ex) { VfsErrorState.Capture(ex); return ResultCode.IoErr; }
    }

    public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
    {
        try
        {
            RandomAccess.Write(_stream.SafeFileHandle, buf.Slice(0, count), offset);
            return ResultCode.OK;
        }
        catch (IOException ex)
        {
            VfsErrorState.Capture(ex);
            return IsDiskFull(ex) ? ResultCode.Full : ResultCode.IoErr;
        }
    }

    public ResultCode Truncate(long size)
    {
        try { _stream.SetLength(size); return ResultCode.OK; }
        catch (IOException ex) { VfsErrorState.Capture(ex); return ResultCode.IoErr; }
    }

    public ResultCode Sync(SyncFlags flags)
    {
        try
        {
            var syncType = (SyncFlags)((int)flags & 0x0f);
            _stream.Flush(flushToDisk: false);
            if (syncType == SyncFlags.Full && !NativeFileSync.Flush(_stream.SafeFileHandle))
            {
                VfsErrorState.CaptureNative();
                return ResultCode.IoErr;
            }
            return SyncCreatedSuperJournalDirectory();
        }
        catch (IOException ex) { VfsErrorState.Capture(ex); return ResultCode.IoErr; }
    }

    private ResultCode SyncCreatedSuperJournalDirectory()
    {
        if (_directorySynced || (_flags & (OpenFlags.SuperJournal | OpenFlags.Create)) !=
            (OpenFlags.SuperJournal | OpenFlags.Create))
            return ResultCode.OK;
        if (!DirectoryMetadataSync.Flush(Path.GetDirectoryName(Path.GetFullPath(_path))!))
            return ResultCode.IoErr;
        _directorySynced = true;
        return ResultCode.OK;
    }

    public ResultCode FileSize(out long size)
    {
        try { size = _stream.Length; return ResultCode.OK; }
        catch (IOException ex) { VfsErrorState.Capture(ex); size = 0; return ResultCode.IoErr; }
    }

    public ResultCode Lock(LockType lockType)
    {
        if (lockType <= _lockLevel) return ResultCode.OK;
        if (lockType == LockType.Exclusive && _lockLevel >= LockType.Reserved)
        {
            if (_lockLevel < LockType.Pending && !TryRaiseLock(LockType.Pending))
                return ResultCode.Busy;
            return TryRaiseLock(LockType.Exclusive) ? ResultCode.OK : ResultCode.Busy;
        }
        return TryRaiseLock(lockType) ? ResultCode.OK : ResultCode.Busy;
    }

    private bool TryRaiseLock(LockType lockType)
    {
        if (!FileLockTable.TryAcquire(_path, lockType, _lockLevel)) return false;
        if (_crossProcessLock != null && !_crossProcessLock.TryAcquire(lockType, _lockLevel))
        {
            FileLockTable.Release(_path, lockType, _lockLevel);
            return false;
        }
        _lockLevel = lockType;
        return true;
    }

    public ResultCode Unlock(LockType lockType)
    {
        if (lockType >= _lockLevel) return ResultCode.OK;
        _crossProcessLock?.Release(_lockLevel, lockType);
        FileLockTable.Release(_path, _lockLevel, lockType);
        _lockLevel = lockType;
        return ResultCode.OK;
    }

    public ResultCode CheckReservedLock(out bool reserved)
    {
        reserved = FileLockTable.HasReservedLock(_path, this) || (_crossProcessLock?.HasReservedLock() ?? false);
        return ResultCode.OK;
    }

    public ResultCode FileControl(int op, object? arg)
    {
        if (op == FileControlOp.SizeHint && arg is long hint)
        {
            try
            {
                _stream.SetLength(Math.Max(_stream.Length, hint));
                return ResultCode.OK;
            }
            catch (UnauthorizedAccessException ex)
            {
                VfsErrorState.Capture(ex);
                return ResultCode.Perm;
            }
            catch (IOException ex)
            {
                VfsErrorState.Capture(ex);
                return ResultCode.IoErr;
            }
        }
        if (op == FileControlOp.ChunkSize) return ResultCode.OK;
        return ResultCode.NotFound;
    }

    public int SectorSize => 4096;
    public DeviceCharacteristics DeviceCharacteristics => DeviceCharacteristics.None;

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
        _crossProcessLock?.Release(_lockLevel, LockType.None);
        _stream.Dispose();
        _crossProcessLock?.Dispose();
    }

    private static bool IsDiskFull(IOException exception)
    {
        int code = exception.HResult & 0xFFFF;
        return code is 0x27 or 0x70;
    }
}

internal static class NativeFileSync
{
    internal static bool Flush(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
            return FlushFileBuffers(handle);
        int descriptor = unchecked((int)handle.DangerousGetHandle());
        return Fsync(descriptor) == 0;
    }

    [System.Runtime.InteropServices.DllImport("libc", EntryPoint = "fsync",
        SetLastError = true)]
    private static extern int Fsync(int descriptor);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(
        System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool FlushFileBuffers(
        Microsoft.Win32.SafeHandles.SafeFileHandle handle);
}

internal sealed class CrossProcessFileLock : IDisposable
{
    private static int _nextSharedSlot;
    private const long ReservedByte = 0;
    private const long PendingByte = 1;
    private const long SharedStart = 2;
    private const int SharedSlots = 256;

    private readonly FileStream? _stream;
    private readonly int _lockDescriptor = -1;
    private readonly int _pendingDescriptor = -1;
    private readonly string _writerPath;
    private int _sharedSlot = -1;
    private bool _reserved;
    private bool _pending;
    private bool _exclusive;

    public CrossProcessFileLock(string databasePath)
    {
        var lockPath = Path.GetFullPath(databasePath) + ".lock";
        _writerPath = lockPath + ".writer";
        if (OperatingSystem.IsWindows())
        {
            _stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            if (_stream.Length < SharedStart + SharedSlots)
                _stream.SetLength(SharedStart + SharedSlots);
            return;
        }

        _lockDescriptor = OpenUnlockedDescriptor(lockPath);
        try
        {
            _pendingDescriptor = OpenUnlockedDescriptor(lockPath + ".pending");
        }
        catch
        {
            NativeClose(_lockDescriptor);
            throw;
        }
    }

    private static int OpenUnlockedDescriptor(string path)
    {
        if (!File.Exists(path))
        {
            try
            {
                using FileStream created = new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            }
            catch (IOException) when (File.Exists(path))
            {
            }
        }

        int descriptor = NativeOpen(path, OpenReadWrite);
        if (descriptor < 0)
            throw new IOException(
                $"Cannot open lock file '{path}' (errno {Marshal.GetLastPInvokeError()}).");
        return descriptor;
    }

    public bool TryAcquire(LockType requested, LockType current)
    {
        try
        {
            if (requested >= LockType.Shared && current < LockType.Shared && !TryAcquireShared()) return Rollback(requested, current);
            if (requested >= LockType.Reserved && current < LockType.Reserved && !TryLock(ReservedByte, 1)) return Rollback(requested, current);
            if (requested >= LockType.Reserved && current < LockType.Reserved) _reserved = true;
            if (requested >= LockType.Pending && current < LockType.Pending && !TryLock(PendingByte, 1)) return Rollback(requested, current);
            if (requested >= LockType.Pending && current < LockType.Pending) _pending = true;
            if (requested >= LockType.Exclusive && current < LockType.Exclusive)
            {
                ReleaseSharedSlot();
                if (!TryLock(SharedStart, SharedSlots))
                {
                    TryAcquireShared(ignorePending: true);
                    return Rollback(requested, current);
                }
                _exclusive = true;
            }
            return true;
        }
        catch (IOException exception)
        {
            VfsErrorState.Capture(exception);
            return Rollback(requested, current);
        }
    }

    private bool Rollback(LockType requested, LockType current)
    {
        Release(requested, current);
        return false;
    }

    public void Release(LockType current, LockType target)
    {
        if (current >= LockType.Exclusive && target < LockType.Exclusive && _exclusive)
        {
            TryUnlock(SharedStart, SharedSlots);
            _exclusive = false;
            if (target >= LockType.Shared) TryAcquireShared(ignorePending: true);
        }
        if (current >= LockType.Pending && target < LockType.Pending && _pending)
        {
            TryUnlock(PendingByte, 1);
            _pending = false;
        }
        if (current >= LockType.Reserved && target < LockType.Reserved && _reserved)
        {
            TryUnlock(ReservedByte, 1);
            _reserved = false;
        }
        if (current >= LockType.Shared && target < LockType.Shared)
            ReleaseSharedSlot();
    }

    public bool HasReservedLock()
    {
        if (_reserved || _pending || _exclusive) return true;
        if (!TryLock(ReservedByte, 1)) return true;
        TryUnlock(ReservedByte, 1);
        return false;
    }

    private bool TryAcquireShared(bool ignorePending = false)
    {
        if (_sharedSlot >= 0) return true;
        if (!ignorePending)
        {
            if (!TryLock(PendingByte, 1)) return false;
            TryUnlock(PendingByte, 1);
        }

        int start = (Interlocked.Increment(ref _nextSharedSlot) & int.MaxValue) % SharedSlots;
        for (int i = 0; i < SharedSlots; i++)
        {
            int slot = (start + i) % SharedSlots;
            if (!TryLock(SharedStart + slot, 1)) continue;
            _sharedSlot = slot;
            return true;
        }
        return false;
    }

    private void ReleaseSharedSlot()
    {
        if (_sharedSlot < 0) return;
        TryUnlock(SharedStart + _sharedSlot, 1);
        _sharedSlot = -1;
    }

    private bool TryLock(long offset, long length)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (offset == ReservedByte)
                return CrossProcessWriterTable.TryAcquire(_writerPath, this);
            int descriptor = offset == PendingByte ? _pendingDescriptor : _lockDescriptor;
            int operation = offset >= SharedStart && length == 1 ? LockShared : LockExclusive;
            return Flock(descriptor, operation | LockNonBlocking) == 0;
        }
#pragma warning disable CA1416
        try { _stream!.Lock(offset, length); return true; }
#pragma warning restore CA1416
        catch (IOException exception)
        {
            VfsErrorState.Capture(exception);
            return false;
        }
    }

    private void TryUnlock(long offset, long length)
    {
        if (!OperatingSystem.IsWindows())
        {
            if (offset == ReservedByte)
            {
                CrossProcessWriterTable.Release(_writerPath, this);
                return;
            }
            Flock(offset == PendingByte ? _pendingDescriptor : _lockDescriptor, LockUnlock);
            return;
        }
#pragma warning disable CA1416
        try { _stream!.Unlock(offset, length); }
#pragma warning restore CA1416
        catch (IOException exception) { VfsErrorState.Capture(exception); }
    }

    public void Dispose()
    {
        Release(LockType.Exclusive, LockType.None);
        if (_pendingDescriptor >= 0) NativeClose(_pendingDescriptor);
        if (_lockDescriptor >= 0) NativeClose(_lockDescriptor);
        _stream?.Dispose();
    }

    private const int OpenReadWrite = 0x0002;
    private const int LockShared = 1;
    private const int LockExclusive = 2;
    private const int LockNonBlocking = 4;
    private const int LockUnlock = 8;

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(int fd, int operation);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int NativeOpen(string path, int flags);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int NativeClose(int descriptor);
}

internal static class CrossProcessWriterTable
{
    private sealed class Entry
    {
        public required object Owner;
        public required FileStream Stream;
    }

    private static readonly object Sync = new();
    private static readonly Dictionary<string, Entry> Entries = new(StringComparer.Ordinal);

    public static bool TryAcquire(string path, object owner)
    {
        lock (Sync)
        {
            if (Entries.TryGetValue(path, out var existing))
                return ReferenceEquals(existing.Owner, owner);
            try
            {
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                Entries[path] = new Entry { Owner = owner, Stream = stream };
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }
    }

    public static void Release(string path, object owner)
    {
        lock (Sync)
        {
            if (!Entries.TryGetValue(path, out var entry) || !ReferenceEquals(entry.Owner, owner)) return;
            Entries.Remove(path);
            entry.Stream.Dispose();
        }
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
