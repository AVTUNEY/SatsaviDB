using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SatsaviDB.IO;
using SatsaviDB.Types;

namespace SatsaviDB.Storage;

internal sealed partial class BTree
{
    private bool _statementSnapshotReady;
    private bool _writerCacheSafeForBegin;
    private bool _snapshotCacheRefreshRequired;

    public long WalSnapshotVersion => Bt?.Pager?.WalSnapshotVersion ?? 0;
    internal ulong WalSnapshotSequence => Bt?.Pager?.WalSnapshotSequence ?? 0;
    internal ulong WalPublishedSequence => Bt?.Pager?.WalPublishedSequence ?? 0;
    public int WalFrameCount => Bt?.Pager?.WalCallback() ?? 0;
    internal long CacheClearCount => Bt?.Pager?.CacheClearCount ?? 0;

    public ResultCode BeginTrans(int wrflag, out int pSchemaVersion)
    {
        pSchemaVersion = 0;
        var bt = Bt!;
        bool reuseWriterCache = wrflag != 0 && _writerCacheSafeForBegin;
        _writerCacheSafeForBegin = false;

        if (InTrans == TransactionState.Write ||
            (InTrans == TransactionState.Read && wrflag == 0))
        {
            return ResultCode.OK;
        }

        if (_statementSnapshotReady)
        {
            _statementSnapshotReady = false;
        }
        else
        {
            var walRefreshRc = RefreshReadSnapshot();
            if (walRefreshRc != ResultCode.OK) return walRefreshRc;
        }

        if ((bt.BtsFlags & BtSharedFlags.ReadOnly) != 0 && wrflag != 0)
            return ResultCode.ReadOnly;

        ResultCode rc;
        if (bt.InTransaction == TransactionState.None)
        {
            rc = bt.Pager!.SharedLock();
            if (rc != ResultCode.OK) return rc;
            if (bt.Pager.ConsumeSnapshotMovedDuringLock())
                InvalidateSnapshotCache();
        }

        if (wrflag != 0 && bt.InTransaction != TransactionState.Write)
        {
            rc = bt.Pager!.Begin(exclusive: wrflag > 1);
            if (rc != ResultCode.OK) return rc;

            rc = reuseWriterCache
                ? ResultCode.OK
                : RefreshReadSnapshot(forceCacheReload: true);
            if (rc != ResultCode.OK)
            {
                bt.Pager.Rollback();
                return rc;
            }
            bt.InTransaction = TransactionState.Write;
        }
        else if (bt.InTransaction == TransactionState.None)
        {
            bt.InTransaction = TransactionState.Read;
        }

        InTrans = wrflag != 0 ? TransactionState.Write : TransactionState.Read;
        bt.NTransaction++;

        if (bt.Page1 == null)
        {
            rc = LockBtree();
            if (rc != ResultCode.OK) return rc;
        }

        if (wrflag != 0 && bt.NPage == 0)
        {
            rc = InitDatabasePage();
            if (rc != ResultCode.OK) return rc;
        }

        if (bt.Page1?.Data != null)
            pSchemaVersion = (int)BinaryPrimitives.ReadUInt32BigEndian(
                bt.Page1.Data.AsSpan(DbHeader.SchemaCookieOffset));

        return ResultCode.OK;
    }

    public ResultCode RefreshReadSnapshot(bool forceCacheReload = false)
    {
        var bt = Bt!;
        if (bt.Pager!.IsMemdb)
            return ResultCode.OK;

        forceCacheReload |= _snapshotCacheRefreshRequired;

        long priorWalVersion = bt.Pager!.WalSnapshotVersion;
        ulong priorWalSequence = bt.Pager.WalSnapshotSequence;
        var rc = bt.Pager.RefreshWalSnapshot();
        if (rc != ResultCode.OK) return rc;
        bool versionChanged = bt.Pager.WalSnapshotVersion != priorWalVersion;
        bool sequenceChanged = bt.Pager.WalSnapshotSequence != priorWalSequence;
        if (!versionChanged && !sequenceChanged && !forceCacheReload)
            return ResultCode.OK;
        if (versionChanged || sequenceChanged || bt.Pager.UsesWal)
        {
            bt.Pager.PageCount(out int pageCount);
            bt.NPage = (uint)Math.Max(0, pageCount);
        }

        TripAllCursors((int)ResultCode.Abort, writeOnly: false);
        ReleasePage1(bt);
        bt.Page1 = null;
        bt.Pager.ClearCache();
        _snapshotCacheRefreshRequired = false;
        return ResultCode.OK;
    }

    private void InvalidateSnapshotCache()
    {
        var bt = Bt!;
        bt.Pager!.PageCount(out int pageCount);
        bt.NPage = (uint)Math.Max(0, pageCount);
        TripAllCursors((int)ResultCode.Abort, writeOnly: false);
        ReleasePage1(bt);
        bt.Page1 = null;
        bt.Pager.ClearCache();
    }

    private static void ReleasePage1(BtShared bt)
    {
        if (bt.Page1?.DbPage is { } page1)
            bt.Pager!.Unref(page1);
    }

    internal void RequireSnapshotCacheRefresh()
        => _snapshotCacheRefreshRequired = true;

    internal ResultCode PromotePendingWalCommits()
        => Bt?.Pager?.PromotePendingWalCommits() ?? ResultCode.OK;

    public ResultCode RefreshWriterSnapshot()
    {
        var rc = RefreshReadSnapshot();
        if (rc != ResultCode.OK) return rc;
        var bt = Bt!;
        long priorVersion = bt.Pager!.WalSnapshotVersion;
        ulong priorSequence = bt.Pager.WalSnapshotSequence;
        rc = bt.Pager!.RefreshWalWriterSnapshot();
        if (rc != ResultCode.OK) return rc;
        if (bt.Pager.WalSnapshotVersion == priorVersion &&
            bt.Pager.WalSnapshotSequence == priorSequence)
            return ResultCode.OK;
        uint priorPageCount = bt.NPage;
        bt.Pager.PageCount(out int pageCount);
        bt.NPage = (uint)Math.Max(0, pageCount);
        TripAllCursors((int)ResultCode.Abort, writeOnly: false);
        if (bt.NPage >= priorPageCount &&
            bt.Pager.TryInvalidateIncrementalWalPages(out bool pageOneChanged))
        {
            if (pageOneChanged)
            {
                ReleasePage1(bt);
                bt.Page1 = null;
                bt.Pager.InvalidateCachedPage(1);
            }
            return ResultCode.OK;
        }

        ReleasePage1(bt);
        bt.Page1 = null;
        bt.Pager.ClearCache();
        return ResultCode.OK;
    }

    internal void PrepareWriterBegin(bool cacheSafe)
        => _writerCacheSafeForBegin = cacheSafe;

    internal ResultCode RefreshWriterCacheBeforeBegin()
    {
        var bt = Bt!;
        if (_writerCacheSafeForBegin || !bt.Pager!.UsesWal ||
            bt.InTransaction != TransactionState.None)
            return ResultCode.OK;
        var rc = RefreshReadSnapshot(forceCacheReload: true);
        if (rc == ResultCode.OK)
            _writerCacheSafeForBegin = true;
        return rc;
    }

    internal void EndWriterTurn()
        => _writerCacheSafeForBegin = false;

    public ResultCode AcquireStatementSnapshot()
    {
        _statementSnapshotReady = false;
        ReleaseIdleWalReader();
        var rc = RefreshReadSnapshot();
        if (rc == ResultCode.OK)
            rc = AcquireStatementReadLock();
        if (rc == ResultCode.OK)
            _statementSnapshotReady = true;
        return rc;
    }

    internal void EndReadKeepingSnapshot()
    {
        if (InTrans != TransactionState.Read)
            return;
        var bt = Bt!;
        InTrans = TransactionState.None;
        bt.InTransaction = TransactionState.None;
        bt.NTransaction--;
        _statementSnapshotReady = true;
    }

    private void ReleaseIdleWalReader()
    {
        var bt = Bt!;
        if (bt.InTransaction == TransactionState.None && bt.Pager!.UsesWal)
            bt.Pager.ReleaseIdleReadSnapshot();
    }

    private ResultCode AcquireStatementReadLock()
    {
        var bt = Bt!;
        var pager = bt.Pager!;
        if (pager.IsMemdb || bt.InTransaction != TransactionState.None)
            return ResultCode.OK;
        var rc = pager.SharedLock();
        if (rc != ResultCode.OK) return rc;
        if (pager.ConsumeSnapshotMovedDuringLock())
            InvalidateSnapshotCache();
        return ResultCode.OK;
    }

    internal bool UsesWal => Bt?.Pager?.UsesWal == true;
    internal long ExternalChangeCount => Bt?.Pager?.ExternalChangeCount ?? 0;

    internal void ReleaseIdleReadSnapshot()
    {
        if (InTrans == TransactionState.None)
            Bt?.Pager?.ReleaseIdleReadSnapshot();
    }

    internal ResultCode ReadSchemaCookie(out uint cookie)
    {
        cookie = 0;
        var bt = Bt!;
        if (bt.Page1 == null)
        {
            var rc = LockBtree();
            if (rc != ResultCode.OK) return rc;
        }
        GetMeta(BTreeConstants.SchemaVersion, out cookie);
        return ResultCode.OK;
    }

    internal ResultCode ReadSchemaFormat(out uint schemaFormat)
    {
        schemaFormat = 0;
        var bt = Bt!;
        if (bt.Page1 == null)
        {
            var rc = LockBtree();
            if (rc != ResultCode.OK) return rc;
        }
        GetMeta(BTreeConstants.FileFormat, out schemaFormat);
        return ResultCode.OK;
    }

    public ResultCode CommitPhaseOne(string? superJournal)
        => Bt?.Pager?.CommitPhaseOne(superJournal, noSync: false) ?? ResultCode.OK;

    public ResultCode CommitPhaseTwo(int cleanup)
    {
        var bt = Bt!;
        var rc = bt.Pager?.CommitPhaseTwo() ?? ResultCode.OK;
        if (rc != ResultCode.OK) return rc;

        bt.InTransaction = TransactionState.None;
        bt.NTransaction -= (InTrans != TransactionState.None) ? 1 : 0;
        InTrans = TransactionState.None;
        bt.HasContent = null;
        return ResultCode.OK;
    }

    public ResultCode Commit()
    {
        var rc = CommitPhaseOne(null);
        if (rc == ResultCode.OK) rc = CommitPhaseTwo(0);
        return rc;
    }

    public ResultCode Rollback(int tripCode, int writeOnly)
    {
        var bt = Bt!;
        var rc = bt.Pager?.Rollback() ?? ResultCode.OK;
        bt.InTransaction = TransactionState.None;
        bt.NTransaction = 0;
        InTrans = TransactionState.None;
        TripAllCursors(tripCode, writeOnly != 0);
        if (bt.Pager?.IsMemdb == true)
        {
            ReleasePage1(bt);
            bt.Page1 = null;
            bt.Pager.PageCount(out int pageCount);
            bt.NPage = (uint)Math.Max(0, pageCount);
        }
        else if (bt.Pager?.UsesWal == true)
        {
            DiscardRolledBackWalPages(bt);
        }
        else if (bt.Pager != null)
        {
            bt.NPage = bt.Pager.ImageSize;
        }
        return rc;
    }

    private static void DiscardRolledBackWalPages(BtShared bt)
    {
        var pager = bt.Pager!;
        ReleasePage1(bt);
        bt.Page1 = null;
        pager.ClearCache();
        pager.PageCount(out int pageCount);
        bt.NPage = (uint)Math.Max(0, pageCount);
    }

    public ResultCode BeginStmt(int iStatement) => Bt?.Pager?.OpenSavepoint(iStatement) ?? ResultCode.OK;

    public int TxnState()
    {
        return InTrans switch
        {
            TransactionState.Write => (int)TransactionStatePublic.Write,
            TransactionState.Read => (int)TransactionStatePublic.Read,
            _ => (int)TransactionStatePublic.None,
        };
    }

    public bool IsInBackup => NBackup > 0;

    public ResultCode Savepoint(SavepointOp op, int iSavepoint)
        => Bt?.Pager?.Savepoint(op, iSavepoint) ?? ResultCode.OK;

    public ResultCode BeginSavepoint(string name)
        => Bt?.Pager?.BeginNamedSavepoint(name) ?? ResultCode.OK;

    public ResultCode RollbackSavepoint(string name)
        => Bt?.Pager?.RollbackNamedSavepoint(name) ?? ResultCode.OK;

    public ResultCode ReleaseSavepoint(string name)
        => Bt?.Pager?.ReleaseNamedSavepoint(name) ?? ResultCode.OK;

    public ResultCode Checkpoint(int mode, out int nLog, out int nCkpt)
        => Checkpoint(mode, out nLog, out nCkpt,
            Db is SatsaviConnection { OwnsWriterRole: true });

    internal ResultCode CheckpointWithOwnedWriter(int mode, out int nLog,
        out int nCkpt)
        => Checkpoint(mode, out nLog, out nCkpt, ownsWalWriter: true);

    private ResultCode Checkpoint(int mode, out int nLog, out int nCkpt,
        bool ownsWalWriter)
    {
        nLog = nCkpt = 0;
        if (Bt?.Pager == null) return ResultCode.OK;
        if (InTrans == TransactionState.Read &&
            Db is not SatsaviConnection { InExplicitTransaction: true })
        {
            var endReadRc = Commit();
            if (endReadRc != ResultCode.OK)
                return endReadRc;
        }
        ReleaseIdleReadSnapshot();
        var rc = Bt.Pager.Checkpoint(mode, out nLog, out nCkpt, ownsWalWriter);
        if (rc != ResultCode.OK) return rc;

        if (Bt.Page1?.DbPage != null)
            Bt.Pager.Unref(Bt.Page1.DbPage);
        Bt.Page1 = null;
        Bt.Pager.ClearCache();
        return ResultCode.OK;
    }

    public ResultCode BackupTo(
        string destinationPath,
        IProgress<SatsaviBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => Bt?.Pager?.BackupTo(destinationPath, progress, cancellationToken) ?? ResultCode.Misuse;

    public int GetJournalMode()
        => Bt?.Pager?.GetJournalMode() ?? (int)JournalMode.Delete;

    public ResultCode SetJournalMode(int mode, out int actualMode)
    {
        actualMode = GetJournalMode();
        if (Bt?.Pager == null) return ResultCode.OK;

        if (mode == actualMode)
            return ResultCode.OK;

        if (mode == (int)JournalMode.Wal)
        {
            if (InTrans == TransactionState.None)
            {
                var initRc = BeginTrans(1, out _);
                if (initRc != ResultCode.OK) return initRc;

                initRc = Commit();
                if (initRc != ResultCode.OK) return initRc;
            }

            var rc = Bt.Pager.OpenWal(out var isOpen);
            if (rc != ResultCode.OK) return rc;
            if (!isOpen) return ResultCode.OK;
        }
        else if (actualMode == (int)JournalMode.Wal)
        {
            if (InTrans == TransactionState.Write ||
                Db is SatsaviConnection { InExplicitTransaction: true })
                return ResultCode.Error;
            if (InTrans == TransactionState.Read)
            {
                var endReadRc = Commit();
                if (endReadRc != ResultCode.OK) return endReadRc;
            }
            ReleaseIdleReadSnapshot();
            TripAllCursors((int)ResultCode.Abort, writeOnly: false);
            var rc = Bt.Pager.LeaveWal();
            if (rc != ResultCode.OK) return rc;
            if (Bt.Page1?.DbPage != null)
                Bt.Pager.Unref(Bt.Page1.DbPage);
            Bt.Page1 = null;
            Bt.Pager.ClearCache();
        }

        actualMode = Bt.Pager.SetJournalMode(mode);
        return ResultCode.OK;
    }
}
