namespace SatsaviDB.IO;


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


    public static MemoryJournal CreateMemOnly() => new(null, null, 0, -1);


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

    public ResultCode Truncate(long size)
    {
        if (_realFile is not null) return _realFile.Truncate(size);
        TruncateInMemory(size);
        return ResultCode.OK;
    }

    public ResultCode Sync(SyncFlags flags) => _realFile?.Sync(flags) ?? ResultCode.OK;

    public ResultCode FileSize(out long size)
    {
        if (_realFile is not null) return _realFile.FileSize(out size);
        size = _endOffset;
        return ResultCode.OK;
    }

    public bool IsInMemory => _realFile is null;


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


    public ResultCode Lock(LockType t) => ResultCode.OK;
    public ResultCode Unlock(LockType t) => ResultCode.OK;
    public ResultCode CheckReservedLock(out bool r) { r = false; return ResultCode.OK; }
    public ResultCode FileControl(int op, object? arg) => _realFile?.FileControl(op, arg) ?? ResultCode.NotFound;
    public int SectorSize => _realFile?.SectorSize ?? 4096;
    public DeviceCharacteristics DeviceCharacteristics => _realFile?.DeviceCharacteristics ?? DeviceCharacteristics.None;

    public ResultCode ShmMap(int r, int rs, bool e, out Memory<byte> m) { m = Memory<byte>.Empty; return ResultCode.IoErr; }
    public ResultCode ShmLock(int o, int c, ShmLockFlags f) => ResultCode.IoErr;
    public void ShmBarrier() { }
    public ResultCode ShmUnmap(bool d) => ResultCode.OK;
    public ResultCode Fetch(long o, int c, out Memory<byte> m) { m = Memory<byte>.Empty; return ResultCode.OK; }
    public ResultCode Unfetch(long o, Memory<byte> m) => ResultCode.OK;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _realFile?.Dispose();
        _first = _endChunk = null;
    }
}
