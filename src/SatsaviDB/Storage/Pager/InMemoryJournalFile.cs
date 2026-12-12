using SatsaviDB.IO;

namespace SatsaviDB.Storage;

internal sealed class InMemoryJournalFile : IVirtualFile
{
    private const int ChunkSize = 64 * 1024;
    private readonly List<byte[]> _chunks = new();
    private long _length;

    public int SectorSize => 4096;
    public DeviceCharacteristics DeviceCharacteristics => DeviceCharacteristics.None;

    public ResultCode Read(Span<byte> buf, int count, long offset)
    {
        Span<byte> target = buf.Slice(0, count);
        long available = Math.Max(0, Math.Min(count, _length - offset));
        CopyOut(target.Slice(0, (int)available), offset);
        if (available == count)
            return ResultCode.OK;
        target.Slice((int)available).Clear();
        return (ResultCode)ExtendedResultCode.IoErrShortRead;
    }

    public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
    {
        ReadOnlySpan<byte> source = buf.Slice(0, count);
        long end = offset + count;
        while ((long)_chunks.Count * ChunkSize < end)
            _chunks.Add(new byte[ChunkSize]);
        int written = 0;
        while (written < count)
        {
            long position = offset + written;
            int chunkOffset = (int)(position % ChunkSize);
            int length = Math.Min(count - written, ChunkSize - chunkOffset);
            source.Slice(written, length).CopyTo(_chunks[(int)(position / ChunkSize)].AsSpan(chunkOffset));
            written += length;
        }
        if (end > _length)
            _length = end;
        return ResultCode.OK;
    }

    public ResultCode Truncate(long size)
    {
        if (size < _length)
        {
            int keep = (int)((size + ChunkSize - 1) / ChunkSize);
            _chunks.RemoveRange(keep, _chunks.Count - keep);
            if (size % ChunkSize != 0)
                _chunks[^1].AsSpan((int)(size % ChunkSize)).Clear();
            _length = size;
        }
        return ResultCode.OK;
    }

    public ResultCode Sync(SyncFlags flags) => ResultCode.OK;

    public ResultCode FileSize(out long size)
    {
        size = _length;
        return ResultCode.OK;
    }

    public ResultCode Lock(LockType lockType) => ResultCode.OK;
    public ResultCode Unlock(LockType lockType) => ResultCode.OK;

    public ResultCode CheckReservedLock(out bool reserved)
    {
        reserved = false;
        return ResultCode.OK;
    }

    public ResultCode FileControl(int op, object? arg) => ResultCode.NotFound;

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
        _chunks.Clear();
        _length = 0;
    }

    private void CopyOut(Span<byte> destination, long offset)
    {
        int copied = 0;
        while (copied < destination.Length)
        {
            long position = offset + copied;
            int chunkOffset = (int)(position % ChunkSize);
            int length = Math.Min(destination.Length - copied, ChunkSize - chunkOffset);
            _chunks[(int)(position / ChunkSize)].AsSpan(chunkOffset, length).CopyTo(destination.Slice(copied));
            copied += length;
        }
    }
}
