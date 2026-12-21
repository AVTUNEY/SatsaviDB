using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Threading;
using SatsaviDB.IO;

namespace SatsaviDB.Storage;

internal sealed class Wal
{

    private const int WalHeaderSize = 32;
    private const int FrameHeaderSize = 24;

    private const uint WalMagicBE = 0x377f0683;

    private IVirtualFileSystem? _vfs;
    private IVirtualFile? _fd;
    private WalIndexFile? _sharedIndex;
    private string _walPath = "";
    private int _pageSize;
    private uint _nFrames;
    private uint _dbSize;
    private uint _salt1, _salt2;
    private uint _generation;
    private ulong _snapshotSequence;
    private readonly Dictionary<uint, uint> _index = new();
    private readonly Dictionary<uint, uint> _checkpointPageFrames = new();
    private readonly List<(uint Pgno, uint FrameNo)> _checkpointPages = new();
    private readonly ReaderWriterLockSlim _indexLock = new();

    private readonly List<(uint FrameNo, uint Pgno)> _frames = new();
    private readonly List<WalFrameMapEntry> _frameMapChanges = new();
    private readonly List<uint> _changedPages = new();
    private bool _lastRefreshWasIncremental;

    private uint _savedNFrames;
    private ulong _stagedSequence;
    private long _frameWriteTicks;
    private long _syncTicks;
    private long _stageTicks;
    private long _publishTicks;
    private long _snapshotRefreshTicks;
    private long _writeLockTicks;
    private long _bytesAppended;
    private byte[]? _frameWriteBuffer;
    private byte[]? _batchWriteBuffer;

    public ResultCode Open(IVirtualFileSystem vfs, string walPath, int pageSize,
        StorageConnectionProbe? connectionProbe = null)
    {
        _connectionProbe = connectionProbe;
        bool ownsWriterRole = connectionProbe?.HoldsWriterRole == true;
        _vfs = vfs;
        _walPath = walPath;
        _pageSize = pageSize;
        string databasePath = walPath.EndsWith("-wal", StringComparison.Ordinal)
            ? walPath[..^4]
            : walPath;
        _sharedIndex = new WalIndexFile(databasePath);

        var flags = OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.Wal;
        var rc = vfs.Open(walPath, flags, out _fd, out _);
        if (rc != ResultCode.OK) return rc;

        for (int attempt = 0; ; attempt++)
        {
            var published = _sharedIndex.ReadState();
            if (ScanWal() && IndexDescribesScannedWal(published))
            {
                if (TryAdoptPublishedState(published, ownsWriterRole))
                    return RefreshSnapshot();
            }
            else
            {
                rc = TryInitializeIndex(ownsWriterRole, out bool initialized);
                if (rc != ResultCode.OK) return rc;
                if (initialized) return RefreshSnapshot();
            }
            if (attempt == MaxOpenReconciliationAttempts) return ResultCode.Busy;
            Thread.Sleep(1);
        }
    }

    private const int MaxOpenReconciliationAttempts = 1000;
    private StorageConnectionProbe? _connectionProbe;

    private bool ScanWal()
    {
        Span<byte> header = stackalloc byte[WalHeaderSize];
        if (_fd!.Read(header, WalHeaderSize, 0) == ResultCode.OK && RecoverFromExistingWal(header))
            return true;
        _index.Clear();
        _frames.Clear();
        _nFrames = 0;
        _dbSize = 0;
        return false;
    }

    private bool IndexDescribesScannedWal(WalIndexState published)
        => published.Sequence != 0 &&
            published.Salt1 == _salt1 && published.Salt2 == _salt2 &&
            published.CommittedFrame <= _nFrames;

    private bool TryAdoptPublishedState(WalIndexState published, bool ownsWriterRole)
    {
        if (published.CommittedFrame < _nFrames)
        {
            using var writer = TryAcquireReconciliationWriter(ownsWriterRole);
            if (writer == null)
                TrimSnapshotTo(published.CommittedFrame);
            else if (!TryPublishUnpublishedTail(ref published))
                return false;
        }
        SetSnapshotBaseline(published);
        return true;
    }

    private bool TryPublishUnpublishedTail(ref WalIndexState published)
    {
        var current = _sharedIndex!.ReadState();
        if (current.Sequence != published.Sequence)
            return false;
        if (_sharedIndex.HasLiveStagedCommit(_connectionProbe?.ProcessCommitInFlight == true))
        {
            TrimSnapshotTo(published.CommittedFrame);
            return true;
        }
        if (!ScanWal() || !IndexDescribesScannedWal(current))
            return false;
        if (current.CommittedFrame == _nFrames)
            return true;
        if (!_sharedIndex.TryPublish(current.Sequence, current.Generation, _salt1, _salt2,
            _nFrames, _dbSize, out var recoveredState, _frames))
            return false;
        published = recoveredState;
        return true;
    }

    private ResultCode TryInitializeIndex(bool ownsWriterRole, out bool initialized)
    {
        initialized = false;
        using var writer = TryAcquireReconciliationWriter(ownsWriterRole);
        if (writer == null) return ResultCode.OK;

        var published = _sharedIndex!.ReadState();
        bool validWal = ScanWal();
        if (validWal && IndexDescribesScannedWal(published))
        {
            initialized = TryAdoptPublishedState(published, ownsWriterRole: true);
            return ResultCode.OK;
        }
        if (!validWal)
        {
            var rc = WriteWalHeader();
            if (rc != ResultCode.OK) return rc;
        }

        _generation = published.Generation + 1;
        if (!_sharedIndex.TryPublish(published.Sequence, _generation, _salt1, _salt2,
            _nFrames, _dbSize, out var initializedState, _frames))
            return ResultCode.OK;
        SetSnapshotBaseline(initializedState);
        initialized = true;
        return ResultCode.OK;
    }

    private void SetSnapshotBaseline(WalIndexState published)
    {
        _snapshotSequence = published.Sequence;
        _generation = published.Generation;
    }

    private IDisposable? TryAcquireReconciliationWriter(bool ownsWriterRole)
    {
        if (ownsWriterRole) return OwnedWriterRole.Instance;
        try
        {
            return _sharedIndex!.AcquireWriter(0, default);
        }
        catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy)
        {
            return null;
        }
    }

    private sealed class OwnedWriterRole : IDisposable
    {
        internal static readonly OwnedWriterRole Instance = new();
        public void Dispose() { }
    }

    public ResultCode Close()
    {
        _indexLock.Dispose();
        _sharedIndex?.Dispose();
        _sharedIndex = null;
        _fd?.Dispose();
        _fd = null;
        _frameWriteBuffer = null;
        if (_batchWriteBuffer != null)
        {
            ArrayPool<byte>.Shared.Return(_batchWriteBuffer);
            _batchWriteBuffer = null;
        }
        return ResultCode.OK;
    }

    public ResultCode Sync(SyncFlags flags)
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return _fd?.Sync(flags) ?? ResultCode.OK; }
        finally
        {
            Interlocked.Add(ref _syncTicks,
                System.Diagnostics.Stopwatch.GetTimestamp() - started);
        }
    }

    public ResultCode PublishCommit()
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (_sharedIndex == null) return ResultCode.OK;
            if (!_sharedIndex.TryPublish(_snapshotSequence, _generation, _salt1, _salt2,
                _nFrames, _dbSize, out var published, _frames))
                return ResultCode.Busy;
            _snapshotSequence = published.Sequence;
            return ResultCode.OK;
        }
        finally { RecordTicks(ref _publishTicks, started); }
    }

    public ResultCode StageCommit()
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (_sharedIndex == null) return ResultCode.OK;
            if (!_sharedIndex.TryStage(_snapshotSequence, _generation, _salt1, _salt2,
                _nFrames, _dbSize, out var staged, _frames))
                return ResultCode.Busy;
            _stagedSequence = staged.Sequence;
            return ResultCode.OK;
        }
        finally { RecordTicks(ref _stageTicks, started); }
    }

    public ResultCode PromoteStagedCommit()
    {
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (_sharedIndex == null || _stagedSequence == 0) return ResultCode.OK;
            if (!_sharedIndex.TryPromoteStaged(_snapshotSequence, _stagedSequence,
                out var published, _frames))
                return ResultCode.Busy;
            _snapshotSequence = published.Sequence;
            _stagedSequence = 0;
            return ResultCode.OK;
        }
        finally { RecordTicks(ref _publishTicks, started); }
    }

    public void AbandonStagedCommit()
    {
        if (_stagedSequence == 0) return;
        _sharedIndex?.ClearStaged(_stagedSequence);
        _stagedSequence = 0;
    }

    internal uint StagedCommitFrame => _nFrames;
    internal bool HasLiveForeignProcess => _sharedIndex?.HasLiveForeignProcess() == true;

    internal ResultCode SynchronizeAndPromoteOwn(SyncFlags flags)
    {
        var rc = Sync(flags);
        if (rc != ResultCode.OK)
        {
            AbandonStagedCommit();
            return rc;
        }
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalSync);
        return PromoteStagedCommit();
    }

    internal ResultCode RefreshStagedWriterSnapshot()
    {
        var rc = RefreshSnapshot();
        if (rc != ResultCode.OK || _sharedIndex == null) return rc;
        var staged = _sharedIndex.ReadStagedState();
        if (staged.IsEmpty || staged.BasePublishedSequence != _snapshotSequence)
            return ResultCode.OK;
        if (staged.Generation != _generation || staged.Salt1 != _salt1 ||
            staged.Salt2 != _salt2 || staged.CommittedFrame < _nFrames ||
            !_sharedIndex.TryReadStagedFrameMap(staged, _nFrames, _frameMapChanges))
            return ResultCode.Busy;

        _indexLock.EnterWriteLock();
        try
        {
            _changedPages.Clear();
            foreach (var change in _frameMapChanges)
            {
                _frames.Add((change.FrameNo, change.PageNo));
                _index[change.PageNo] = change.FrameNo;
                _changedPages.Add(change.PageNo);
            }
            _nFrames = staged.CommittedFrame;
            _dbSize = staged.DatabasePages;
            _lastRefreshWasIncremental = true;
            return ResultCode.OK;
        }
        finally
        {
            _indexLock.ExitWriteLock();
        }
    }

    internal ResultCode SynchronizeAndPromoteLatest(SyncFlags flags, uint requiredFrame)
    {
        var rc = Sync(flags);
        if (rc != ResultCode.OK)
        {
            DiscardStagedBatch();
            return rc;
        }
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalSync);
        long publishStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            if (_sharedIndex == null) return ResultCode.OK;
            if (_sharedIndex.TryPromoteLatestStaged(out var promoted))
                return promoted.CommittedFrame >= requiredFrame ? ResultCode.OK : ResultCode.Busy;
            var published = _sharedIndex.ReadState();
            return published.Generation == _generation && published.Salt1 == _salt1 &&
                published.Salt2 == _salt2 && published.CommittedFrame >= requiredFrame
                ? ResultCode.OK
                : ResultCode.Busy;
        }
        finally { RecordTicks(ref _publishTicks, publishStarted); }
    }

    internal bool PublishedCovers(uint frame)
    {
        if (_sharedIndex == null) return true;
        var published = _sharedIndex.ReadState();
        return published.Generation == _generation && published.Salt1 == _salt1 &&
            published.Salt2 == _salt2 && published.CommittedFrame >= frame;
    }

    internal bool TryGetPendingStagedFrame(out uint frame)
    {
        frame = 0;
        if (_sharedIndex == null) return false;
        var staged = _sharedIndex.ReadStagedState();
        if (staged.IsEmpty ||
            staged.OwnerProcessId != unchecked((uint)Environment.ProcessId) ||
            staged.BasePublishedSequence != _sharedIndex.ReadState().Sequence)
            return false;
        frame = staged.CommittedFrame;
        return true;
    }

    internal ResultCode PromotePendingStagedBatch()
    {
        if (_sharedIndex == null || !TryGetPendingStagedFrame(out _))
            return ResultCode.OK;
        var rc = Sync(SyncFlags.Full);
        if (rc != ResultCode.OK) return rc;
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalSync);
        _sharedIndex.TryPromoteLatestStaged(out _);
        return ResultCode.OK;
    }

    internal ResultCode ObservePromotedBatch(
        uint requiredFrame,
        out bool includesLaterFrames)
    {
        includesLaterFrames = false;
        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            var published = _sharedIndex?.ReadState() ?? WalIndexState.Empty;
            if (published.Generation != _generation || published.Salt1 != _salt1 ||
                published.Salt2 != _salt2 || published.CommittedFrame < requiredFrame)
                return ResultCode.Busy;
            includesLaterFrames = published.CommittedFrame > requiredFrame;

            _stagedSequence = 0;
            return RefreshSnapshot();
        }
        finally { RecordTicks(ref _snapshotRefreshTicks, started); }
    }

    internal void ForgetUnpublishedCommit()
    {
        AbandonStagedCommit();
        var published = _sharedIndex?.ReadState() ?? WalIndexState.Empty;
        if (published.Generation == _generation && published.Salt1 == _salt1 &&
            published.Salt2 == _salt2 && published.CommittedFrame <= _nFrames)
        {
            TrimSnapshotTo(published.CommittedFrame);
            _snapshotSequence = published.Sequence;
            return;
        }
        _snapshotSequence = 0;
    }

    private void DiscardStagedBatch()
    {
        if (_sharedIndex == null) return;
        var staged = _sharedIndex.ReadStagedState();
        if (!staged.IsEmpty) _sharedIndex.ClearStaged(staged.Sequence);
        var published = _sharedIndex.ReadState();
        TrimSnapshotTo(published.CommittedFrame);
        _fd?.Truncate(FrameOffset(published.CommittedFrame + 1));
        _snapshotSequence = published.Sequence;
        _stagedSequence = 0;
    }

    public WalReaderRegistration? RegisterReaderSnapshot(int timeoutMilliseconds)
        => _sharedIndex?.RegisterReader(
            new WalReaderSnapshot(_generation, _nFrames), timeoutMilliseconds, default);

    internal bool IsResetInProgress => _sharedIndex?.IsResetInProgress() == true;

    internal bool PublishedStateMovedPastSnapshot()
    {
        if (_sharedIndex == null) return false;
        var published = _sharedIndex.ReadState();
        return published.Generation != _generation ||
            published.Salt1 != _salt1 ||
            published.Salt2 != _salt2 ||
            published.CommittedFrame > _nFrames;
    }

    public uint OldestReaderFrame()
        => _sharedIndex?.OldestReaderFrame(_generation, _nFrames) ?? _nFrames;

    public bool TryGetOldestReaderFrame(out uint frame)
    {
        if (_sharedIndex == null) { frame = 0; return false; }
        return _sharedIndex.TryGetOldestReaderFrame(_generation, out frame);
    }

    public uint DbSize => _dbSize;
    internal ulong SnapshotSequence => _snapshotSequence;
    internal ulong PublishedSequence => _sharedIndex?.ReadState().Sequence ?? 0;
    public long SnapshotVersion
        => unchecked(((long)(_salt1 ^ ((_salt2 << 13) | (_salt2 >> 19))) << 32) | _nFrames);
    public long FileSize
    {
        get
        {
            if (_fd?.FileSize(out long size) == ResultCode.OK) return size;
            return 0;
        }
    }

    public ResultCode RefreshSnapshot()
    {
        if (_fd == null) return ResultCode.IoErr;

        var published = _sharedIndex?.ReadState() ?? WalIndexState.Empty;
        if (published.Sequence == _snapshotSequence)
            return ResultCode.OK;

        _indexLock.EnterWriteLock();
        try
        {
            _changedPages.Clear();
            _lastRefreshWasIncremental = false;
            published = _sharedIndex?.ReadState() ?? WalIndexState.Empty;
            if (published.Sequence == _snapshotSequence)
                return ResultCode.OK;

            if (published.Generation == _generation &&
                published.Salt1 == _salt1 && published.Salt2 == _salt2 &&
                published.CommittedFrame >= _nFrames && _sharedIndex != null &&
                _sharedIndex.TryReadFrameMap(published, _nFrames, _frameMapChanges))
            {
                foreach (var change in _frameMapChanges)
                {
                    _frames.Add((change.FrameNo, change.PageNo));
                    _index[change.PageNo] = change.FrameNo;
                    _changedPages.Add(change.PageNo);
                }
                _nFrames = published.CommittedFrame;
                _dbSize = published.DatabasePages;
                _snapshotSequence = published.Sequence;
                _generation = published.Generation;
                _lastRefreshWasIncremental = true;
                return ResultCode.OK;
            }

            Span<byte> header = stackalloc byte[WalHeaderSize];
            if (_fd.Read(header, WalHeaderSize, 0) != ResultCode.OK)
                return ResultCode.OK;
            if (!RecoverFromExistingWal(header)) return ResultCode.Corrupt;
            if (published.Salt1 == _salt1 && published.Salt2 == _salt2 &&
                published.CommittedFrame < _nFrames)
                TrimSnapshotTo(published.CommittedFrame);
            _snapshotSequence = published.Sequence;
            _generation = published.Generation;
            return ResultCode.OK;
        }
        finally
        {
            _indexLock.ExitWriteLock();
        }
    }

    internal bool TryGetIncrementalChangedPages(out IReadOnlyList<uint> pages)
    {
        pages = _changedPages;
        return _lastRefreshWasIncremental;
    }

    public ResultCode Read(uint pgno, Span<byte> buf, out bool hit)
    {
        hit = false;
        _indexLock.EnterReadLock();
        try
        {
            if (!_index.TryGetValue(pgno, out uint frameNo)) return ResultCode.OK;

            long offset = FrameOffset(frameNo);
            var rc = _fd!.Read(buf, _pageSize, offset + FrameHeaderSize);
            if (rc != ResultCode.OK) return rc;

            hit = true;
            return ResultCode.OK;
        }
        finally
        {
            _indexLock.ExitReadLock();
        }
    }

    public ResultCode Write(uint pgno, ReadOnlySpan<byte> data, uint commitDbSize)
    {
        if (_fd == null) return ResultCode.IoErr;

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        _indexLock.EnterWriteLock();
        long lockHeldStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            _nFrames++;
            uint frameNo = _nFrames;
            long offset = FrameOffset(frameNo);

            _frameWriteBuffer ??= GC.AllocateUninitializedArray<byte>(
                FrameHeaderSize + _pageSize);
            Span<byte> frame = _frameWriteBuffer.AsSpan(
                0, FrameHeaderSize + _pageSize);
            Span<byte> hdr = frame[..FrameHeaderSize];
            BinaryPrimitives.WriteUInt32BigEndian(hdr, pgno);
            BinaryPrimitives.WriteUInt32BigEndian(hdr[4..], commitDbSize);
            BinaryPrimitives.WriteUInt32BigEndian(hdr[8..], _salt1);
            BinaryPrimitives.WriteUInt32BigEndian(hdr[12..], _salt2);

            (uint c1, uint c2) = WalChecksum(hdr[..8], data, _salt1, _salt2);
            BinaryPrimitives.WriteUInt32BigEndian(hdr[16..], c1);
            BinaryPrimitives.WriteUInt32BigEndian(hdr[20..], c2);

            ResultCode rc;
            if (PagerCrashInjection.IsConfigured)
            {
                rc = _fd.Write(hdr, FrameHeaderSize, offset);
                if (rc != ResultCode.OK) { _nFrames--; return rc; }
                Interlocked.Add(ref _bytesAppended, FrameHeaderSize);
                PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalFrameHeaderWrite);
                rc = _fd.Write(data, _pageSize, offset + FrameHeaderSize);
                if (rc != ResultCode.OK) { _nFrames--; return rc; }
                Interlocked.Add(ref _bytesAppended, _pageSize);
                PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalFrameDataWrite);
            }
            else
            {
                data.CopyTo(frame[FrameHeaderSize..]);
                rc = _fd.Write(frame, frame.Length, offset);
                if (rc != ResultCode.OK) { _nFrames--; return rc; }
                Interlocked.Add(ref _bytesAppended, frame.Length);
            }

            _index[pgno] = frameNo;
            _frames.Add((frameNo, pgno));
            if (commitDbSize != 0)
                _dbSize = commitDbSize;
            return ResultCode.OK;
        }
        finally
        {
            _indexLock.ExitWriteLock();
            RecordTicks(ref _writeLockTicks, lockHeldStarted);
            RecordTicks(ref _frameWriteTicks, started);
        }
    }

    internal ResultCode WriteBatch(PgHdr? dirty, PgHdr lastToWrite,
        uint commitDbSize)
    {
        if (_fd == null) return ResultCode.IoErr;

        if (PagerCrashInjection.IsConfigured)
        {
            for (var pg = dirty; pg != null; pg = pg.DirtyNext)
            {
                if ((pg.Flags & PageFlags.DontWrite) != 0) continue;
                uint size = ReferenceEquals(pg, lastToWrite) ? commitDbSize : 0;
                var rc = Write(pg.Pgno, pg.Data.AsSpan(0, _pageSize), size);
                if (rc != ResultCode.OK) return rc;
            }
            return ResultCode.OK;
        }

        int pageCount = 0;
        for (var pg = dirty; pg != null; pg = pg.DirtyNext)
            if ((pg.Flags & PageFlags.DontWrite) == 0)
                pageCount++;
        if (pageCount == 0) return ResultCode.OK;

        int frameSize = checked(FrameHeaderSize + _pageSize);
        int writeSize;
        try { writeSize = checked(pageCount * frameSize); }
        catch (OverflowException) { return ResultCode.TooBig; }

        if (_batchWriteBuffer == null || _batchWriteBuffer.Length < writeSize)
        {
            if (_batchWriteBuffer != null)
                ArrayPool<byte>.Shared.Return(_batchWriteBuffer);
            _batchWriteBuffer = ArrayPool<byte>.Shared.Rent(writeSize);
        }

        long started = System.Diagnostics.Stopwatch.GetTimestamp();
        _indexLock.EnterWriteLock();
        long lockHeldStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            uint firstFrame = _nFrames + 1;
            int offset = 0;
            uint frameNo = firstFrame;
            for (var pg = dirty; pg != null; pg = pg.DirtyNext)
            {
                if ((pg.Flags & PageFlags.DontWrite) != 0) continue;

                Span<byte> frame = _batchWriteBuffer.AsSpan(offset, frameSize);
                Span<byte> header = frame[..FrameHeaderSize];
                uint size = ReferenceEquals(pg, lastToWrite) ? commitDbSize : 0;
                BinaryPrimitives.WriteUInt32BigEndian(header, pg.Pgno);
                BinaryPrimitives.WriteUInt32BigEndian(header[4..], size);
                BinaryPrimitives.WriteUInt32BigEndian(header[8..], _salt1);
                BinaryPrimitives.WriteUInt32BigEndian(header[12..], _salt2);
                ReadOnlySpan<byte> data = pg.Data.AsSpan(0, _pageSize);
                (uint c1, uint c2) = WalChecksum(header[..8], data, _salt1, _salt2);
                BinaryPrimitives.WriteUInt32BigEndian(header[16..], c1);
                BinaryPrimitives.WriteUInt32BigEndian(header[20..], c2);
                data.CopyTo(frame[FrameHeaderSize..]);
                offset += frameSize;
                frameNo++;
            }

            var writeRc = _fd.Write(_batchWriteBuffer.AsSpan(0, writeSize),
                writeSize, FrameOffset(firstFrame));
            if (writeRc != ResultCode.OK) return writeRc;
            Interlocked.Add(ref _bytesAppended, writeSize);

            frameNo = firstFrame;
            for (var pg = dirty; pg != null; pg = pg.DirtyNext)
            {
                if ((pg.Flags & PageFlags.DontWrite) != 0) continue;
                _index[pg.Pgno] = frameNo;
                _frames.Add((frameNo, pg.Pgno));
                frameNo++;
            }
            _nFrames = frameNo - 1;
            _dbSize = commitDbSize;
            return ResultCode.OK;
        }
        finally
        {
            _indexLock.ExitWriteLock();
            RecordTicks(ref _writeLockTicks, lockHeldStarted);
            RecordTicks(ref _frameWriteTicks, started);
        }
    }

    internal (long FrameWriteMicroseconds, long SyncMicroseconds,
        long StageMicroseconds, long PublishMicroseconds,
        long SnapshotRefreshMicroseconds, long WriteLockMicroseconds,
        long BytesAppended) CommitTimingMetrics()
        => (ToMicroseconds(Volatile.Read(ref _frameWriteTicks)),
            ToMicroseconds(Volatile.Read(ref _syncTicks)),
            ToMicroseconds(Volatile.Read(ref _stageTicks)),
            ToMicroseconds(Volatile.Read(ref _publishTicks)),
            ToMicroseconds(Volatile.Read(ref _snapshotRefreshTicks)),
            ToMicroseconds(Volatile.Read(ref _writeLockTicks)),
            Interlocked.Read(ref _bytesAppended));

    private static void RecordTicks(ref long target, long started)
        => Interlocked.Add(ref target,
            System.Diagnostics.Stopwatch.GetTimestamp() - started);

    private static long ToMicroseconds(long ticks)
        => (long)(ticks * 1_000_000d /
            System.Diagnostics.Stopwatch.Frequency);

    public ResultCode SavePoint(out uint walData)
    {
        var refreshRc = RefreshSnapshot();
        if (refreshRc != ResultCode.OK)
        {
            walData = 0;
            return refreshRc;
        }
        walData = _nFrames;
        _savedNFrames = _nFrames;
        return ResultCode.OK;
    }

    public void SavePointUndo(uint walData)
    {
        _indexLock.EnterWriteLock();
        try
        {
            while (_frames.Count > 0 && _frames[^1].FrameNo > walData)
            {
                var (fno, pgno) = _frames[^1];
                _frames.RemoveAt(_frames.Count - 1);

                _index.Remove(pgno);
                for (int i = _frames.Count - 1; i >= 0; i--)
                {
                    if (_frames[i].Pgno == pgno)
                    {
                        _index[pgno] = _frames[i].FrameNo;
                        break;
                    }
                }
            }
            _nFrames = walData;
            _fd?.Truncate(FrameOffset(walData + 1));
            _dbSize = 0;
            Span<byte> hdr = stackalloc byte[FrameHeaderSize];
            foreach (var frame in _frames)
            {
                long offset = FrameOffset(frame.FrameNo);
                if (_fd!.Read(hdr, FrameHeaderSize, offset) != ResultCode.OK)
                    continue;
                uint commitDbSize = BinaryPrimitives.ReadUInt32BigEndian(hdr[4..]);
                if (commitDbSize != 0)
                    _dbSize = commitDbSize;
            }
        }
        finally
        {
            _indexLock.ExitWriteLock();
        }
    }

    private void TrimSnapshotTo(uint frame)
    {
        while (_frames.Count > 0 && _frames[^1].FrameNo > frame)
            _frames.RemoveAt(_frames.Count - 1);
        _index.Clear();
        _dbSize = 0;
        Span<byte> hdr = stackalloc byte[FrameHeaderSize];
        foreach (var item in _frames)
        {
            _index[item.Pgno] = item.FrameNo;
            if (_fd!.Read(hdr, FrameHeaderSize, FrameOffset(item.FrameNo)) == ResultCode.OK)
            {
                uint commitDbSize = BinaryPrimitives.ReadUInt32BigEndian(hdr[4..]);
                if (commitDbSize != 0) _dbSize = commitDbSize;
            }
        }
        _nFrames = frame;
    }

    public int Callback() => (int)_nFrames;

    public ResultCode Checkpoint(IVirtualFile dbFile, int mode, out int nLog, out int nCkpt,
        bool ownsWriterRole = false)
    {
        nLog = nCkpt = 0;
        using var checkpointWriter = TryAcquireReconciliationWriter(ownsWriterRole);
        if (checkpointWriter == null) return ResultCode.Busy;

        var refreshRc = RefreshSnapshot();
        if (refreshRc != ResultCode.OK) return refreshRc;
        if (PublishedSequence != _snapshotSequence) return ResultCode.Busy;
        nLog = (int)_nFrames;
        bool hasStagedCommit =
            _sharedIndex!.HasLiveStagedCommit(_connectionProbe?.ProcessCommitInFlight == true);

        _indexLock.EnterWriteLock();
        long lockHeldStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            bool hasReaders = TryGetOldestReaderFrame(out uint oldestReaderFrame);
            uint safeFrame = hasReaders ? Math.Min(oldestReaderFrame, _nFrames) : _nFrames;
            byte[] buf = ArrayPool<byte>.Shared.Rent(_pageSize);
            try
            {
                _checkpointPageFrames.Clear();
                foreach (var frame in _frames)
                {
                    if (frame.FrameNo > safeFrame) break;
                    _checkpointPageFrames[frame.Pgno] = frame.FrameNo;
                }
                _checkpointPages.Clear();
                if (_checkpointPages.Capacity < _checkpointPageFrames.Count)
                    _checkpointPages.Capacity = _checkpointPageFrames.Count;
                foreach (var entry in _checkpointPageFrames)
                    _checkpointPages.Add((entry.Key, entry.Value));
                _checkpointPages.Sort(static (a, b) => a.Pgno.CompareTo(b.Pgno));

                uint checkpointDbSize = 0;
                Span<byte> commitHeader = stackalloc byte[FrameHeaderSize];
                foreach (var frame in _frames)
                {
                    if (frame.FrameNo > safeFrame) break;
                    if (_fd!.Read(commitHeader, FrameHeaderSize, FrameOffset(frame.FrameNo)) != ResultCode.OK)
                        return ResultCode.IoErr;
                    uint committedSize = BinaryPrimitives.ReadUInt32BigEndian(commitHeader[4..]);
                    if (committedSize != 0) checkpointDbSize = committedSize;
                }
                if (_checkpointPages.Count > 0)
                {
                    var walSyncRc = _fd!.Sync(SyncFlags.Full);
                    if (walSyncRc != ResultCode.OK) return walSyncRc;
                }
                foreach (var (pgno, frameNo) in _checkpointPages)
                {
                    if (pgno > checkpointDbSize) break;
                    long walOffset = FrameOffset(frameNo) + FrameHeaderSize;
                    var rc = _fd!.Read(buf, _pageSize, walOffset);
                    if (rc != ResultCode.OK) return rc;

                    long dbOffset = ((long)pgno - 1) * _pageSize;
                    rc = dbFile.Write(buf, _pageSize, dbOffset);
                    if (rc != ResultCode.OK) return rc;
                    PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalCheckpointPageWrite);
                    nCkpt++;
                }

                if (checkpointDbSize > 0)
                {
                    var rc = dbFile.Read(buf, _pageSize, 0);
                    if (rc != ResultCode.OK) return rc;
                    BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(DbHeader.DbSizeOffset), checkpointDbSize);
                    rc = dbFile.Write(buf, _pageSize, 0);
                    if (rc != ResultCode.OK) return rc;
                    PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalCheckpointPageWrite);
                }

                var syncRc = dbFile.Sync(SyncFlags.Full);
                if (syncRc != ResultCode.OK) return syncRc;
                PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalCheckpointDbSync);

                if (hasReaders || hasStagedCommit)
                    return mode == (int)SatsaviCheckpointMode.Passive
                        ? ResultCode.OK
                        : ResultCode.Busy;

                if (mode == (int)SatsaviCheckpointMode.Full)
                    return ResultCode.OK;

                var resetRc = ResetPublishedLog(dbFile, checkpointDbSize, out bool readerArrived);
                if (resetRc != ResultCode.OK) return resetRc;
                if (readerArrived)
                    return mode == (int)SatsaviCheckpointMode.Passive
                        ? ResultCode.OK
                        : ResultCode.Busy;
                PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalCheckpointHeaderWrite);

                if (mode != (int)SatsaviCheckpointMode.Restart)
                {
                    var truncateRc = _fd!.Truncate(WalHeaderSize);
                    if (truncateRc != ResultCode.OK) return truncateRc;
                }

                syncRc = _fd!.Sync(SyncFlags.Full);
                if (syncRc != ResultCode.OK) return syncRc;

                return ResultCode.OK;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf, false);
            }
        }
        finally
        {
            _indexLock.ExitWriteLock();
            RecordTicks(ref _writeLockTicks, lockHeldStarted);
        }
    }


    private ResultCode TruncateDatabase(IVirtualFile dbFile, uint pages)
    {
        if (pages == 0) return ResultCode.OK;
        long size = (long)pages * _pageSize;
        var rc = dbFile.FileSize(out long fileSize);
        if (rc != ResultCode.OK || fileSize <= size) return rc;
        rc = dbFile.Truncate(size);
        if (rc == ResultCode.OK)
            rc = dbFile.Sync(SyncFlags.Full);
        if (rc == ResultCode.OK)
            PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalCheckpointTruncate);
        return rc;
    }

    private ResultCode ResetPublishedLog(IVirtualFile dbFile, uint committedPages, out bool readerArrived)
    {
        _sharedIndex!.BeginReset();
        try
        {
            readerArrived = TryGetOldestReaderFrame(out _);
            if (readerArrived) return ResultCode.OK;
            var rc = TruncateDatabase(dbFile, committedPages);
            if (rc != ResultCode.OK) return rc;

            _index.Clear();
            _frames.Clear();
            _nFrames = 0;
            _dbSize = 0;
            rc = WriteWalHeader();
            if (rc != ResultCode.OK) return rc;
            _generation++;
            _snapshotSequence = _sharedIndex.Publish(_generation, _salt1, _salt2, 0, 0).Sequence;
            return ResultCode.OK;
        }
        finally
        {
            _sharedIndex.EndReset();
        }
    }

    private long FrameOffset(uint frameNo)
        => WalHeaderSize + ((long)(frameNo - 1)) * (_pageSize + FrameHeaderSize);

    private bool RecoverFromExistingWal(ReadOnlySpan<byte> hdr)
    {
        uint magic = BinaryPrimitives.ReadUInt32BigEndian(hdr);
        if (magic != WalMagicBE && magic != 0x377f0682) return false;

        _salt1 = BinaryPrimitives.ReadUInt32BigEndian(hdr[16..]);
        _salt2 = BinaryPrimitives.ReadUInt32BigEndian(hdr[20..]);
        var pgsz = (int)BinaryPrimitives.ReadUInt32BigEndian(hdr[8..]);
        if (pgsz < 512 || (pgsz & (pgsz - 1)) != 0) return false;
        _pageSize = pgsz;

        uint frameNo = 0;
        uint committedFrameNo = 0;
        uint committedDbSize = 0;
        var pendingIndex = new Dictionary<uint, uint>();
        var pendingFrames = new List<(uint FrameNo, uint Pgno)>();
        Span<byte> fhdr = stackalloc byte[FrameHeaderSize];
        byte[] data = ArrayPool<byte>.Shared.Rent(_pageSize);
        try
        {
            _index.Clear();
            _frames.Clear();
            while (true)
            {
                frameNo++;
                long off = FrameOffset(frameNo);
                if (_fd!.Read(fhdr, FrameHeaderSize, off) != ResultCode.OK) break;
                uint pgno = BinaryPrimitives.ReadUInt32BigEndian(fhdr);
                if (pgno == 0) break;

                if (_fd.Read(data, _pageSize, off + FrameHeaderSize) != ResultCode.OK) break;

                uint storedC1 = BinaryPrimitives.ReadUInt32BigEndian(fhdr[16..]);
                uint storedC2 = BinaryPrimitives.ReadUInt32BigEndian(fhdr[20..]);
                (uint calcC1, uint calcC2) = WalChecksum(fhdr[..8], data.AsSpan(0, _pageSize), _salt1, _salt2);
                if (calcC1 != storedC1 || calcC2 != storedC2) break;

                pendingIndex[pgno] = frameNo;

                pendingFrames.Add((frameNo, pgno));
                uint commitDbSize = BinaryPrimitives.ReadUInt32BigEndian(fhdr[4..]);
                if (commitDbSize != 0)
                {
                    _index.Clear();
                    foreach (var entry in pendingIndex)
                        _index[entry.Key] = entry.Value;
                    _frames.Clear();
                    _frames.AddRange(pendingFrames);
                    committedFrameNo = frameNo;
                    committedDbSize = commitDbSize;
                }
            }
            _nFrames = committedFrameNo;
            _dbSize = committedDbSize;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(data, false);
        }
    }

    private ResultCode WriteWalHeader()
    {
        Span<byte> hdr = stackalloc byte[WalHeaderSize];
        BinaryPrimitives.WriteUInt32BigEndian(hdr, WalMagicBE);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[4..], 3007000);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[8..], (uint)_pageSize);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[12..], 0);
        _salt1 = (uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue);
        _salt2 = (uint)System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[16..], _salt1);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[20..], _salt2);

        (uint c1, uint c2) = WalChecksum(hdr[..24], default, 0, 0);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[24..], c1);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[28..], c2);
        var rc = _fd?.Write(hdr, WalHeaderSize, 0) ?? ResultCode.IoErr;
        if (rc != ResultCode.OK) return rc;
        Interlocked.Add(ref _bytesAppended, WalHeaderSize);
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalHeaderWrite);
        return ResultCode.OK;
    }

    private static (uint, uint) WalChecksum(
        ReadOnlySpan<byte> hdrBytes,
        ReadOnlySpan<byte> data,
        uint s1, uint s2)
    {
        static void Accum(ReadOnlySpan<byte> b, ref uint a, ref uint c)
        {
            int i = 0;
            while (i + 8 <= b.Length)
            {
                a += BinaryPrimitives.ReadUInt32BigEndian(b[i..]) + c;
                c += BinaryPrimitives.ReadUInt32BigEndian(b[(i + 4)..]) + a;
                i += 8;
            }
        }
        Accum(hdrBytes, ref s1, ref s2);
        Accum(data, ref s1, ref s2);
        return (s1, s2);
    }
}
