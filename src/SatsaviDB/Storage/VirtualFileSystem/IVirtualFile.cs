namespace SatsaviDB.IO;

/// <summary>
/// Defines random-access, locking, synchronization, and shared-memory operations
/// for an open database file.
/// </summary>
/// <remarks>
/// Offsets and lengths are expressed in bytes. Implementations must preserve
/// lock transitions and synchronization ordering across processes where the
/// backing store supports them. Ordinary storage failures are returned as
/// <see cref="ResultCode"/> values. Dispose releases the file and all associated
/// locks, mappings, and operating-system resources. For reads and writes,
/// <c>count</c> must be non-negative and no greater than the supplied span
/// length, and <c>offset</c> must be non-negative.
/// </remarks>
public interface IVirtualFile : IDisposable
{

    /// <summary>
    /// Reads exactly the requested byte range or reports a short-read result.
    /// </summary>
    /// <remarks>A short read copies the available prefix and clears the unread tail.</remarks>
    ResultCode Read(Span<byte> buf, int count, long offset);

    /// <summary>
    /// Writes the requested byte range at the specified file offset.
    /// </summary>
    /// <remarks><see cref="ResultCode.OK"/> means all requested bytes were accepted.</remarks>
    ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset);

    /// <summary>
    /// Changes the logical file length.
    /// </summary>
    ResultCode Truncate(long size);

    /// <summary>
    /// Flushes buffered file data according to the requested durability flags.
    /// </summary>
    ResultCode Sync(SyncFlags flags);

    /// <summary>
    /// Gets the current logical file length.
    /// </summary>
    ResultCode FileSize(out long size);

    /// <summary>
    /// Raises the file lock to the requested level.
    /// </summary>
    ResultCode Lock(LockType lockType);

    /// <summary>
    /// Lowers the file lock to the requested level.
    /// </summary>
    ResultCode Unlock(LockType lockType);

    /// <summary>
    /// Determines whether this or another handle holds a reserved-or-higher lock.
    /// </summary>
    ResultCode CheckReservedLock(out bool reserved);

    /// <summary>
    /// Executes an implementation-specific file-control operation.
    /// </summary>
    ResultCode FileControl(int op, object? arg);

    /// <summary>
    /// Gets the storage device sector size in bytes.
    /// </summary>
    int SectorSize { get; }

    /// <summary>
    /// Gets the atomicity and durability capabilities reported by the device.
    /// </summary>
    DeviceCharacteristics DeviceCharacteristics { get; }

    /// <summary>
    /// Maps or obtains a shared-memory region used by WAL coordination.
    /// </summary>
    /// <remarks>The returned memory remains valid until unmap or disposal.</remarks>
    ResultCode ShmMap(int region, int regionSize, bool extend, out Memory<byte> memory);

    /// <summary>
    /// Applies a shared-memory lock transition over the specified lock range.
    /// </summary>
    ResultCode ShmLock(int offset, int count, ShmLockFlags flags);

    /// <summary>
    /// Establishes the memory-ordering barrier required by shared-memory users.
    /// </summary>
    void ShmBarrier();

    /// <summary>
    /// Unmaps shared memory and optionally deletes its backing storage.
    /// </summary>
    ResultCode ShmUnmap(bool deleteFlag);

    /// <summary>
    /// Attempts to expose a direct mapped view of a file range.
    /// </summary>
    ResultCode Fetch(long offset, int count, out Memory<byte> memory);

    /// <summary>
    /// Releases a view previously returned by <see cref="Fetch"/>.
    /// </summary>
    ResultCode Unfetch(long offset, Memory<byte> memory);
}

/// <summary>
/// Defines the supported shm lock flags values.
/// </summary>
[Flags]
public enum ShmLockFlags : int
{
    /// <summary>
    /// Represents the unlock value.
    /// </summary>
    Unlock = 1,
    /// <summary>
    /// Represents the shared value.
    /// </summary>
    Shared = 2,
    /// <summary>
    /// Represents the exclusive value.
    /// </summary>
    Exclusive = 4,
    /// <summary>
    /// Represents the no block value.
    /// </summary>
    NoBlock = 8,
}

