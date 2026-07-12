using System.Buffers.Binary;
using System.Collections.Concurrent;

namespace SatsaviDB.Storage;

internal sealed class WalIndexFile : IDisposable
{
    private const ulong Magic = 0x53415453484D3031; // SATSHM01
    private const uint Version = 2;
    private const int HeaderSize = 64;
    private const int HeaderCopies = 2;
    private const long CoordinationLockOffset = HeaderSize * HeaderCopies;
    private const long WriterLockOffset = CoordinationLockOffset + 1;
    private const long ReaderBaseOffset = 4096;
    private const int ReaderSlotSize = 32;
    internal const int ReaderSlotCount = 64;
    private const int FrameMapCapacity = 8192;
    private const int FrameMapEntrySize = 8;
    private const long FrameMapBaseOffset = ReaderBaseOffset + ReaderSlotCount * ReaderSlotSize;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProcessLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _path;
    private readonly FileStream _stream;
    private bool _disposed;

    public WalIndexFile(string databasePath)
    {
        _path = Path.GetFullPath(databasePath) + "-shm";
        _stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        long required = FrameMapBaseOffset + FrameMapCapacity * FrameMapEntrySize;
        if (_stream.Length < required)
            _stream.SetLength(required);
    }

    public WalIndexState ReadState()
    {
        ThrowIfDisposed();
        Span<byte> first = stackalloc byte[HeaderSize];
        Span<byte> second = stackalloc byte[HeaderSize];
        bool firstValid = ReadHeader(0, first, out var a);
        bool secondValid = ReadHeader(HeaderSize, second, out var b);
        if (!firstValid) return secondValid ? b : WalIndexState.Empty;
        if (!secondValid) return a;
        return a.Sequence >= b.Sequence ? a : b;
    }

    public WalIndexState Publish(uint generation, uint salt1, uint salt2,
        uint committedFrame, uint databasePages,
        IReadOnlyList<(uint FrameNo, uint Pgno)>? frames = null)
    {
        ThrowIfDisposed();
        using var coordination = AcquireByteLock(CoordinationLockOffset, Timeout.Infinite, default);
        var prior = ReadState();
        return PublishLocked(prior, generation, salt1, salt2, committedFrame,
            databasePages, frames);
    }

    public bool TryPublish(ulong expectedSequence, uint generation, uint salt1,
        uint salt2, uint committedFrame, uint databasePages,
        out WalIndexState published)
    {
        ThrowIfDisposed();
        using var coordination = AcquireByteLock(CoordinationLockOffset, Timeout.Infinite, default);
        var prior = ReadState();
        if (prior.Sequence != expectedSequence)
        {
            published = prior;
            return false;
        }
        published = PublishLocked(prior, generation, salt1, salt2,
            committedFrame, databasePages, frames: null);
        return true;
    }

    private WalIndexState PublishLocked(WalIndexState prior, uint generation,
        uint salt1, uint salt2, uint committedFrame, uint databasePages,
        IReadOnlyList<(uint FrameNo, uint Pgno)>? frames)
    {
        uint firstMappedFrame = 0;
        uint mappedFrameCount = 0;
        if (committedFrame > 0 && frames != null)
        {
            firstMappedFrame = committedFrame >= FrameMapCapacity
                ? committedFrame - FrameMapCapacity + 1
                : 1;
            mappedFrameCount = committedFrame - firstMappedFrame + 1;
            Span<byte> entry = stackalloc byte[FrameMapEntrySize];
            int source = frames.Count - 1;
            for (uint frameNo = committedFrame; frameNo >= firstMappedFrame; frameNo--)
            {
                while (source >= 0 && frames[source].FrameNo > frameNo) source--;
                if (source < 0 || frames[source].FrameNo != frameNo)
                {
                    firstMappedFrame = 0;
                    mappedFrameCount = 0;
                    break;
                }
                BinaryPrimitives.WriteUInt32LittleEndian(entry, frameNo);
                BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], frames[source].Pgno);
                long mapOffset = FrameMapBaseOffset +
                    (frameNo % FrameMapCapacity) * FrameMapEntrySize;
                RandomAccess.Write(_stream.SafeFileHandle, entry, mapOffset);
                if (frameNo == firstMappedFrame) break;
                source--;
            }
        }
        var next = new WalIndexState(prior.Sequence + 1, generation, salt1, salt2,
            committedFrame, databasePages, firstMappedFrame, mappedFrameCount);
        long offset = (next.Sequence & 1) == 0 ? 0 : HeaderSize;
        Span<byte> header = stackalloc byte[HeaderSize];
        EncodeHeader(header, next);
        RandomAccess.Write(_stream.SafeFileHandle, header, offset);
        _stream.Flush(flushToDisk: true);
        return next;
    }

    public bool TryReadFrameMap(WalIndexState snapshot, uint afterFrame,
        List<WalFrameMapEntry> destination)
    {
        ThrowIfDisposed();
        destination.Clear();
        if (snapshot.CommittedFrame <= afterFrame) return true;
        uint first = afterFrame + 1;
        if (snapshot.FirstMappedFrame == 0 || first < snapshot.FirstMappedFrame ||
            snapshot.MappedFrameCount == 0)
            return false;

        Span<byte> entry = stackalloc byte[FrameMapEntrySize];
        for (uint frameNo = first; frameNo <= snapshot.CommittedFrame; frameNo++)
        {
            long offset = FrameMapBaseOffset +
                (frameNo % FrameMapCapacity) * FrameMapEntrySize;
            if (RandomAccess.Read(_stream.SafeFileHandle, entry, offset) != FrameMapEntrySize ||
                BinaryPrimitives.ReadUInt32LittleEndian(entry) != frameNo)
            {
                destination.Clear();
                return false;
            }
            destination.Add(new WalFrameMapEntry(
                frameNo, BinaryPrimitives.ReadUInt32LittleEndian(entry[4..])));
        }

        var confirmed = ReadState();
        if (confirmed.Sequence != snapshot.Sequence)
        {
            destination.Clear();
            return false;
        }
        return true;
    }

    public IDisposable AcquireWriter(int timeoutMilliseconds, CancellationToken cancellationToken)
        => AcquireByteLock(WriterLockOffset, timeoutMilliseconds, cancellationToken);

    public IDisposable RegisterReader(WalReaderSnapshot snapshot, int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var coordination = AcquireByteLock(
            CoordinationLockOffset, timeoutMilliseconds, cancellationToken);
        Span<byte> slot = stackalloc byte[ReaderSlotSize];
        for (int index = 0; index < ReaderSlotCount; index++)
        {
            long offset = ReaderBaseOffset + index * ReaderSlotSize;
            int read = RandomAccess.Read(_stream.SafeFileHandle, slot, offset);
            if (read == ReaderSlotSize)
            {
                int ownerPid = BinaryPrimitives.ReadInt32LittleEndian(slot);
                if (ownerPid != 0 && IsProcessAlive(ownerPid))
                    continue;
            }

            slot.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(slot, Environment.ProcessId);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[4..], snapshot.Generation);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[8..], snapshot.MaximumFrame);
            ulong token = unchecked((ulong)Random.Shared.NextInt64(long.MaxValue)) + 1;
            BinaryPrimitives.WriteUInt64LittleEndian(slot[16..], token);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[24..], Checksum(slot[..24]));
            RandomAccess.Write(_stream.SafeFileHandle, slot, offset);
            return new ReaderLease(this, index, token);
        }
        throw new SatsaviException("no shared WAL reader slots are available", ResultCode.Busy);
    }

    public uint OldestReaderFrame(uint generation, uint fallback)
        => TryGetOldestReaderFrame(generation, out uint oldest) ? oldest : fallback;

    public bool TryGetOldestReaderFrame(uint generation, out uint oldest)
    {
        ThrowIfDisposed();
        oldest = uint.MaxValue;
        bool found = false;
        Span<byte> slot = stackalloc byte[ReaderSlotSize];
        for (int index = 0; index < ReaderSlotCount; index++)
        {
            long offset = ReaderBaseOffset + index * ReaderSlotSize;
            if (RandomAccess.Read(_stream.SafeFileHandle, slot, offset) != ReaderSlotSize)
                continue;
            if (BinaryPrimitives.ReadInt32LittleEndian(slot) == 0 ||
                BinaryPrimitives.ReadUInt32LittleEndian(slot[24..]) != Checksum(slot[..24]) ||
                BinaryPrimitives.ReadUInt32LittleEndian(slot[4..]) != generation)
                continue;
            oldest = Math.Min(oldest, BinaryPrimitives.ReadUInt32LittleEndian(slot[8..]));
            found = true;
        }
        if (!found) oldest = 0;
        return found;
    }

    private void ReleaseReader(int index, ulong token)
    {
        using var coordination = AcquireByteLock(CoordinationLockOffset, Timeout.Infinite, default);
        long offset = ReaderBaseOffset + index * ReaderSlotSize;
        Span<byte> slot = stackalloc byte[ReaderSlotSize];
        if (RandomAccess.Read(_stream.SafeFileHandle, slot, offset) != ReaderSlotSize ||
            BinaryPrimitives.ReadUInt64LittleEndian(slot[16..]) != token)
            return;
        slot.Clear();
        RandomAccess.Write(_stream.SafeFileHandle, slot, offset);
    }

    private IDisposable AcquireByteLock(long offset, int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        string lockPath = _path + (offset == WriterLockOffset ? ".writer-lock" : ".coord-lock");
        var processLock = ProcessLocks.GetOrAdd(lockPath, static _ => new SemaphoreSlim(1, 1));
        var started = timeoutMilliseconds >= 0 ? System.Diagnostics.Stopwatch.StartNew() : null;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int wait = timeoutMilliseconds < 0 ? 25 :
                Math.Min(25, Math.Max(0, timeoutMilliseconds - (int)started!.ElapsedMilliseconds));
            if (processLock.Wait(wait, cancellationToken))
            {
                try
                {
                    var lockStream = new FileStream(lockPath, FileMode.OpenOrCreate,
                        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                    return new ByteLockLease(lockStream, processLock);
                }
                catch (IOException)
                {
                    processLock.Release();
                }
            }
            if (timeoutMilliseconds >= 0 && started!.ElapsedMilliseconds >= timeoutMilliseconds)
                throw new SatsaviException("shared WAL lock is busy", ResultCode.Busy);
            Thread.Sleep(1);
        }
    }

    private bool ReadHeader(long offset, Span<byte> buffer, out WalIndexState state)
    {
        state = default;
        if (RandomAccess.Read(_stream.SafeFileHandle, buffer, offset) != HeaderSize ||
            BinaryPrimitives.ReadUInt64LittleEndian(buffer) != Magic ||
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]) != Version ||
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[56..]) != Checksum(buffer[..56]))
            return false;
        state = new WalIndexState(
            BinaryPrimitives.ReadUInt64LittleEndian(buffer[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[28..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[36..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[40..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[44..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[48..]));
        return true;
    }

    private static void EncodeHeader(Span<byte> buffer, WalIndexState state)
    {
        buffer.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(buffer, Magic);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[8..], Version);
        BinaryPrimitives.WriteUInt64LittleEndian(buffer[16..], state.Sequence);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[24..], state.Generation);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[28..], state.Salt1);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[32..], state.Salt2);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[36..], state.CommittedFrame);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[40..], state.DatabasePages);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[44..], state.FirstMappedFrame);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[48..], state.MappedFrameCount);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[56..], Checksum(buffer[..56]));
    }

    private static uint Checksum(ReadOnlySpan<byte> bytes)
    {
        uint hash = 2166136261;
        foreach (byte value in bytes) hash = (hash ^ value) * 16777619;
        return hash;
    }

    private static bool IsProcessAlive(int processId)
    {
        if (processId == Environment.ProcessId) return true;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
    }

    private sealed class ByteLockLease(FileStream lockStream, SemaphoreSlim processLock) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lockStream.Dispose();
            processLock.Release();
        }
    }

    private sealed class ReaderLease(WalIndexFile owner, int index, ulong token) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                owner.ReleaseReader(index, token);
        }
    }
}
