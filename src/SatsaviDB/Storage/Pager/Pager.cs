using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using SatsaviDB.IO;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Infrastructure.Common;
using static SatsaviDB.ExtendedResultCode;

namespace SatsaviDB.Storage;

internal readonly record struct PagerOperationalMetrics(
    int WalFrames,
    long WalBytes,
    long WalBytesAppended,
    long CheckpointAttempts,
    long CheckpointCompletions,
    long CheckpointBusy,
    long CheckpointPages,
    long Recoveries,
    long LockContentions,
    long LockWaitMilliseconds,
    long WalFrameWriteMicroseconds,
    long WalSyncMicroseconds,
    long WalStageMicroseconds,
    long WalPublishMicroseconds,
    long SnapshotRefreshMicroseconds,
    long WalLockHoldMicroseconds,
    long CacheHits,
    long CacheMisses,
    long CacheEvictions,
    int DirtyPages,
    int CachedPages);

internal sealed partial class Pager : IDisposable
{
    private string _filename;
    private string _journalPath;
    private IVirtualFile? _fd;
    private IVirtualFile? _jfd;
    private IVirtualFileSystem _vfs;

    private uint _pageSize = DbHeader.DefaultPageSize;
    private bool _readOnly;
    private bool _memDb;
    private LockingMode _lockingMode = LockingMode.Normal;
    private JournalMode _journalMode = JournalMode.Delete;
    private PagerFlags _flags = PagerFlags.SynchronousFull | PagerFlags.CacheSpill;
    private long _journalSizeLimit = -1;

    private PagerState _state = PagerState.Open;
    private LockType _eLock = LockType.None;

    private uint _dbSize;
    private uint _dbOrigSize;
    private uint _dbFileSize;
    private object? _memTransactionSnapshot;

    private IPagerCache _pcache;

    private long _journalOff;
    private long _journalHdr;
    private uint _nRec;

    private readonly List<PagerSavepoint> _savepoints = new();

    private Bitvec? _pInJournal;

    private Func<int, bool>? _xBusy;
    private int _busyTimeoutMs;

    private Wal? _wal;
    private Func<Wal, SyncFlags, ResultCode>? _walGroupCommit;
    private StorageConnectionProbe? _connectionProbe;
    private bool _snapshotMovedDuringLock;
    private const int DbFileVersionLength = 20;
    private readonly byte[] _dbFileVersion = new byte[DbFileVersionLength];
    private readonly byte[] _headerFileVersion = new byte[DbFileVersionLength];
    private bool _dbFileVersionKnown;
    private long _externalChangeCount;
    private bool _dbModified;
    private bool _dbFileModified;
    private bool _changeCountDone;
    private bool _imageShrunk;
    private ulong _sizeSequence;
    private const int MaxWalReaderRegistrationAttempts = 100;
    private const int YieldingRegistrationAttempts = 10;
    private WalReaderRegistration? _walReaderSnapshot;
    private long _checkpointAttempts;
    private long _checkpointCompletions;
    private long _checkpointBusy;
    private long _checkpointPages;
    private long _recoveries;
    private long _lockContentions;
    private long _lockWaitMilliseconds;
    private long _cacheClears;
    private long _fileReadEpoch;
    private long _contentVersion;

    private const long PendingByte = 0x40000000;
    private uint LockPage => (uint)(PendingByte / _pageSize + 1);

    private Pager() { _filename = ""; _journalPath = ""; _vfs = null!; _pcache = null!; }

    public static ResultCode Open(
        IVirtualFileSystem vfs,
        string filename,
        int extraBytes,
        OpenFlags flags,
        Func<PgHdr, bool>? xStress,
        out Pager? pager)
    {
        pager = null;
        var p = new Pager
        {
            _vfs = vfs,
            _filename = filename,
            _memDb = (flags & OpenFlags.Memory) != 0,
            _readOnly = (flags & OpenFlags.ReadOnly) != 0,
        };
        p._journalPath = filename + "-journal";

        p._pcache = new PCache();

        if (p._memDb)
        {
            p._pageSize = DbHeader.DefaultPageSize;
            p._state = PagerState.Reader;
            p._dbSize = 0;
            p._eLock = LockType.Exclusive;
        }

        p._pcache.Open((int)p._pageSize, extraBytes, !p._memDb, xStress);

        if (!p._memDb)
        {
            var openFlags = flags | OpenFlags.Create;
            var rc = vfs.Open(filename, openFlags, out p._fd, out _);
            if (rc != ResultCode.OK) return rc;
        }

        pager = p;
        return ResultCode.OK;
    }

    public ResultCode Close()
    {
        if (_state >= PagerState.Writer_Locked)
            Rollback();

        _pcache.Close();
        _jfd?.Dispose(); _jfd = null;
        _walReaderSnapshot?.Dispose(); _walReaderSnapshot = null;
        _wal?.Close(); _wal = null;
        _fd?.Dispose(); _fd = null;
        _pInJournal = null;
        Dispose();
        return ResultCode.OK;
    }

    internal void SimulateCrashCloseForTests()
    {
        _pcache.Close();
        _jfd?.Dispose(); _jfd = null;
        _wal?.Close(); _wal = null;
        _fd?.Dispose(); _fd = null;
        _pInJournal = null;
        _state = PagerState.Error;
    }

    public void Dispose() { }

    public ResultCode ReadFileHeader(Span<byte> dest)
    {
        Debug.Assert(dest.Length >= DbHeader.HeaderSize);
        dest.Clear();

        if (_fd == null || _memDb) return ResultCode.OK;

        var rc = _fd.Read(dest[..DbHeader.HeaderSize], DbHeader.HeaderSize, 0);
        if ((int)rc == IoErrShortRead) rc = ResultCode.OK;
        return rc;
    }

    public ResultCode SetPageSize(ref uint pageSize, int reserveBytes)
    {
        if (_pageSize != pageSize)
        {
            if (_pcache.PageCount() > 0) return ResultCode.Busy;
            _pageSize = pageSize;
            _pcache.SetPageSize((int)pageSize);
            _journalPath = _filename + "-journal";
        }
        pageSize = _pageSize;
        return ResultCode.OK;
    }

    public uint PageSize => _pageSize;
    public bool IsReadonly => _readOnly;
    public bool IsMemdb => _memDb;
    internal bool UsesWal => _journalMode == JournalMode.Wal;
    public string Filename => _filename;
    public string Journalname => _journalPath;

    public void PageCount(out int count)
    {
        count = (int)_dbSize;
        if (_state == PagerState.Open) ReadDbSize();
        count = (int)_dbSize;
    }

    private void ReadDbSize()
    {
        if (!_memDb)
            _dbSize = CommittedPageCount();
    }

    private uint CommittedPageCount()
    {
        if (_fd == null)
            return 0;
        if (_wal is { DbSize: > 0 } wal)
            return wal.DbSize;
        _fd.FileSize(out long size);
        return (uint)(size / _pageSize);
    }

    public ResultCode SharedLock()
    {
        if (_state != PagerState.Open) return ResultCode.OK;
        if (_memDb) { _state = PagerState.Reader; return ResultCode.OK; }

        var rc = ObtainLock(LockType.Shared);
        if (rc != ResultCode.OK) return rc;
        _fileReadEpoch++;

        if (_wal == null)
        {
            rc = ReadDatabaseHeaderState();
            if (rc != ResultCode.OK) goto fail;
        }

        rc = OpenExistingWalIfPresent();
        if (rc != ResultCode.OK) goto fail;

        if (_wal != null && _walReaderSnapshot == null)
        {
            rc = RegisterCurrentWalReader();
            if (rc != ResultCode.OK) goto fail;
        }

        long recoveriesBefore = Interlocked.Read(ref _recoveries);
        if (_journalMode != JournalMode.Wal)
        {
            rc = RecoverFromJournalIfNeeded();
            if (rc != ResultCode.OK) goto fail;

            rc = ReadDatabaseHeaderState();
            if (rc != ResultCode.OK) goto fail;
        }

        if (_wal == null)
        {
            DetectExternalDatabaseChange(Interlocked.Read(ref _recoveries) != recoveriesBefore);
            _contentVersion++;
        }
        _state = PagerState.Reader;
        return ResultCode.OK;

    fail:
        UnlockDb(LockType.None);
        return rc;
    }

    private ResultCode RegisterCurrentWalReader()
    {
        for (int attempt = 0; ; attempt++)
        {
            try { _walReaderSnapshot = _wal!.RegisterReaderSnapshot(_busyTimeoutMs); }
            catch (SatsaviException ex) { return (ResultCode)ex.SatsaviErrorCode; }

            bool resetInProgress = _wal.IsResetInProgress;
            if (!resetInProgress && !_wal.PublishedStateMovedPastSnapshot())
                return ResultCode.OK;

            _walReaderSnapshot?.Dispose();
            _walReaderSnapshot = null;
            if (resetInProgress)
                Thread.Sleep(attempt < YieldingRegistrationAttempts ? 0 : 1);
            if (attempt == MaxWalReaderRegistrationAttempts)
                return ResultCode.Busy;
            var rc = RefreshWalSnapshot();
            if (rc != ResultCode.OK) return rc;
            _snapshotMovedDuringLock = true;
        }
    }

    internal bool ConsumeSnapshotMovedDuringLock()
    {
        bool moved = _snapshotMovedDuringLock;
        _snapshotMovedDuringLock = false;
        return moved;
    }

    internal long ExternalChangeCount => _externalChangeCount;

    private void DetectExternalDatabaseChange(bool recovered)
    {
        bool changed = recovered ||
            (_dbFileVersionKnown && !_headerFileVersion.AsSpan().SequenceEqual(_dbFileVersion));
        _headerFileVersion.CopyTo(_dbFileVersion.AsSpan());
        _dbFileVersionKnown = true;
        if (!changed) return;
        _snapshotMovedDuringLock = true;
        _externalChangeCount++;
    }

    private void RememberCommittedFileVersion()
    {
        if (!_changeCountDone) return;
        var page1 = _pcache.Fetch(1, create: false);
        if (page1 == null)
        {
            _dbFileVersionKnown = false;
            return;
        }
        page1.Data.AsSpan(DbHeader.ChangeCounterOffset, DbFileVersionLength).CopyTo(_dbFileVersion);
        _dbFileVersionKnown = true;
        _pcache.Release(page1);
    }

    private ResultCode IncrementChangeCounter()
    {
        if (_changeCountDone || !_dbModified) return ResultCode.OK;
        var rc = Get(1, out var page1);
        if (rc != ResultCode.OK) return rc;
        try
        {
            rc = Write(page1!);
            if (rc != ResultCode.OK) return rc;
            Span<byte> header = page1!.Data.AsSpan();
            uint counter = BinaryPrimitives.ReadUInt32BigEndian(header[DbHeader.ChangeCounterOffset..]) + 1;
            BinaryPrimitives.WriteUInt32BigEndian(header[DbHeader.ChangeCounterOffset..], counter);
            BinaryPrimitives.WriteUInt32BigEndian(header[DbHeader.VersionValidForOffset..], counter);
            _changeCountDone = true;
            return ResultCode.OK;
        }
        finally
        {
            Unref(page1!);
        }
    }

    public ResultCode Get(uint pgno, out PgHdr? page, PagerGetFlags getFlags = PagerGetFlags.None)
    {
        page = null;
        if (pgno == 0) return ResultCode.Corrupt;

        if (_state == PagerState.Open)
        {
            var rc = SharedLock();
            if (rc != ResultCode.OK) return rc;
        }

        if (_wal != null)
        {
            var pg = _pcache.Fetch(pgno, create: true);
            if (pg == null) return ResultCode.NoMem;
            pg.Pager = this;

            if ((getFlags & PagerGetFlags.NoContent) == 0 &&
                (pg.Flags & (PageFlags.Dirty | PageFlags.Loaded)) == 0)
            {
                bool walHit = false;
                if (_wal != null)
                {
                    var rc = _wal.Read(pgno, pg.Data, out walHit);
                    if (rc != ResultCode.OK) return rc;
                }
                if (!walHit)
                {
                    var rc = ReadPageFromFile(pg);
                    if (rc != ResultCode.OK) return rc;
                    pg.FileReadEpoch = _fileReadEpoch;
                }
                pg.Flags |= PageFlags.Loaded;
            }
            else if ((getFlags & PagerGetFlags.NoContent) != 0)
            {
                pg.Flags |= PageFlags.Loaded;
            }

            if (pgno > _dbSize)
                _dbSize = pgno;

            page = pg;
            return ResultCode.OK;
        }

        {
            var pg = _pcache.Fetch(pgno, create: true);
            if (pg == null) return ResultCode.NoMem;
            pg.Pager = this;


            if ((getFlags & PagerGetFlags.NoContent) != 0 && pgno > _dbSize)
                _dbSize = pgno;

            if (!_memDb && (getFlags & PagerGetFlags.NoContent) == 0 &&
                (pg.Flags & PageFlags.Dirty) == 0 &&
                pg.FileReadEpoch != _fileReadEpoch)
            {
                var rc = ReadPageFromFile(pg);
                if (rc != ResultCode.OK) { _pcache.Drop(pg); return rc; }
                pg.FileReadEpoch = _fileReadEpoch;
            }

            page = pg;
            return ResultCode.OK;
        }
    }

    public PgHdr? Lookup(uint pgno) => _pcache.Fetch(pgno, create: false);

    public void Ref(PgHdr pg) => pg.RefCount++;
    public void Unref(PgHdr pg) => _pcache.Release(pg);

    public ResultCode Write(PgHdr pg)
    {
        if (_readOnly) return ResultCode.ReadOnly;

        if (_state < PagerState.Writer_Locked)
        {
            var rc = Begin(exclusive: false);
            if (rc != ResultCode.OK) return rc;
        }

        CaptureWriteSnapshots(pg);
        _contentVersion++;
        _dbModified = true;

        if ((pg.Flags & PageFlags.Writeable) != 0) return ResultCode.OK;

        var jrc = JournalPage(pg);
        if (jrc != ResultCode.OK) return jrc;

        pg.Flags |= PageFlags.Writeable;
        _pcache.MakeDirty(pg);
        return ResultCode.OK;
    }

    public void DontWrite(PgHdr pg)
    {
        pg.Flags |= PageFlags.DontWrite;
        _pcache.MakeClean(pg);
    }

    public ResultCode Begin(bool exclusive)
    {
        if (_state >= PagerState.Writer_Locked) return ResultCode.OK;
        if (_readOnly) return ResultCode.ReadOnly;

        if (_state == PagerState.Open)
        {
            var rc = SharedLock();
            if (rc != ResultCode.OK) return rc;
        }

        var lrc = ResultCode.OK;
        if (_wal == null)
        {
            lrc = ObtainLock(LockType.Reserved);
            if (lrc != ResultCode.OK) return lrc;
        }

        _state = PagerState.Writer_Locked;
        _dbOrigSize = _dbSize;
        _dbModified = false;
        _dbFileModified = false;
        _changeCountDone = false;
        _imageShrunk = false;
        if (_memDb)
            _memTransactionSnapshot = _pcache.TakeWriteSnapshot(_dbSize);
        if (_pInJournal == null)
            _pInJournal = new Bitvec(_dbSize);
        else
            _pInJournal.ResetTo(_dbSize);

        if (exclusive && _wal == null)
        {
            lrc = ObtainLock(LockType.Exclusive);
            if (lrc != ResultCode.OK)
            {
                UnlockDb(LockType.Shared);
                _state = PagerState.Reader;
                return lrc;
            }
        }

        return ResultCode.OK;
    }

    public ResultCode CommitPhaseOne(string? superJournal, bool noSync)
    {
        if (_state < PagerState.Writer_Locked) return ResultCode.OK;

        if (!_memDb)
        {
            if (_wal != null)
            {
                var rc = _wal.SavePoint(out var walData);
                Debug.Assert(rc == ResultCode.OK);
                rc = WritePagesThroughWal();
                if (rc != ResultCode.OK) { _wal.SavePointUndo(walData); return rc; }
                if (!noSync)
                {
                    if ((_flags & PagerFlags.SynchronousMask) >= PagerFlags.SynchronousFull)
                    {
                        rc = _wal.StageCommit();
                        if (rc != ResultCode.OK) { _wal.SavePointUndo(walData); return rc; }
                        var syncFlags = SyncType(_flags);
                        if (_walGroupCommit != null)
                        {
                            rc = _walGroupCommit(_wal, syncFlags);
                            if (rc != ResultCode.OK) return rc;
                        }
                        else
                        {
                        rc = _wal.Sync(syncFlags);
                        if (rc != ResultCode.OK)
                        {
                            _wal.AbandonStagedCommit();
                            _wal.SavePointUndo(walData);
                            return rc;
                        }
                        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterWalSync);
                        rc = _wal.PromoteStagedCommit();
                        }
                    }
                    else
                    {
                        rc = _wal.PublishCommit();
                    }
                    if (rc != ResultCode.OK)
                    {
                        _wal.AbandonStagedCommit();
                        _wal.SavePointUndo(walData);
                        return rc;
                    }
                }
            }
            else
            {
                var rc = ObtainLock(LockType.Exclusive);
                if (rc != ResultCode.OK) return rc;

                rc = IncrementChangeCounter();
                if (rc != ResultCode.OK) return rc;

                if (superJournal != null)
                {
                    rc = WriteSuperJournalTrailer(superJournal);
                    if (rc != ResultCode.OK) return rc;
                }

                bool syncEnabled = !noSync &&
                    (_flags & PagerFlags.SynchronousMask) != PagerFlags.SynchronousOff;
                if (syncEnabled)
                {
                    rc = SyncJournal();
                    if (rc != ResultCode.OK) return rc;
                    PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterJournalSync);
                }

                rc = WriteDirtyPages();
                if (rc == ResultCode.OK)
                    rc = TruncateFileToShrunkImage();
                if (rc != ResultCode.OK) return rc;
                RememberCommittedFileVersion();

                if (syncEnabled)
                {
                    rc = _fd!.Sync(SyncType(_flags));
                    if (rc != ResultCode.OK) return rc;
                    PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterDatabaseSync);
                }
            }
        }

        _state = PagerState.Writer_Finished;
        return ResultCode.OK;
    }

    public ResultCode CommitPhaseTwo()
    {
        if (_state < PagerState.Writer_Locked)
        {
            if (_state == PagerState.Reader && !_memDb)
            {
                UnlockDb(LockType.None);
                _state = PagerState.Open;
            }
            return ResultCode.OK;
        }

        _pcache.CleanAll();
        _pcache.ClearWritable();

        if (!_memDb && _jfd != null)
        {
            ResultCode cleanupRc = FinalizeJournal();
            if (cleanupRc != ResultCode.OK) return cleanupRc;
            _jfd?.Dispose();
            _jfd = null;
            _journalOff = 0;
            _nRec = 0;
        }

        UnlockDb(LockType.None);
        ReleaseAllWriteSnapshots();
        _superJournalPath = null;
        _state = _memDb ? PagerState.Reader : PagerState.Open;
        return ResultCode.OK;
    }

    public ResultCode Rollback()
    {
        if (_state < PagerState.Writer_Locked) return ResultCode.OK;

        _contentVersion++;
        ResultCode rc;
        if (_memDb)
        {
            _pcache.RestoreSnapshot(_memTransactionSnapshot);
            rc = ResultCode.OK;
        }
        else if (IsCommittedBySuperJournal(out rc))
        {
            _dbOrigSize = _dbSize;
        }
        else if (rc == ResultCode.OK)
        {
            rc = ReopenJournalForPlayback();
            if (rc == ResultCode.OK)
                rc = PlaybackJournal(wholeFile: true);
            if (rc == ResultCode.OK && _dbFileModified)
                rc = SyncDatabaseAfterPlayback();
        }
        _pcache.CleanAll();
        _pcache.ClearWritable();
        _dbSize = _dbOrigSize;
        _pcache.ReleaseSnapshot(_memTransactionSnapshot);
        _memTransactionSnapshot = null;
        if (!_memDb)
        {
            if (rc == ResultCode.OK)
                rc = DeleteJournal();
            else
                KeepJournalForRecovery();
            if (rc == ResultCode.OK)
                rc = DeleteSuperJournalIfUnreferenced(_superJournalPath);
            _superJournalPath = null;
        }
        UnlockDb(LockType.None);
        ReleaseSavepointSnapshots(0);
        _state = _state == PagerState.Error
            ? PagerState.Error
            : (_memDb ? PagerState.Reader : PagerState.Open);
        return rc;
    }

    private ResultCode ReopenJournalForPlayback()
    {
        if (_jfd != null || !_dbFileModified)
            return ResultCode.OK;
        var rc = _vfs.Access(_journalPath, AccessType.Exists, out bool exists);
        if (rc != ResultCode.OK || !exists)
            return rc;
        return _vfs.Open(_journalPath, OpenFlags.ReadWrite | OpenFlags.MainJournal, out _jfd, out _);
    }

    private ResultCode SyncDatabaseAfterPlayback()
    {
        if ((_flags & PagerFlags.SynchronousMask) == PagerFlags.SynchronousOff)
            return ResultCode.OK;
        return _fd!.Sync(SyncType(_flags));
    }

    private void KeepJournalForRecovery()
    {
        _jfd?.Dispose();
        _jfd = null;
        _journalOff = 0;
        _nRec = 0;
    }

    public ResultCode ExclusiveLock()
    {
        if (_eLock >= LockType.Exclusive) return ResultCode.OK;
        return ObtainLock(LockType.Exclusive);
    }

    public ResultCode Sync(string? superJournal)
    {
        if (_memDb) return ResultCode.OK;
        if (_fd == null) return ResultCode.OK;

        var syncFlags = SyncType(_flags);
        return _fd.Sync(syncFlags);
    }

    public ResultCode OpenSavepoint(int n)
    {
        while (_savepoints.Count < n)
        {
            var sp = new PagerSavepoint(_dbSize, _journalOff);
            sp.PageSnapshot = _pcache.TakeWriteSnapshot(_dbSize);
            sp.MemSize = _dbSize;
            _savepoints.Add(sp);
        }
        return ResultCode.OK;
    }

    public ResultCode BeginNamedSavepoint(string name)
    {

        int idx = _savepoints.FindIndex(s => SqlIdentifier.Equals(s.Name, name));
        var sp = new PagerSavepoint(_dbSize, _journalOff) { Name = name };
        sp.PageSnapshot = _pcache.TakeWriteSnapshot(_dbSize);
        sp.MemSize = _dbSize;
        if (idx >= 0)
        {
            _pcache.ReleaseSnapshot(_savepoints[idx].PageSnapshot);
            _savepoints[idx] = sp;
        }
        else _savepoints.Add(sp);
        return ResultCode.OK;
    }

    public ResultCode RollbackNamedSavepoint(string name)
    {
        int idx = _savepoints.FindLastIndex(s =>
            SqlIdentifier.Equals(s.Name, name));
        if (idx < 0) return ResultCode.OK;
        var sp = _savepoints[idx];
        _contentVersion++;
        var rc = PlaybackJournalSavepoint(sp);
        if (rc != ResultCode.OK)
            return rc;

        if (idx + 1 < _savepoints.Count)
            ReleaseSavepointSnapshots(idx + 1);
        return ResultCode.OK;
    }

    public ResultCode ReleaseNamedSavepoint(string name)
    {
        int idx = _savepoints.FindLastIndex(s =>
            SqlIdentifier.Equals(s.Name, name));
        if (idx < 0) return ResultCode.OK;
        ReleaseSavepointSnapshots(idx);
        return ResultCode.OK;
    }

    public ResultCode Savepoint(SavepointOp op, int iSavepoint)
    {
        if (iSavepoint < 0 || iSavepoint >= _savepoints.Count)
            return ResultCode.OK;

        switch (op)
        {
            case SavepointOp.Begin: return ResultCode.OK;
            case SavepointOp.Release:
                ReleaseSavepointSnapshots(iSavepoint);
                return ResultCode.OK;
            case SavepointOp.Rollback:
                var sp = _savepoints[iSavepoint];
                _contentVersion++;
                var rc = PlaybackJournalSavepoint(sp);
                if (rc != ResultCode.OK)
                    return rc;
                if (iSavepoint + 1 < _savepoints.Count)
                    ReleaseSavepointSnapshots(iSavepoint + 1);
                return ResultCode.OK;
        }
        return ResultCode.OK;
    }

    public void TruncateImage(uint pages)
    {
        if (_memDb || _savepoints.Count != 0)
        {
            foreach (var page in _pcache.AllPages())
            {
                if (page.Pgno > pages)
                    CaptureWriteSnapshots(page);
            }
        }
        _dbSize = pages;
        _contentVersion++;
        _pcache.Truncate(pages);
    }

    internal uint ImageSize => _dbSize;

    internal ResultCode ShrinkImage(uint pages)
    {
        if (!_memDb && _journalMode is not (JournalMode.Off or JournalMode.Wal))
        {
            uint lastOriginal = Math.Min(_dbSize, _dbOrigSize);
            for (uint pgno = pages + 1; pgno <= lastOriginal; pgno++)
            {
                if (_pInJournal?.Test(pgno) == true) continue;
                var rc = Get(pgno, out var page);
                if (rc != ResultCode.OK) return rc;
                CaptureWriteSnapshots(page!);
                rc = JournalPage(page!);
                Unref(page!);
                if (rc != ResultCode.OK) return rc;
            }
        }
        TruncateImage(pages);
        _imageShrunk = true;
        _dbModified = true;
        return ResultCode.OK;
    }

    private ResultCode TruncateFileToShrunkImage()
    {
        if (!_imageShrunk || _dbSize >= _dbOrigSize)
            return ResultCode.OK;
        _dbFileModified = true;
        var rc = _fd!.Truncate((long)_dbSize * _pageSize);
        if (rc == ResultCode.OK)
            PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterDatabaseTruncate);
        return rc;
    }

    public uint MaxPageCount(uint mxPage)
    {

        return mxPage;
    }

    public void SetCacheSize(int n) => _pcache.SetCacheSize(n);
    public int GetCacheSize() => _pcache.GetCacheSize();
    public void SetSynchronous(int level)
    {
        var mode = level switch
        {
            <= 0 => PagerFlags.SynchronousOff,
            1 => PagerFlags.SynchronousNormal,
            2 => PagerFlags.SynchronousFull,
            _ => PagerFlags.SynchronousExtra,
        };
        _flags = (_flags & ~PagerFlags.SynchronousMask) | mode;
    }
    internal void ConfigureWalGroupCommit(Func<Wal, SyncFlags, ResultCode>? coordinator)
        => _walGroupCommit = coordinator;
    internal void ConfigureConnectionProbe(StorageConnectionProbe? probe)
        => _connectionProbe = probe;
    public int SetSpillSize(int n) { _pcache.SetSpillSize(n); return (int)_pageSize; }
    public void SetMmapLimit(long limit) { }
    public void Shrink() => _pcache.Shrink();

    public void SetFlags(uint flags)
    {
        _flags = (PagerFlags)((_flags & ~(PagerFlags.FlagsMask | PagerFlags.SynchronousMask))
                              | (PagerFlags)(flags & (uint)(PagerFlags.FlagsMask | PagerFlags.SynchronousMask)));
    }

    public int SetLockingMode(int mode)
    {
        if (mode >= 0) _lockingMode = (LockingMode)mode;
        return (int)_lockingMode;
    }

    public int SetJournalMode(int mode)
    {
        _journalMode = (JournalMode)mode;
        return mode;
    }

    public int GetJournalMode() => (int)_journalMode;
    public bool OkToChangeJournalMode() => _state <= PagerState.Reader;

    public long JournalSizeLimit(long limit)
    {
        if (limit >= -1) _journalSizeLimit = limit;
        return _journalSizeLimit;
    }

    public uint DataVersion()
    {

        if (_dbSize == 0) return 0;
        return _dbSize;
    }

    public void CacheStat(int pageStat, bool reset, out ulong pnVal)
    {
        var (hits, misses, writes) = _pcache.GetStats();
        pnVal = pageStat switch
        {
            0 => (ulong)hits,
            1 => (ulong)misses,
            2 => (ulong)writes,
            _ => 0,
        };
        if (reset) { _pcache.ResetStats(); }
    }

    public void ClearCache()
    {
        _contentVersion++;
        Interlocked.Increment(ref _cacheClears);
        _pcache.Clear();
    }

    internal long CacheClearCount => Interlocked.Read(ref _cacheClears);
    internal long ContentVersion => _contentVersion;

    public bool WalSupported() => !_memDb;

    public ResultCode OpenWal(out bool isOpen)
    {
        isOpen = false;
        if (_memDb || _readOnly) return ResultCode.OK;

        if (_wal == null)
        {
            _wal = new Wal();
            var rc = _wal.Open(_vfs, _filename + "-wal", (int)_pageSize,
                _connectionProbe);
            if (rc != ResultCode.OK)
            {
                _wal.Close();
                _wal = null;
                return rc;
            }
            AdoptCommittedSize();
        }
        isOpen = true;
        return ResultCode.OK;
    }

    private ResultCode OpenExistingWalIfPresent()
    {
        if (_memDb || _readOnly || _wal != null) return ResultCode.OK;

        var rc = _vfs.Access(_filename + "-wal", AccessType.Exists, out var exists);
        if (rc != ResultCode.OK || !exists) return rc;

        rc = OpenWal(out _);
        if (rc == ResultCode.OK)
            _journalMode = JournalMode.Wal;
        return rc;
    }

    public ResultCode CloseWal()
    {
        if (_wal == null) return ResultCode.OK;
        var rc = _wal.Close();
        _wal = null;
        return rc;
    }

    public ResultCode LeaveWal()
    {
        if (_wal == null) return ResultCode.OK;
        if (_state > PagerState.Reader) return ResultCode.Error;
        ReleaseIdleReadSnapshot();

        var rc = ObtainLock(LockType.Shared);
        if (rc == ResultCode.OK) rc = ObtainLock(LockType.Reserved);
        if (rc == ResultCode.OK) rc = ObtainLock(LockType.Exclusive);
        try
        {
            if (rc != ResultCode.OK) return rc;
            if (_connectionProbe?.SharedWithLocalConnections == true || _wal.HasLiveForeignProcess)
                return ResultCode.Busy;

            rc = _wal.Checkpoint(_fd!, (int)SatsaviCheckpointMode.Truncate, out _, out _);
            if (rc != ResultCode.OK) return rc;

            rc = CloseWal();
            if (rc != ResultCode.OK) return rc;
            rc = _vfs.Delete(_filename + "-wal", syncDir: true);
            if (rc != ResultCode.OK) return rc;

            _journalMode = JournalMode.Delete;
            return ResultCode.OK;
        }
        finally
        {
            UnlockDb(LockType.None);
        }
    }

    public ResultCode Checkpoint(int mode, out int nLog, out int nCkpt,
        bool ownsWalWriter = false)
    {
        nLog = nCkpt = 0;
        if (_wal == null) return ResultCode.OK;
        Interlocked.Increment(ref _checkpointAttempts);
        var rc = ObtainLock(LockType.Reserved);
        if (rc != ResultCode.OK)
        {
            if (rc == ResultCode.Busy) Interlocked.Increment(ref _checkpointBusy);
            return rc;
        }
        try
        {
            rc = _wal.Checkpoint(_fd!, mode, out nLog, out nCkpt, ownsWalWriter);
            if (rc == ResultCode.OK)
            {
                Interlocked.Increment(ref _checkpointCompletions);
                Interlocked.Add(ref _checkpointPages, nCkpt);
            }
            if (rc == ResultCode.OK)
                AdoptCommittedSize();
            return rc;
        }
        finally
        {
            UnlockDb(LockType.Shared);
        }
    }

    internal void ReleaseIdleReadSnapshot()
    {
        if (_state != PagerState.Reader)
            return;

        UnlockDb(LockType.None);
        _state = PagerState.Open;
    }

    public ResultCode BackupTo(
        string destinationPath,
        IProgress<SatsaviBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (_memDb || _fd == null) return ResultCode.Misuse;
        if (string.Equals(Path.GetFullPath(destinationPath), Path.GetFullPath(_filename),
            StringComparison.OrdinalIgnoreCase))
            return ResultCode.Misuse;

        var rc = ObtainLock(LockType.Exclusive);
        if (rc != ResultCode.OK) return rc;
        IVirtualFile? destination = null;
        try
        {
            if (_wal != null)
            {
                rc = _wal.Checkpoint(_fd, 0, out _, out _);
                if (rc != ResultCode.OK) return rc;
            }

            rc = _fd.Sync(SyncFlags.Full);
            if (rc != ResultCode.OK) return rc;
            rc = _vfs.Open(destinationPath,
                OpenFlags.ReadWrite | OpenFlags.Create,
                out destination, out _);
            if (rc != ResultCode.OK || destination == null) return rc;
            rc = destination.Truncate(0);
            if (rc != ResultCode.OK) return rc;
            rc = _fd.FileSize(out long size);
            if (rc != ResultCode.OK) return rc;
            if (_wal is { DbSize: > 0 })
                size = Math.Min(size, (long)_wal.DbSize * _pageSize);
            progress?.Report(new SatsaviBackupProgress(0, size));

            byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                for (long offset = 0; offset < size; offset += buffer.Length)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int count = (int)Math.Min(buffer.Length, size - offset);
                    rc = _fd.Read(buffer, count, offset);
                    if (rc != ResultCode.OK) return rc;
                    rc = destination.Write(buffer, count, offset);
                    if (rc != ResultCode.OK) return rc;
                    progress?.Report(new SatsaviBackupProgress(offset + count, size));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return destination.Sync(SyncFlags.Full);
        }
        finally
        {
            destination?.Dispose();
            UnlockDb(LockType.None);
            _state = PagerState.Open;
        }
    }

    public ResultCode RefreshWalSnapshot()
    {
        if (_wal == null)
        {
            if (_state > PagerState.Reader) return ResultCode.OK;
            var joinRc = OpenExistingWalIfPresent();
            if (joinRc != ResultCode.OK || _wal == null) return joinRc;
        }
        var rc = _wal.RefreshSnapshot();
        if (rc == ResultCode.OK && _wal.SnapshotSequence != _sizeSequence)
            AdoptCommittedSize();
        return rc;
    }

    private void AdoptCommittedSize()
    {
        if (_state >= PagerState.Writer_Locked && _dbModified)
        {
            if (_wal!.DbSize > _dbSize)
                _dbSize = _wal.DbSize;
            return;
        }
        ReadDbSize();
        _sizeSequence = _wal!.SnapshotSequence;
    }

    internal ResultCode PromotePendingWalCommits()
        => _wal?.PromotePendingStagedBatch() ?? ResultCode.OK;

    public ResultCode RefreshWalWriterSnapshot()
    {
        if (_wal == null) return ResultCode.OK;
        var rc = _wal.RefreshStagedWriterSnapshot();
        if (rc != ResultCode.OK) return rc;
        AdoptCommittedSize();
        return ResultCode.OK;
    }

    public bool TryInvalidateIncrementalWalPages(out bool pageOneChanged)
    {
        pageOneChanged = false;
        if (_wal == null || !_wal.TryGetIncrementalChangedPages(out var pages))
            return false;

        for (int i = 0; i < pages.Count; i++)
        {
            uint pgno = pages[i];
            if (pgno == 1) continue;
            var page = _pcache.Fetch(pgno, create: false);
            if (page == null) continue;
            bool pinned = page.RefCount > 1;
            _pcache.Release(page);
            if (pinned) return false;
        }

        _contentVersion++;
        for (int i = 0; i < pages.Count; i++)
        {
            uint pgno = pages[i];
            if (pgno == 1)
            {
                pageOneChanged = true;
                continue;
            }
            var page = _pcache.Fetch(pgno, create: false);
            if (page == null) continue;
            _pcache.Release(page);
            _pcache.Drop(page);
        }
        return true;
    }

    internal void InvalidateCachedPage(uint pgno)
    {
        _contentVersion++;
        var page = _pcache.Fetch(pgno, create: false);
        if (page == null) return;
        _pcache.Release(page);
        _pcache.Drop(page);
    }
    public long WalSnapshotVersion => _wal?.SnapshotVersion ?? 0;
    internal ulong WalSnapshotSequence => _wal?.SnapshotSequence ?? 0;
    internal ulong WalPublishedSequence => _wal?.PublishedSequence ?? 0;
    public int WalCallback() => _wal?.Callback() ?? 0;

    public PagerOperationalMetrics OperationalMetrics()
    {
        var timing = _wal?.CommitTimingMetrics() ?? default;
        PagerCacheMetrics cache = _pcache.GetOperationalMetrics();
        return new PagerOperationalMetrics(
            _wal?.Callback() ?? 0, _wal?.FileSize ?? 0,
            timing.BytesAppended,
            Interlocked.Read(ref _checkpointAttempts),
            Interlocked.Read(ref _checkpointCompletions),
            Interlocked.Read(ref _checkpointBusy),
            Interlocked.Read(ref _checkpointPages),
            Interlocked.Read(ref _recoveries),
            Interlocked.Read(ref _lockContentions),
            Interlocked.Read(ref _lockWaitMilliseconds),
            timing.FrameWriteMicroseconds, timing.SyncMicroseconds,
            timing.StageMicroseconds, timing.PublishMicroseconds,
            timing.SnapshotRefreshMicroseconds,
            timing.WriteLockMicroseconds,
            cache.Hits, cache.Misses, cache.Evictions,
            cache.DirtyPages, cache.CachedPages);
    }

    internal void RecordExternalLockContention(long waitMilliseconds)
    {
        Interlocked.Increment(ref _lockContentions);
        Interlocked.Add(ref _lockWaitMilliseconds, Math.Max(0, waitMilliseconds));
    }

    public ResultCode MovePage(PgHdr pg, uint newPgno, bool isCommit)
    {
        if (_memDb || _savepoints.Count != 0)
        {
            CaptureWriteSnapshots(pg);
            var destination = _pcache.Fetch(newPgno, create: false);
            if (destination != null)
            {
                CaptureWriteSnapshots(destination);
                _pcache.Release(destination);
            }
        }
        _contentVersion++;
        _pcache.Move(pg.Pgno, newPgno);
        return ResultCode.OK;
    }

    private void CaptureWriteSnapshots(PgHdr page)
    {
        if (_memDb)
            _pcache.CaptureSnapshotPage(_memTransactionSnapshot, page);
        foreach (var savepoint in _savepoints)
            _pcache.CaptureSnapshotPage(savepoint.PageSnapshot, page);
    }

    private void ReleaseAllWriteSnapshots()
    {
        _pcache.ReleaseSnapshot(_memTransactionSnapshot);
        _memTransactionSnapshot = null;
        ReleaseSavepointSnapshots(0);
    }

    private void ReleaseSavepointSnapshots(int startIndex)
    {
        for (int i = startIndex; i < _savepoints.Count; i++)
        {
            _pcache.ReleaseSnapshot(_savepoints[i].PageSnapshot);
            _savepoints[i].PageSnapshot = null;
        }
        if (startIndex < _savepoints.Count)
            _savepoints.RemoveRange(startIndex, _savepoints.Count - startIndex);
    }

    public void SetBusyHandler(Func<int, bool>? xBusy) => _xBusy = xBusy;
    public void SetBusyTimeout(int milliseconds) => _busyTimeoutMs = Math.Max(0, milliseconds);

    private byte[]? _tmpSpace;
    private byte[]? _journalRecBuf;
    public byte[] TempSpace()
    {
        _tmpSpace ??= new byte[_pageSize];
        return _tmpSpace;
    }

    public static byte[] GetData(PgHdr pg) => pg.Data;
    public static byte[]? GetExtra(PgHdr pg) => pg.Extra;

    public int PageRefcount(PgHdr pg) => (int)pg.RefCount;

    private ResultCode ReadPageFromFile(PgHdr pg)
    {
        if (_fd == null || pg.Pgno > _dbSize)
        {
            pg.Data.AsSpan(0, (int)_pageSize).Clear();
            return ResultCode.OK;
        }

        long offset = ((long)pg.Pgno - 1) * _pageSize;
        var rc = _fd.Read(pg.Data.AsSpan(0, (int)_pageSize), (int)_pageSize, offset);
        if ((int)rc == IoErrShortRead)
        {
            pg.Data.AsSpan(0, (int)_pageSize).Clear();
            rc = ResultCode.OK;
        }
        return rc;
    }

    private ResultCode JournalPage(PgHdr pg)
    {
        if (_memDb || _journalMode == JournalMode.Off || _journalMode == JournalMode.Wal) return ResultCode.OK;
        if (_pInJournal != null && _pInJournal.Test(pg.Pgno)) return ResultCode.OK;

        if (_jfd == null)
        {
            var rc = OpenJournal();
            if (rc != ResultCode.OK) return rc;
            _journalOff = 0;
            _nRec = 0;
        }

        if (_journalOff == 0)
        {
            var rc = StartJournalForTransaction();
            if (rc != ResultCode.OK)
            {
                bool onDisk = _jfd is not InMemoryJournalFile;
                _jfd?.Dispose();
                _jfd = null;
                if (onDisk)
                    _ = _vfs.Delete(_journalPath, true);
                _journalOff = 0;
                _nRec = 0;
                return rc;
            }
        }

        int recSize = 4 + (int)_pageSize + 4;
        if (_journalRecBuf == null || _journalRecBuf.Length < recSize)
            _journalRecBuf = new byte[recSize];
        var rec = _journalRecBuf;
        BinaryPrimitives.WriteUInt32BigEndian(rec, pg.Pgno);
        pg.Data.AsSpan(0, (int)_pageSize).CopyTo(rec.AsSpan(4));
        uint cksum = Checksum(pg.Data.AsSpan(0, (int)_pageSize));
        BinaryPrimitives.WriteUInt32BigEndian(rec.AsSpan(4 + (int)_pageSize), cksum);

        var wrc = _jfd!.Write(rec, recSize, _journalOff);
        if (wrc != ResultCode.OK) return wrc;
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterJournalRecordWrite);

        _journalOff += recSize;
        _nRec++;
        _pInJournal?.Set(pg.Pgno);

        foreach (var sp in _savepoints)
            sp.InSavepoint.Set(pg.Pgno);

        return ResultCode.OK;
    }

    private ResultCode OpenJournal()
    {
        if (_journalMode == JournalMode.Memory)
        {
            _jfd = new InMemoryJournalFile();
            return ResultCode.OK;
        }
        return _vfs.Open(_journalPath, JournalOpenFlags(), out _jfd, out _);
    }

    private OpenFlags JournalOpenFlags()
    {
        var flags = OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainJournal;
        return _journalMode is JournalMode.Persist or JournalMode.Truncate
            ? flags
            : flags | OpenFlags.Exclusive;
    }

    private ResultCode StartJournalForTransaction()
    {
        if (_journalMode == JournalMode.Persist)
        {
            var truncateRc = _jfd!.Truncate(0);
            if (truncateRc != ResultCode.OK) return truncateRc;
        }
        return WriteJournalHeader();
    }

    private ResultCode WriteJournalHeader()
    {
        if (_jfd == null) return ResultCode.OK;

        Span<byte> hdr = stackalloc byte[JournalHeader.Size];
        JournalHeader.Magic.AsSpan().CopyTo(hdr);
        BinaryPrimitives.WriteInt32BigEndian(hdr[8..], -1);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[12..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[16..], _dbSize);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[20..], 512);
        BinaryPrimitives.WriteUInt32BigEndian(hdr[24..], _pageSize);

        var rc = _jfd.Write(hdr, hdr.Length, _journalOff);
        if (rc != ResultCode.OK) return rc;
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterJournalHeaderWrite);
        _journalHdr = _journalOff;
        _journalOff += JournalHeader.Size;
        return ResultCode.OK;
    }

    private ResultCode WriteDirtyPages()
    {
        for (var pg = _pcache.DirtyList(); pg != null; pg = pg.DirtyNext)
        {
            if ((pg.Flags & PageFlags.DontWrite) != 0) continue;
            if (pg.Pgno == 0 || pg.Pgno > _dbSize) continue;

            if (pg.Pgno == 1 && pg.Data.Length >= DbHeader.DbSizeOffset + 4)
                BinaryPrimitives.WriteUInt32BigEndian(pg.Data.AsSpan(DbHeader.DbSizeOffset), _dbSize);
            long offset = ((long)pg.Pgno - 1) * _pageSize;
            _dbFileModified = true;
            var rc = _fd!.Write(pg.Data.AsSpan(0, (int)_pageSize), (int)_pageSize, offset);
            if (rc != ResultCode.OK) return rc;
            PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterDatabasePageWrite);
            _pcache.IncrementWriteCount();
        }
        if (_dbSize > _dbFileSize)
        {
            _dbFileSize = _dbSize;
        }
        return ResultCode.OK;
    }

    private ResultCode WritePagesThroughWal()
    {
        if (!_imageShrunk)
            _dbSize = Math.Max(_dbSize, CommittedPageCount());
        var dirty = _pcache.DirtyList();
        PgHdr? lastToWrite = null;
        for (var pg = dirty; pg != null; pg = pg.DirtyNext)
        {
            if ((pg.Flags & PageFlags.DontWrite) == 0)
                lastToWrite = pg;
        }

        for (var pg = dirty; pg != null; pg = pg.DirtyNext)
        {
            if ((pg.Flags & PageFlags.DontWrite) != 0) continue;

            if (pg.Pgno == 1 && pg.Data.Length >= DbHeader.DbSizeOffset + 4)
                BinaryPrimitives.WriteUInt32BigEndian(pg.Data.AsSpan(DbHeader.DbSizeOffset), _dbSize);
        }
        return lastToWrite == null
            ? ResultCode.OK
            : _wal!.WriteBatch(dirty, lastToWrite, _dbSize);
    }

    private ResultCode SyncJournal()
    {
        if (_jfd == null) return ResultCode.OK;

        Span<byte> nrecBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(nrecBuf, (int)_nRec);
        var rc = _jfd.Write(nrecBuf, 4, _journalHdr + JournalHeader.NRecOffset);
        if (rc != ResultCode.OK) return rc;

        var syncFlags = SyncType(_flags);
        return _jfd.Sync(syncFlags);
    }

    private ResultCode FinalizeJournal()
    {
        if (_jfd is InMemoryJournalFile)
            return ResultCode.OK;
        return _journalMode switch
        {
            JournalMode.Truncate => _jfd!.Truncate(0),
            JournalMode.Persist => ZeroJournalHeader(),
            _ => DeleteJournal(),
        };
    }

    private ResultCode DeleteJournal()
    {
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.BeforeJournalDelete);
        bool onDisk = _jfd is not InMemoryJournalFile;
        if (_jfd != null) { _jfd.Dispose(); _jfd = null; }
        if (!_memDb && onDisk)
        {
            var rc = _vfs.Delete(_journalPath, true);
            if (rc != ResultCode.OK) return rc;
        }
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterJournalDelete);
        _journalOff = 0;
        _nRec = 0;
        return ResultCode.OK;
    }

    private ResultCode ZeroJournalHeader()
    {
        Span<byte> zero = stackalloc byte[JournalHeader.Size];
        return _jfd?.Write(zero, zero.Length, 0) ?? ResultCode.OK;
    }

    private ResultCode RecoverFromJournalIfNeeded()
    {
        if (_memDb || _readOnly)
            return ResultCode.OK;

        bool hasJournal = false;
        var rc = _vfs.Access(_journalPath, AccessType.Exists, out hasJournal);
        if (rc != ResultCode.OK || !hasJournal) return ResultCode.OK;

        if (_fd != null)
        {
            rc = _fd.CheckReservedLock(out var writerActive);
            if (rc != ResultCode.OK) return rc;
            if (writerActive) return ResultCode.OK;
        }

        if (_jfd != null)
        {
            _jfd.Dispose();
            _jfd = null;
        }

        rc = _vfs.Open(_journalPath, OpenFlags.ReadOnly, out _jfd, out _);
        if (rc != ResultCode.OK || _jfd == null) return rc;

        rc = _jfd.FileSize(out long journalFileSize);
        if (rc != ResultCode.OK) return rc;
        if (journalFileSize == 0)
            return DeleteJournal();

        Span<byte> header = stackalloc byte[JournalHeader.Size];
        rc = _jfd.Read(header, JournalHeader.Size, 0);
        if ((int)rc == IoErrShortRead)
            rc = ResultCode.Corrupt;
        if (rc != ResultCode.OK)
            return rc;

        if (header.IndexOfAnyExcept((byte)0) < 0)
        {
            _jfd.Dispose();
            _jfd = null;
            return ResultCode.OK;
        }

        if (!TryReadJournalHeader(header, out var journalNRec, out var journalDbSize, out var journalPageSize))
            return ResultCode.Corrupt;

        if (journalNRec <= 0)
        {
            return DeleteJournal();
        }

        if (journalPageSize != _pageSize)
        {
            _pageSize = journalPageSize;
            _pcache.SetPageSize((int)_pageSize);
        }

        if (_jfd.FileSize(out var fileSize) != ResultCode.OK)
            return ResultCode.Corrupt;

        if (fileSize < JournalHeader.Size)
            return ResultCode.Corrupt;

        int recSize = checked(8 + (int)_pageSize);
        long maxRecords = (fileSize - JournalHeader.Size) / recSize;
        if (journalNRec > maxRecords)
            return ResultCode.Corrupt;

        rc = ReadSuperJournalTrailer(_jfd, JournalHeader.Size + (long)journalNRec * recSize,
            fileSize, out string? superJournal);
        if (rc != ResultCode.OK) return rc;
        if (superJournal != null)
        {
            rc = _vfs.Access(superJournal, AccessType.Exists, out bool superJournalExists);
            if (rc != ResultCode.OK) return rc;
            if (!superJournalExists)
                return DeleteJournal();
        }

        if (journalDbSize > 0)
            _dbSize = journalDbSize;

        rc = ApplyJournalRecords(JournalHeader.Size, journalNRec, recSize, fileSize, _pageSize);
        if (rc != ResultCode.OK) return rc;
        Interlocked.Increment(ref _recoveries);
        rc = SyncDatabaseAfterPlayback();
        if (rc != ResultCode.OK) return rc;

        rc = DeleteJournal();
        return rc == ResultCode.OK ? DeleteSuperJournalIfUnreferenced(superJournal) : rc;
    }

    private ResultCode PlaybackJournal(bool wholeFile)
    {
        if (_jfd == null)
            return ResultCode.OK;

        if (_jfd.FileSize(out var fileSize) != ResultCode.OK)
            return ResultCode.Corrupt;

        if (fileSize < JournalHeader.Size)
            return ResultCode.Corrupt;

        Span<byte> header = stackalloc byte[JournalHeader.Size];
        var rc = _jfd.Read(header, JournalHeader.Size, 0);
        if ((int)rc == IoErrShortRead)
            rc = ResultCode.Corrupt;
        if (rc != ResultCode.OK)
            return rc;

        if (!TryReadJournalHeader(header, out var journalNRec, out _, out var journalPageSize))
            return ResultCode.Corrupt;

        int recSize = checked(8 + (int)journalPageSize);
        long maxRecords = (fileSize - JournalHeader.Size) / recSize;

        int recordsToReplay = journalNRec;
        if (recordsToReplay < 0 && _superJournalPath != null)
            recordsToReplay = (int)_nRec;
        else if (recordsToReplay < 0)
            recordsToReplay = (int)Math.Min(int.MaxValue, maxRecords);
        else if (recordsToReplay > maxRecords)
            recordsToReplay = (int)maxRecords;

        _ = wholeFile;
        return ApplyJournalRecords(JournalHeader.Size, recordsToReplay, recSize, fileSize, journalPageSize);
    }

    private ResultCode ApplyJournalRecords(long startOffset, int recordCount, int recordSize, long fileSize, uint pageSize)
    {
        if (recordCount <= 0)
            return ResultCode.OK;

        var rec = new byte[recordSize];
        long pos = startOffset;
        for (int i = 0; i < recordCount; i++)
        {
            if (pos + recordSize > fileSize)
                return ResultCode.Corrupt;

            var rc = _jfd!.Read(rec, recordSize, pos);
            if (rc != ResultCode.OK)
                return ResultCode.Corrupt;

            pos += recordSize;

            uint pgno = BinaryPrimitives.ReadUInt32BigEndian(rec);
            if (pgno == 0)
                return ResultCode.Corrupt;

            var pageData = rec.AsSpan(4, (int)pageSize);
            uint storedCksum = BinaryPrimitives.ReadUInt32BigEndian(rec.AsSpan((int)pageSize + 4));
            if (Checksum(pageData) != storedCksum)
                return ResultCode.Corrupt;

            var pg = _pcache.Fetch(pgno, create: true);
            if (pg == null) return ResultCode.NoMem;

            pageData.CopyTo(pg.Data);
            pg.Flags |= PageFlags.Loaded;
            _pcache.MakeClean(pg);
            _pcache.Release(pg);

            if (_fd != null)
            {
                long fileOff = ((long)pgno - 1) * pageSize;
                var wrc = _fd.Write(pageData, (int)pageSize, fileOff);
                if (wrc != ResultCode.OK)
                    return wrc;
            }
        }

        return ResultCode.OK;
    }

    private ResultCode PlaybackJournalSavepoint(PagerSavepoint sp)
    {
        if (sp.PageSnapshot != null)
        {
            _pcache.RestoreSnapshot(sp.PageSnapshot);
            _dbSize = sp.PageCount;
            return ResultCode.OK;
        }

        return PlaybackJournal(wholeFile: false);
    }

    private ResultCode ObtainLock(LockType type)
    {
        if (_memDb || _fd == null) return ResultCode.OK;
        if (_eLock >= type) return ResultCode.OK;

        long started = _busyTimeoutMs > 0 ? Stopwatch.GetTimestamp() : 0;
        int attempt = 0;
        while (true)
        {
            var rc = _fd.Lock(type);
            if (rc == ResultCode.OK)
            {
                _eLock = type;
                return ResultCode.OK;
            }
            if (rc != ResultCode.Busy) return rc;

            attempt++;
            Interlocked.Increment(ref _lockContentions);
            if (_xBusy != null)
            {
                if (!_xBusy(attempt)) return rc;
            }
            else
            {
                long waited = started == 0 ? 0 : LockWaitMilliseconds(started);
                if (started == 0 || waited >= _busyTimeoutMs)
                {
                    if (started != 0)
                        Interlocked.Add(ref _lockWaitMilliseconds, waited);
                    return rc;
                }
                int remaining = _busyTimeoutMs - (int)waited;
                Thread.Sleep(Math.Min(5, Math.Max(1, remaining)));
            }
        }
    }

    private static long LockWaitMilliseconds(long startedTimestamp)
        => (long)Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds;

    private void UnlockDb(LockType type)
    {
        if (_memDb || _fd == null) return;
        if (type == LockType.None)
        {
            _walReaderSnapshot?.Dispose();
            _walReaderSnapshot = null;
        }
        if (type < _eLock)
        {
            _fd.Unlock(type);
            _eLock = type;
        }
    }

    private static IO.SyncFlags SyncType(PagerFlags f)
    {
        var sync = (f & PagerFlags.SynchronousMask);
        if (sync >= PagerFlags.SynchronousFull || (f & PagerFlags.FullFsync) != 0)
            return IO.SyncFlags.Full;
        return IO.SyncFlags.Normal;
    }

    private static bool IsMagicValid(ReadOnlySpan<byte> magic)
    {
        ReadOnlySpan<byte> expected = "SatsaviDB v1.0"u8;
        if (magic.Length < expected.Length) return false;
        if (!magic.Slice(0, expected.Length).SequenceEqual(expected)) return false;
        for (int i = expected.Length; i < magic.Length; i++)
            if (magic[i] != 0) return false;
        return true;
    }

    private ResultCode ReadDatabaseHeaderState()
    {
        Span<byte> hdr = stackalloc byte[DbHeader.HeaderSize];
        var rc = ReadFileHeader(hdr);
        if (rc != ResultCode.OK)
            return rc;
        hdr.Slice(DbHeader.ChangeCounterOffset, DbFileVersionLength).CopyTo(_headerFileVersion);

        if (IsMagicValid(hdr.Slice(0, DbHeader.MagicLength)))
        {
            byte writeVersion = hdr[DbHeader.WriteVersionOffset];
            byte readVersion = hdr[DbHeader.ReadVersionOffset];
            if (writeVersion is not (1 or 2) || readVersion is not (1 or 2))
                return ResultCode.NotADb;

            uint schemaFormat = BinaryPrimitives.ReadUInt32BigEndian(
                hdr[DbHeader.SchemaFormatOffset..]);
            if (schemaFormat is < 1 or > FileFormatVersion.Current)
                return ResultCode.Corrupt;

            ushort pgsz = BinaryPrimitives.ReadUInt16BigEndian(hdr[DbHeader.PageSizeOffset..]);
            uint dbPageSize = pgsz == 1 ? DbHeader.MaxPageSize : pgsz;

            if (dbPageSize != _pageSize)
            {
                _pageSize = dbPageSize;
                _pcache.SetPageSize((int)_pageSize);
            }

            uint dbPages = BinaryPrimitives.ReadUInt32BigEndian(hdr[DbHeader.DbSizeOffset..]);
            if (dbPages > 0) _dbSize = dbPages;
            else ReadDbSize();
        }
        else
        {
            ReadDbSize();
        }

        return ResultCode.OK;
    }

    private bool TryReadJournalHeader(ReadOnlySpan<byte> header, out int nRec, out uint dbSize, out uint pageSize)
    {
        nRec = 0;
        dbSize = 0;
        pageSize = _pageSize;

        if (header.Length < JournalHeader.Size)
            return false;

        if (!header.Slice(0, JournalHeader.Magic.Length).SequenceEqual(JournalHeader.Magic))
            return false;

        nRec = BinaryPrimitives.ReadInt32BigEndian(header[JournalHeader.NRecOffset..]);
        dbSize = BinaryPrimitives.ReadUInt32BigEndian(header[JournalHeader.DbSizeOffset..]);
        pageSize = BinaryPrimitives.ReadUInt32BigEndian(header[JournalHeader.PageSizeOffset..]);

        return IsValidPageSize(pageSize);
    }

    private static bool IsValidPageSize(uint size)
        => size >= DbHeader.MinPageSize && size <= DbHeader.MaxPageSize && (size & (size - 1)) == 0;

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint c = 0;
        for (int i = 0; i < data.Length; i++) c += data[i];
        return c;
    }
}

internal enum SavepointOp { Begin, Release, Rollback }
