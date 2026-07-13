using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;

namespace SatsaviDB.Storage;

internal sealed unsafe class WalIndexFile : IDisposable
{
    private const ulong Magic = 0x53415453484D3031; // SATSHM01
    private const uint Version = 2;
    private const int HeaderSize = 64;
    private const int HeaderCopies = 2;
    private const uint StagedVersion = 3;
    private const int StagedHeaderSize = 72;
    private const long CoordinationLockOffset = HeaderSize * HeaderCopies;
    private const long WriterLockOffset = CoordinationLockOffset + 1;
    private const long ProcessBaseOffset = 256;
    private const int ProcessSlotSize = 8;
    private const int ProcessSlotCount = 64;
    private const long ReaderBaseOffset = 4096;
    private const int ReaderSlotSize = 32;
    internal const int ReaderSlotCount = 64;
    private const int FrameMapCapacity = 8192;
    private const int FrameMapEntrySize = 8;
    private const long FrameMapBaseOffset = ReaderBaseOffset + ReaderSlotCount * ReaderSlotSize;
    private const ulong StagedMagic = 0x5341545354473031; // SATSTG01
    private const long StagedHeaderBaseOffset =
        FrameMapBaseOffset + FrameMapCapacity * FrameMapEntrySize;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> ProcessLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _path;
    private readonly FileStream _stream;
    private readonly MemoryMappedFile _mapping;
    private readonly MemoryMappedViewAccessor _view;
    private byte* _mappedBase;
    private bool _disposed;

    public WalIndexFile(string databasePath)
    {
        _path = Path.GetFullPath(databasePath) + "-shm";
        _stream = new FileStream(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
        long required = StagedHeaderBaseOffset + HeaderCopies * StagedHeaderSize;
        if (_stream.Length < required)
            _stream.SetLength(required);
        _mapping = MemoryMappedFile.CreateFromFile(_stream, null, required,
            MemoryMappedFileAccess.ReadWrite, HandleInheritability.None, leaveOpen: true);
        _view = _mapping.CreateViewAccessor(0, required, MemoryMappedFileAccess.ReadWrite);
        byte* pointer = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref pointer);
        _mappedBase = pointer + _view.PointerOffset;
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

    public WalStagedState ReadStagedState()
    {
        ThrowIfDisposed();
        Span<byte> first = stackalloc byte[StagedHeaderSize];
        Span<byte> second = stackalloc byte[StagedHeaderSize];
        bool firstValid = ReadStagedHeader(StagedHeaderBaseOffset, first, out var a);
        bool secondValid = ReadStagedHeader(StagedHeaderBaseOffset + StagedHeaderSize, second, out var b);
        if (!firstValid) return secondValid ? b : WalStagedState.Empty;
        if (!secondValid) return a;
        return a.Sequence >= b.Sequence ? a : b;
    }

    public bool TryStage(ulong expectedPublishedSequence, uint generation, uint salt1,
        uint salt2, uint committedFrame, uint databasePages,
        out WalStagedState staged,
        IReadOnlyList<(uint FrameNo, uint Pgno)> frames)
    {
        ThrowIfDisposed();
        using var coordination = AcquireByteLock(CoordinationLockOffset, Timeout.Infinite, default);
        var published = ReadState();
        if (published.Sequence != expectedPublishedSequence)
        {
            staged = WalStagedState.Empty;
            return false;
        }

        var prior = ReadStagedState();
        uint ownerProcessId = unchecked((uint)Environment.ProcessId);
        if (!prior.IsEmpty && prior.OwnerProcessId != ownerProcessId)
        {
            if (IsProcessAlive(unchecked((int)prior.OwnerProcessId)))
            {
                staged = prior;
                return false;
            }
            ClearStagedHeaders();
            prior = WalStagedState.Empty;
        }
        bool extendsBatch = !prior.IsEmpty &&
            prior.OwnerProcessId == ownerProcessId &&
            prior.BasePublishedSequence == expectedPublishedSequence &&
            prior.Generation == generation && prior.Salt1 == salt1 && prior.Salt2 == salt2 &&
            committedFrame >= prior.CommittedFrame;
        ulong nextSequence = prior.Sequence + 1;
        uint firstMappedFrame = WriteStagedFrameMap(published, prior,
            extendsBatch, committedFrame, frames);
        staged = new WalStagedState(nextSequence, expectedPublishedSequence,
            generation, salt1, salt2, committedFrame, databasePages, firstMappedFrame,
            ownerProcessId, extendsBatch ? prior.CommitCount + 1 : 1);
        WriteStagedHeader(staged);
        return true;
    }

    public bool TryPromoteStaged(ulong expectedPublishedSequence, ulong stagedSequence,
        out WalIndexState published,
        IReadOnlyList<(uint FrameNo, uint Pgno)> frames)
    {
        ThrowIfDisposed();
        using var coordination = AcquireByteLock(CoordinationLockOffset, Timeout.Infinite, default);
        var prior = ReadState();
        var staged = ReadStagedState();
        if (prior.Sequence != expectedPublishedSequence ||
            staged.Sequence != stagedSequence ||
            staged.BasePublishedSequence != expectedPublishedSequence)
        {
            published = prior;
            return false;
        }

        published = PublishLocked(prior, staged.Generation, staged.Salt1, staged.Salt2,
            staged.CommittedFrame, staged.DatabasePages, frames);
        ClearStagedHeaders();
        return true;
    }

    public bool TryPromoteLatestStaged(out WalIndexState published)
    {
        ThrowIfDisposed();
        using var coordination = AcquireByteLock(CoordinationLockOffset, Timeout.Infinite, default);
        var prior = ReadState();
        var staged = ReadStagedState();
        if (staged.IsEmpty || staged.BasePublishedSequence != prior.Sequence)
        {
            published = prior;
            return false;
        }

        uint retainedFirst = staged.CommittedFrame >= FrameMapCapacity
            ? staged.CommittedFrame - FrameMapCapacity + 1
            : 1;
        bool extendsPublishedMap = prior.Generation == staged.Generation &&
            prior.Salt1 == staged.Salt1 && prior.Salt2 == staged.Salt2 &&
            prior.CommittedFrame < staged.CommittedFrame &&
            prior.FirstMappedFrame != 0 && prior.MappedFrameCount != 0 &&
            staged.FirstMappedFrame != 0 &&
            staged.FirstMappedFrame <= prior.CommittedFrame + 1;
        uint firstMappedFrame = staged.FirstMappedFrame;
        if (extendsPublishedMap)
            firstMappedFrame = Math.Max(retainedFirst, prior.FirstMappedFrame);
        uint mappedCount = firstMappedFrame == 0
            ? 0
            : staged.CommittedFrame - firstMappedFrame + 1;
        published = new WalIndexState(prior.Sequence + 1, staged.Generation,
            staged.Salt1, staged.Salt2, staged.CommittedFrame, staged.DatabasePages,
            firstMappedFrame, mappedCount);
        long offset = (published.Sequence & 1) == 0 ? 0 : HeaderSize;
        Span<byte> header = stackalloc byte[HeaderSize];
        EncodeHeader(header, published);
        RandomAccess.Write(_stream.SafeFileHandle, header, offset);
        ClearStagedHeaders();
        return true;
    }

    public void ClearStaged(ulong stagedSequence)
    {
        ThrowIfDisposed();
        using var coordination = AcquireByteLock(CoordinationLockOffset, Timeout.Infinite, default);
        if (ReadStagedState().Sequence == stagedSequence)
            ClearStagedHeaders();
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
        out WalIndexState published,
        IReadOnlyList<(uint FrameNo, uint Pgno)>? frames = null)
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
            committedFrame, databasePages, frames);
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
            uint retainedFirst = committedFrame >= FrameMapCapacity
                ? committedFrame - FrameMapCapacity + 1
                : 1;
            bool extendsPrior = prior.Generation == generation &&
                prior.Salt1 == salt1 && prior.Salt2 == salt2 &&
                committedFrame >= prior.CommittedFrame &&
                (prior.CommittedFrame == 0 ||
                 (prior.FirstMappedFrame != 0 && prior.MappedFrameCount != 0));
            firstMappedFrame = extendsPrior && prior.CommittedFrame != 0
                ? Math.Max(retainedFirst, prior.FirstMappedFrame)
                : retainedFirst;
            mappedFrameCount = committedFrame - firstMappedFrame + 1;
            uint writeFirst = extendsPrior
                ? Math.Max(firstMappedFrame, prior.CommittedFrame + 1)
                : firstMappedFrame;
            Span<byte> entry = stackalloc byte[FrameMapEntrySize];
            int source = frames.Count - 1;
            for (uint frameNo = committedFrame; frameNo >= writeFirst; frameNo--)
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
                if (frameNo == writeFirst) break;
                source--;
            }
        }
        var next = new WalIndexState(prior.Sequence + 1, generation, salt1, salt2,
            committedFrame, databasePages, firstMappedFrame, mappedFrameCount);
        long offset = (next.Sequence & 1) == 0 ? 0 : HeaderSize;
        Span<byte> header = stackalloc byte[HeaderSize];
        EncodeHeader(header, next);
        RandomAccess.Write(_stream.SafeFileHandle, header, offset);
        // The shared index is coordination/cache state, not the durable source
        // of truth. FULL commits synchronize the WAL before publication and a
        // missing or torn index is rebuilt from that WAL during recovery. An
        // fsync here serialized every commit (including NORMAL/OFF) and doubled
        // the durability barrier without improving recoverability.
        return next;
    }

    private uint WriteStagedFrameMap(WalIndexState published,
        WalStagedState prior, bool extendsBatch, uint committedFrame,
        IReadOnlyList<(uint FrameNo, uint Pgno)> frames)
    {
        if (committedFrame == 0 || frames.Count == 0) return 0;
        uint retainedFirst = committedFrame >= FrameMapCapacity
            ? committedFrame - FrameMapCapacity + 1
            : 1;
        uint firstMappedFrame;
        uint writeFirst;
        if (extendsBatch)
        {
            if (prior.FirstMappedFrame == 0) return 0;
            firstMappedFrame = Math.Max(retainedFirst, prior.FirstMappedFrame);
            writeFirst = Math.Max(firstMappedFrame, prior.CommittedFrame + 1);
        }
        else
        {
            // Published entries are already present in the shared ring. A
            // staged snapshot only needs the transaction frames that follow
            // its published base, not a rewrite of the full WAL history.
            firstMappedFrame = Math.Max(retainedFirst, published.CommittedFrame + 1);
            writeFirst = firstMappedFrame;
        }

        if (writeFirst > committedFrame) return firstMappedFrame;
        Span<byte> entry = stackalloc byte[FrameMapEntrySize];
        int source = frames.Count - 1;
        for (uint frameNo = committedFrame; frameNo >= writeFirst; frameNo--)
        {
            while (source >= 0 && frames[source].FrameNo > frameNo) source--;
            if (source < 0 || frames[source].FrameNo != frameNo)
                return 0;
            BinaryPrimitives.WriteUInt32LittleEndian(entry, frameNo);
            BinaryPrimitives.WriteUInt32LittleEndian(entry[4..], frames[source].Pgno);
            long mapOffset = FrameMapBaseOffset +
                (frameNo % FrameMapCapacity) * FrameMapEntrySize;
            RandomAccess.Write(_stream.SafeFileHandle, entry, mapOffset);
            if (frameNo == writeFirst) break;
            source--;
        }
        return firstMappedFrame;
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

    public bool TryReadStagedFrameMap(WalStagedState snapshot, uint afterFrame,
        List<WalFrameMapEntry> destination)
    {
        ThrowIfDisposed();
        destination.Clear();
        if (snapshot.CommittedFrame <= afterFrame) return true;
        uint first = afterFrame + 1;
        if (snapshot.FirstMappedFrame == 0 || first < snapshot.FirstMappedFrame)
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

        var confirmed = ReadStagedState();
        if (confirmed.Sequence != snapshot.Sequence ||
            confirmed.BasePublishedSequence != snapshot.BasePublishedSequence)
        {
            destination.Clear();
            return false;
        }
        return true;
    }

    public IDisposable AcquireWriter(int timeoutMilliseconds, CancellationToken cancellationToken)
        => AcquireByteLock(WriterLockOffset, timeoutMilliseconds, cancellationToken);

    public WalProcessRegistration RegisterProcess()
    {
        ThrowIfDisposed();
        int ownerPid = Environment.ProcessId;
        for (int index = 0; index < ProcessSlotCount; index++)
        {
            long offset = ProcessBaseOffset + index * ProcessSlotSize;
            ref int owner = ref Unsafe.AsRef<int>(_mappedBase + offset);
            int observedOwner = Volatile.Read(ref owner);
            if (observedOwner != 0 && IsProcessAlive(observedOwner))
                continue;
            if (Interlocked.CompareExchange(ref owner, ownerPid, observedOwner) != observedOwner)
                continue;

            uint token = unchecked((uint)Random.Shared.Next(1, int.MaxValue));
            Volatile.Write(ref Unsafe.AsRef<uint>(_mappedBase + offset + 4), token);
            return new WalProcessRegistration(this, index, token);
        }
        throw new SatsaviException("no shared WAL process slots are available", ResultCode.Busy);
    }

    public WalReaderRegistration RegisterReader(WalReaderSnapshot snapshot, int timeoutMilliseconds,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        int ownerPid = Environment.ProcessId;
        for (int index = 0; index < ReaderSlotCount; index++)
        {
            long offset = ReaderBaseOffset + index * ReaderSlotSize;
            ref int owner = ref Unsafe.AsRef<int>(_mappedBase + offset);
            int observedOwner = Volatile.Read(ref owner);
            if (observedOwner != 0 && IsProcessAlive(observedOwner))
                continue;
            if (Interlocked.CompareExchange(ref owner, ownerPid, observedOwner) != observedOwner)
                continue;

            Span<byte> slot = new(_mappedBase + offset, ReaderSlotSize);
            slot[4..].Clear();
            BinaryPrimitives.WriteUInt32LittleEndian(slot[4..], snapshot.Generation);
            BinaryPrimitives.WriteUInt32LittleEndian(slot[8..], snapshot.MaximumFrame);
            ulong token = unchecked((ulong)Random.Shared.NextInt64(long.MaxValue)) + 1;
            BinaryPrimitives.WriteUInt64LittleEndian(slot[16..], token);
            uint checksum = Checksum(slot[..24]);
            Volatile.Write(ref Unsafe.AsRef<uint>(_mappedBase + offset + 24), checksum);
            return new WalReaderRegistration(this, index, token);
        }
        throw new SatsaviException("no shared WAL reader slots are available", ResultCode.Busy);
    }

    public uint OldestReaderFrame(uint generation, uint fallback)
        => TryGetOldestReaderFrame(generation, out uint oldest) ? oldest : fallback;

    public bool HasLiveForeignProcess()
    {
        ThrowIfDisposed();
        int currentProcess = Environment.ProcessId;
        for (int index = 0; index < ProcessSlotCount; index++)
        {
            long offset = ProcessBaseOffset + index * ProcessSlotSize;
            int owner = Volatile.Read(ref Unsafe.AsRef<int>(_mappedBase + offset));
            if (owner != 0 && owner != currentProcess && IsProcessAlive(owner))
                return true;
        }
        return false;
    }

    internal void ReleaseProcess(int index, uint token)
    {
        long offset = ProcessBaseOffset + index * ProcessSlotSize;
        if (Volatile.Read(ref Unsafe.AsRef<uint>(_mappedBase + offset + 4)) != token)
            return;
        Volatile.Write(ref Unsafe.AsRef<uint>(_mappedBase + offset + 4), 0);
        Volatile.Write(ref Unsafe.AsRef<int>(_mappedBase + offset), 0);
    }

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
            if (BinaryPrimitives.ReadInt32LittleEndian(slot) == 0)
                continue;
            if (BinaryPrimitives.ReadUInt32LittleEndian(slot[24..]) != Checksum(slot[..24]))
            {
                // A reader is between claiming and publishing its slot (or is
                // releasing it). Conservatively prevent WAL reset this pass.
                oldest = 0;
                found = true;
                continue;
            }
            if (BinaryPrimitives.ReadUInt32LittleEndian(slot[4..]) != generation)
                continue;
            oldest = Math.Min(oldest, BinaryPrimitives.ReadUInt32LittleEndian(slot[8..]));
            found = true;
        }
        if (!found) oldest = 0;
        return found;
    }

    internal void ReleaseReader(int index, ulong token)
    {
        long offset = ReaderBaseOffset + index * ReaderSlotSize;
        Span<byte> slot = new(_mappedBase + offset, ReaderSlotSize);
        if (Volatile.Read(ref Unsafe.AsRef<int>(_mappedBase + offset)) == 0 ||
            BinaryPrimitives.ReadUInt64LittleEndian(slot[16..]) != token)
            return;
        slot[4..].Clear();
        Volatile.Write(ref Unsafe.AsRef<int>(_mappedBase + offset), 0);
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
        new ReadOnlySpan<byte>(_mappedBase + offset, HeaderSize).CopyTo(buffer);
        if (BinaryPrimitives.ReadUInt64LittleEndian(buffer) != Magic ||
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

    private bool ReadStagedHeader(long offset, Span<byte> buffer, out WalStagedState state)
    {
        state = default;
        new ReadOnlySpan<byte>(_mappedBase + offset, StagedHeaderSize).CopyTo(buffer);
        if (BinaryPrimitives.ReadUInt64LittleEndian(buffer) != StagedMagic ||
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[8..]) != StagedVersion ||
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[68..]) != Checksum(buffer[..68]))
            return false;
        state = new WalStagedState(
            BinaryPrimitives.ReadUInt64LittleEndian(buffer[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buffer[24..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[32..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[36..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[40..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[44..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[48..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[52..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[56..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buffer[60..]));
        return true;
    }

    private void WriteStagedHeader(WalStagedState state)
    {
        long offset = StagedHeaderBaseOffset +
            ((state.Sequence & 1) == 0 ? 0 : StagedHeaderSize);
        Span<byte> header = stackalloc byte[StagedHeaderSize];
        header.Clear();
        BinaryPrimitives.WriteUInt64LittleEndian(header, StagedMagic);
        BinaryPrimitives.WriteUInt32LittleEndian(header[8..], StagedVersion);
        BinaryPrimitives.WriteUInt64LittleEndian(header[16..], state.Sequence);
        BinaryPrimitives.WriteUInt64LittleEndian(header[24..], state.BasePublishedSequence);
        BinaryPrimitives.WriteUInt32LittleEndian(header[32..], state.Generation);
        BinaryPrimitives.WriteUInt32LittleEndian(header[36..], state.Salt1);
        BinaryPrimitives.WriteUInt32LittleEndian(header[40..], state.Salt2);
        BinaryPrimitives.WriteUInt32LittleEndian(header[44..], state.CommittedFrame);
        BinaryPrimitives.WriteUInt32LittleEndian(header[48..], state.DatabasePages);
        BinaryPrimitives.WriteUInt32LittleEndian(header[52..], state.FirstMappedFrame);
        BinaryPrimitives.WriteUInt32LittleEndian(header[56..], state.OwnerProcessId);
        BinaryPrimitives.WriteUInt32LittleEndian(header[60..], state.CommitCount);
        BinaryPrimitives.WriteUInt32LittleEndian(header[68..], Checksum(header[..68]));
        RandomAccess.Write(_stream.SafeFileHandle, header, offset);
    }

    private void ClearStagedHeaders()
    {
        Span<byte> cleared = stackalloc byte[StagedHeaderSize * HeaderCopies];
        cleared.Clear();
        RandomAccess.Write(_stream.SafeFileHandle, cleared, StagedHeaderBaseOffset);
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
        if (_mappedBase != null)
        {
            _view.SafeMemoryMappedViewHandle.ReleasePointer();
            _mappedBase = null;
        }
        _view.Dispose();
        _mapping.Dispose();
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

}

internal struct WalReaderRegistration : IDisposable
{
    private WalIndexFile? _owner;
    private readonly int _index;
    private readonly ulong _token;

    internal WalReaderRegistration(WalIndexFile owner, int index, ulong token)
    {
        _owner = owner;
        _index = index;
        _token = token;
    }

    public void Dispose()
    {
        var owner = _owner;
        if (owner == null) return;
        _owner = null;
        owner.ReleaseReader(_index, _token);
    }
}

internal struct WalProcessRegistration : IDisposable
{
    private WalIndexFile? _owner;
    private readonly int _index;
    private readonly uint _token;

    internal WalProcessRegistration(WalIndexFile owner, int index, uint token)
    {
        _owner = owner;
        _index = index;
        _token = token;
    }

    public void Dispose()
    {
        var owner = Interlocked.Exchange(ref _owner, null);
        owner?.ReleaseProcess(_index, _token);
    }
}
