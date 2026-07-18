namespace SatsaviDB.IO;

/// <summary>
/// Represents memory journal.
/// </summary>
public sealed class MemoryJournal : IVirtualFile
{
    private const int DefaultChunkSize = 1016;

    private sealed class Chunk
    {
        public Chunk? Next;
        public readonly byte[] Data;
        public Chunk(int size) => Data = new byte[size];
    }

    private readonly int _chunkSize;
    private readonly int _spillThreshold;
    private readonly string? _journalPath;
    private readonly IVirtualFileSystem? _vfs;
    private readonly OpenFlags _openFlags;

    private Chunk? _first;
    private long _endOffset;
    private Chunk? _endChunk;
    private long _readOffset;
    private Chunk? _readChunk;

    private IVirtualFile? _realFile;
    private bool _disposed;

    /// <summary>
    /// Creates mem only.
    /// </summary>
    public static MemoryJournal CreateMemOnly() => new(null, null, 0, -1);

    /// <summary>
    /// Performs the create operation.
    /// </summary>
    public static MemoryJournal Create(
        IVirtualFileSystem vfs, string journalPath,
        OpenFlags flags, int spillBytes)
        => new(vfs, journalPath, flags, spillBytes);

    private MemoryJournal(
        IVirtualFileSystem? vfs, string? path,
        OpenFlags flags, int spill)
    {
        _vfs = vfs;
        _journalPath = path;
        _openFlags = flags;
        _spillThreshold = spill;
        _chunkSize = spill > 0 ? spill : DefaultChunkSize;

        if (spill == 0 && vfs is not null && path is not null)
        {

            vfs.Open(path, flags, out _realFile, out _);
        }
    }

    /// <summary>
    /// Advances to or reads the next available value.
    /// </summary>
    public ResultCode Read(Span<byte> buf, int count, long offset)
    {
        if (_realFile is not null) return _realFile.Read(buf, count, offset);

        if (offset + count > _endOffset)
            return (ResultCode)ExtendedResultCode.IoErrShortRead;

        Chunk? chunk;
        if (_readOffset == offset && offset != 0 && _readChunk is not null)
        {
            chunk = _readChunk;
        }
        else
        {
            long off = 0;
            chunk = _first;
            while (chunk is not null && off + _chunkSize <= offset)
            {
                off += _chunkSize;
                chunk = chunk.Next;
            }
        }

        var chunkOffset = (int)(offset % _chunkSize);
        int remaining = count;
        int outPos = 0;

        while (remaining > 0 && chunk is not null)
        {
            int avail = Math.Min(remaining, _chunkSize - chunkOffset);
            chunk.Data.AsSpan(chunkOffset, avail).CopyTo(buf.Slice(outPos));
            outPos += avail;
            remaining -= avail;
            chunkOffset = 0;
            chunk = chunk.Next;
        }

        _readOffset = offset + count;
        _readChunk = chunk;
        return ResultCode.OK;
    }

    /// <summary>
    /// Writes data to the target.
    /// </summary>
    public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
    {
        if (_realFile is not null) return _realFile.Write(buf, count, offset);

        if (_spillThreshold > 0 && offset + count > _spillThreshold)
        {
            var rc = FlushToDisk();
            if (rc != ResultCode.OK) return rc;
            return _realFile!.Write(buf, count, offset);
        }

        if (offset > 0 && offset < _endOffset)
            TruncateInMemory(offset);

        if (offset == 0 && _first is not null)
        {

            buf.Slice(0, Math.Min(count, _chunkSize)).CopyTo(_first.Data);
            return ResultCode.OK;
        }

        int remaining = count;
        int inPos = 0;
        while (remaining > 0)
        {
            var chunkOffset = (int)(_endOffset % _chunkSize);
            if (chunkOffset == 0)
            {
                var newChunk = new Chunk(_chunkSize);
                if (_endChunk is not null) _endChunk.Next = newChunk;
                else _first = newChunk;
                _endChunk = newChunk;
            }
            int avail = Math.Min(remaining, _chunkSize - chunkOffset);
            buf.Slice(inPos, avail).CopyTo(_endChunk!.Data.AsSpan(chunkOffset));
            inPos += avail;
            remaining -= avail;
            _endOffset += avail;
        }
        return ResultCode.OK;
    }

    /// <summary>
    /// Performs the truncate operation.
    /// </summary>
    public ResultCode Truncate(long size)
    {
        if (_realFile is not null) return _realFile.Truncate(size);
        TruncateInMemory(size);
        return ResultCode.OK;
    }

    /// <summary>
    /// Performs the sync operation.
    /// </summary>
    public ResultCode Sync(SyncFlags flags) => _realFile?.Sync(flags) ?? ResultCode.OK;

    /// <summary>
    /// Performs the file size operation.
    /// </summary>
    public ResultCode FileSize(out long size)
    {
        if (_realFile is not null) return _realFile.FileSize(out size);
        size = _endOffset;
        return ResultCode.OK;
    }

    /// <summary>
    /// Gets is in memory.
    /// </summary>
    public bool IsInMemory => _realFile is null;

    /// <summary>
    /// Creates disk journal.
    /// </summary>
    public ResultCode CreateDiskJournal()
    {
        if (_realFile is not null) return ResultCode.OK;
        if (_spillThreshold <= 0) return ResultCode.OK;
        return FlushToDisk();
    }

    private ResultCode FlushToDisk()
    {
        if (_vfs is null || _journalPath is null) return ResultCode.IoErr;

        var rc = _vfs.Open(_journalPath, _openFlags, out var real, out _);
        if (rc != ResultCode.OK || real is null) return rc;

        long off = 0;
        for (var c = _first; c is not null; c = c.Next)
        {
            var bytes = (int)Math.Min(_chunkSize, _endOffset - off);
            if (bytes <= 0) break;
            rc = real.Write(c.Data, bytes, off);
            if (rc != ResultCode.OK)
            {
                real.Dispose();
                return rc;
            }
            off += bytes;
        }

        _first = null;
        _endChunk = null;
        _realFile = real;
        return ResultCode.OK;
    }

    private void TruncateInMemory(long size)
    {
        if (size == 0)
        {
            _first = _endChunk = null;
        }
        else
        {
            long off = _chunkSize;
            var chunk = _first;
            while (chunk is not null && off < size)
            {
                off += _chunkSize;
                chunk = chunk.Next;
            }
            if (chunk is not null) chunk.Next = null;
            _endChunk = chunk;
        }
        _endOffset = size;
        _readOffset = 0;
        _readChunk = null;
    }

    /// <summary>
    /// Performs the lock operation.
    /// </summary>
    public ResultCode Lock(LockType t) => ResultCode.OK;
    /// <summary>
    /// Performs the unlock operation.
    /// </summary>
    public ResultCode Unlock(LockType t) => ResultCode.OK;
    /// <summary>
    /// Performs the check reserved lock operation.
    /// </summary>
    public ResultCode CheckReservedLock(out bool r) { r = false; return ResultCode.OK; }
    /// <summary>
    /// Performs the file control operation.
    /// </summary>
    public ResultCode FileControl(int op, object? arg) => _realFile?.FileControl(op, arg) ?? ResultCode.NotFound;
    /// <summary>
    /// Gets sector size.
    /// </summary>
    public int SectorSize => _realFile?.SectorSize ?? 4096;
    /// <summary>
    /// Gets device characteristics.
    /// </summary>
    public DeviceCharacteristics DeviceCharacteristics => _realFile?.DeviceCharacteristics ?? DeviceCharacteristics.None;

    /// <summary>
    /// Performs the shm map operation.
    /// </summary>
    public ResultCode ShmMap(int r, int rs, bool e, out Memory<byte> m) { m = Memory<byte>.Empty; return ResultCode.IoErr; }
    /// <summary>
    /// Performs the shm lock operation.
    /// </summary>
    public ResultCode ShmLock(int o, int c, ShmLockFlags f) => ResultCode.IoErr;
    /// <summary>
    /// Performs the shm barrier operation.
    /// </summary>
    public void ShmBarrier() { }
    /// <summary>
    /// Performs the shm unmap operation.
    /// </summary>
    public ResultCode ShmUnmap(bool d) => ResultCode.OK;
    /// <summary>
    /// Performs the fetch operation.
    /// </summary>
    public ResultCode Fetch(long o, int c, out Memory<byte> m) { m = Memory<byte>.Empty; return ResultCode.OK; }
    /// <summary>
    /// Performs the unfetch operation.
    /// </summary>
    public ResultCode Unfetch(long o, Memory<byte> m) => ResultCode.OK;

    /// <summary>
    /// Releases the resources used by this instance.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _realFile?.Dispose();
        _first = _endChunk = null;
    }
}

