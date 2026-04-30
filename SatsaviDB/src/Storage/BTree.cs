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
    public static ResultCode Open(
        IVirtualFileSystem vfs,
        string filename,
        object? db,
        out BTree? btree,
        int flags,
        int vfsFlags)
    {
        btree = null;

        bool memDb = (flags & BTreeConstants.Memory) != 0;
        bool noJrn = (flags & BTreeConstants.OmitJournal) != 0;

        var pagerFlags = memDb ? OpenFlags.Memory :
                         (vfsFlags & (int)OpenFlags.ReadOnly) != 0 ? OpenFlags.ReadOnly :
                         OpenFlags.ReadWrite | OpenFlags.Create;

        var rc = Pager.Open(vfs, filename, 0, pagerFlags, null, out var pager);
        if (rc != ResultCode.OK) return rc;

        var bt = new BtShared
        {
            Pager = pager,
            OpenFlags = (OpenFlags)flags,
        };
        if (memDb || noJrn)
            bt.BtsFlags |= BtSharedFlags.NoWal;

        var b = new BTree
        {
            Db = db,
            Bt = bt,
        };
        b.Lock.Btree = b;
        b.Lock.ITable = 1;

        btree = b;
        return ResultCode.OK;
    }

    public ResultCode Close()
    {

        var cur = Bt?.Cursors;
        while (cur != null)
        {
            var next = cur.Next;
            cur.EState = CursorState.Fault;
            cur.SkipNext = (int)ResultCode.Error;
            cur = next;
        }
        if (Bt?.Page1 != null)
            Bt.Page1.DbPage?.Let(p => Bt.Pager?.Unref(p));
        Bt?.Pager?.Close();
        return ResultCode.OK;
    }

    public ResultCode SetPageSize(int pageSize, int reserve, int fix)
    {
        var bt = Bt!;
        if ((bt.BtsFlags & BtSharedFlags.PageSizeFixed) != 0) return ResultCode.ReadOnly;
        if (pageSize < (int)DbHeader.MinPageSize || pageSize > (int)DbHeader.MaxPageSize)
            return ResultCode.Misuse;
        var pgsz = (uint)pageSize;
        var rc = bt.Pager!.SetPageSize(ref pgsz, reserve);
        bt.PageSize = pgsz;
        bt.UsableSize = pgsz - (uint)(reserve < 0 ? 0 : reserve);
        return rc;
    }

    public int GetPageSize()
    {
        var sz = Bt?.PageSize ?? 0;
        return (int)(sz != 0 ? sz : DbHeader.DefaultPageSize);
    }
    public int GetRequestedReserve() => 0;
    public int GetReserveNoMutex() => 0;

    public void SetCacheSize(int n) => Bt?.Pager?.SetCacheSize(n);
    public int SetSpillSize(int n) => Bt?.Pager?.SetSpillSize(n) ?? 0;

    public ResultCode SetPagerFlags(uint flags)
    {
        Bt?.Pager?.SetFlags(flags);
        return ResultCode.OK;
    }

    public uint MaxPageCount(uint mxPage) => Bt?.Pager?.MaxPageCount(mxPage) ?? 0;

    public ResultCode SetAutoVacuum(int mode)
    {
        if (Bt == null) return ResultCode.OK;
        Bt.AutoVacuum = mode > 0;
        Bt.IncrVacuum = mode == 2;
        return ResultCode.OK;
    }
    public int GetAutoVacuum() => Bt == null ? 0 : Bt.IncrVacuum ? 2 : Bt.AutoVacuum ? 1 : 0;

    public int SecureDelete(int flag)
    {
        if (Bt == null) return 0;
        if (flag > 0) Bt.BtsFlags |= BtSharedFlags.SecureDelete;
        else if (flag == 0) Bt.BtsFlags &= ~BtSharedFlags.SecureDelete;
        return (Bt.BtsFlags & BtSharedFlags.SecureDelete) != 0 ? 1 : 0;
    }

    public bool IsReadonly => (Bt?.BtsFlags & BtSharedFlags.ReadOnly) != 0;

    public Schema? GetSchema(int alloc)
    {
        if (Bt == null) return null;
        if (Bt.BtSchema == null && alloc != 0)
            Bt.BtSchema = new Schema();
        return Bt.BtSchema;
    }

    public bool SchemaLocked() => false;

    public ResultCode BeginTrans(int wrflag, out int pSchemaVersion)
    {
        pSchemaVersion = 0;
        var bt = Bt!;

        if (InTrans == TransactionState.Write ||
            (InTrans == TransactionState.Read && wrflag == 0))
            return ResultCode.OK;

        if ((bt.BtsFlags & BtSharedFlags.ReadOnly) != 0 && wrflag != 0)
            return ResultCode.ReadOnly;

        ResultCode rc;
        if (bt.InTransaction == TransactionState.None)
        {
            rc = bt.Pager!.SharedLock();
            if (rc != ResultCode.OK) return rc;
        }

        if (wrflag != 0 && bt.InTransaction != TransactionState.Write)
        {
            rc = bt.Pager!.Begin(exclusive: wrflag > 1);
            if (rc != ResultCode.OK) return rc;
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
        return rc;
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
    {
        nLog = nCkpt = 0;
        if (Bt?.Pager == null) return ResultCode.OK;
        return Bt.Pager.Checkpoint(mode, out nLog, out nCkpt);
    }

    public ResultCode CreateTable(out uint rootPage, int flags)
    {
        rootPage = 0;
        var bt = Bt!;
        if (bt.Pager == null) return ResultCode.Error;

        var rc = AllocatePage(out var page, out uint pgno);
        if (rc != ResultCode.OK) return rc;

        InitPage(page!, (flags & BTreeConstants.IntKey) != 0
            ? (byte)(PageTypeFlags.IntKey | PageTypeFlags.Leaf | PageTypeFlags.LeafData)
            : (byte)(PageTypeFlags.ZeroData | PageTypeFlags.Leaf));

        var writeRc = bt.Pager.Write(page!.DbPage!);
        bt.Pager.Unref(page.DbPage!);
        if (writeRc != ResultCode.OK) return writeRc;

        rootPage = pgno;
        return ResultCode.OK;
    }

    public ResultCode DropTable(uint tableRoot, out int moved)
    {
        moved = 0;

        return ClearTable(tableRoot, out _);
    }

    public ResultCode ClearTable(uint tableRoot, out long nChange)
    {
        nChange = 0;
        var bt = Bt!;
        if (bt.Page1 == null || bt.Pager == null) return ResultCode.Error;

        var rc = OpenCursor(out var cur, tableRoot, wrFlag: true, keyInfo: null);
        if (rc != ResultCode.OK) return rc;

        rc = cur!.First(out _);
        while (rc == ResultCode.OK && cur.EState == CursorState.Valid)
        {
            rc = cur.Delete(0);
            nChange++;
        }
        cur.Close();
        return rc == ResultCode.OK || rc == ResultCode.Done ? ResultCode.OK : rc;
    }

    public ResultCode TripAllCursors(int errCode, bool writeOnly)
    {
        var cur = Bt?.Cursors;
        while (cur != null)
        {
            if (!writeOnly || (cur.CurFlags & CursorFlags.Write) != 0)
            {
                cur.EState = CursorState.Fault;
                cur.SkipNext = errCode;
                ReleasePage(cur.PPage);
                cur.PPage = null;
                for (int i = 0; i < cur.IPage; i++)
                {
                    ReleasePage(cur.ApPage[i]);
                    cur.ApPage[i] = null;
                }
                cur.IPage = -1;
            }
            cur = cur.Next;
        }
        return ResultCode.OK;
    }

    public void GetMeta(int idx, out uint value)
    {
        value = 0;
        var bt = Bt!;
        if (bt.Page1?.Data == null) return;
        if (idx == BTreeConstants.DataVersion)
        {
            value = bt.Pager?.DataVersion() ?? 0;
            return;
        }
        int offset = 36 + idx * 4;
        if (offset + 4 > bt.Page1.Data.Length) return;
        value = BinaryPrimitives.ReadUInt32BigEndian(bt.Page1.Data.AsSpan(offset));
    }

    public ResultCode UpdateMeta(int idx, uint value)
    {
        var bt = Bt!;
        if (bt.Page1?.DbPage == null || bt.Pager == null) return ResultCode.Error;
        var rc = bt.Pager.Write(bt.Page1.DbPage);
        if (rc != ResultCode.OK) return rc;
        int offset = 36 + idx * 4;
        BinaryPrimitives.WriteUInt32BigEndian(bt.Page1.Data!.AsSpan(offset), value);
        return ResultCode.OK;
    }

    public ResultCode NewDb()
    {
        var bt = Bt!;
        if (bt.NPage > 0) return ResultCode.OK;
        return InitDatabasePage();
    }

    public ResultCode OpenCursor(out BtCursor? cursor, uint rootPage, bool wrFlag, KeyInfo? keyInfo, BtCursorPool? pool = null)
    {
        cursor = null;
        var bt = Bt!;

        if (wrFlag && (bt.BtsFlags & BtSharedFlags.ReadOnly) != 0)
            return ResultCode.ReadOnly;

        if (bt.Pager == null) return ResultCode.Error;

        var cur = pool?.Rent() ?? new BtCursor();
        cur.Pbtree = this;
        cur.Bt = bt;
        cur.PgnoRoot = rootPage;
        cur.PKeyInfo = keyInfo;
        cur.CurIntKey = false;
        if (wrFlag) cur.CurFlags |= CursorFlags.Write;

        cur.Next = bt.Cursors;
        bt.Cursors = cur;

        cur.IPage = -1;
        var rc = MoveToRoot(cur);
        if (rc != ResultCode.OK && rc != ResultCode.Empty)
        {

            bt.Cursors = cur.Next;
            return rc;
        }

        cursor = cur;
        return ResultCode.OK;
    }

    public string GetFilename() => Bt?.Pager?.Filename ?? "";
    public string GetJournalname() => Bt?.Pager?.Journalname ?? "";

    public ResultCode CopyFile(BTree src) => ResultCode.OK;

    public ResultCode IntegrityCheck(uint[] roots, int maxErr, out int nErr, out string? msg)
    {
        nErr = 0; msg = null;
        return ResultCode.OK;
    }

    public ResultCode SetVersion(int version) => ResultCode.OK;

    public uint LastPage() => Bt?.NPage ?? 0;

    public static long RowCountEst(BtCursor cur)
    {
        if (cur.PPage == null) return 0;
        return cur.PPage.NCell;
    }

    public ulong SeekCount;

    private ResultCode LockBtree()
    {
        var bt = Bt!;
        if (bt.Page1 != null) return ResultCode.OK;

        var rc = bt.Pager!.Get(1, out var dbPage);
        if (rc != ResultCode.OK) return rc;

        var page = new MemPage
        {
            Bt = bt,
            Data = Pager.GetData(dbPage!),
            DbPage = dbPage,
            Pgno = 1,
            HdrOffset = DbHeader.HeaderSize,
        };
        bt.Page1 = page;

        if (page.Data != null && page.Data.Length >= DbHeader.HeaderSize)
        {
            ReadOnlySpan<byte> expected = "SatsaviDB v1.0"u8;
            var magicSpan = page.Data.AsSpan(0, DbHeader.MagicLength);
            bool magicOk = magicSpan.Length >= expected.Length
                && magicSpan.Slice(0, expected.Length).SequenceEqual(expected);
            if (magicOk)
            {
                for (int i = expected.Length; i < magicSpan.Length; i++)
                    if (magicSpan[i] != 0) { magicOk = false; break; }
            }

            if (!magicOk)
            {

                if (InTrans == TransactionState.Write)
                    return InitDatabasePage();
                return ResultCode.NotADb;
            }

            ushort pgsz = BinaryPrimitives.ReadUInt16BigEndian(page.Data.AsSpan(DbHeader.PageSizeOffset));
            bt.PageSize = pgsz == 1 ? DbHeader.MaxPageSize : pgsz;
            bt.UsableSize = bt.PageSize - page.Data[DbHeader.ReservedSpaceOffset];
            bt.NPage = BinaryPrimitives.ReadUInt32BigEndian(page.Data.AsSpan(DbHeader.DbSizeOffset));
            if (bt.NPage == 0)
            {
                bt.Pager!.PageCount(out int n);
                bt.NPage = (uint)n;
            }

            ComputeLocalLimits(bt);
        }

        return ResultCode.OK;
    }

    private ResultCode InitDatabasePage()
    {
        var bt = Bt!;
        var rc = bt.Pager!.Get(1, out var dbPage, PagerGetFlags.NoContent);
        if (rc != ResultCode.OK) return rc;

        rc = bt.Pager.Write(dbPage!);
        if (rc != ResultCode.OK) { bt.Pager.Unref(dbPage!); return rc; }

        var data = Pager.GetData(dbPage!);


        Array.Clear(data, 0, DbHeader.HeaderSize);

        System.Text.Encoding.ASCII.GetBytes(DbHeader.MagicString).AsSpan().CopyTo(data.AsSpan());
        data[15] = 0;

        uint pgsz = bt.PageSize == 0 ? DbHeader.DefaultPageSize : bt.PageSize;
        bt.PageSize = pgsz;
        bt.UsableSize = pgsz;

        var storedPgsz = pgsz == DbHeader.MaxPageSize ? (ushort)1 : (ushort)pgsz;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(DbHeader.PageSizeOffset), storedPgsz);
        data[DbHeader.WriteVersionOffset] = 1;
        data[DbHeader.ReadVersionOffset] = 1;
        data[DbHeader.ReservedSpaceOffset] = 0;
        data[DbHeader.MaxEmbeddedFracOffset] = 64;
        data[DbHeader.MinEmbeddedFracOffset] = 32;
        data[DbHeader.MinLeafFracOffset] = 32;
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(DbHeader.ChangeCounterOffset), 1);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(DbHeader.DbSizeOffset), 1);

        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(DbHeader.SchemaFormatOffset), 4);

        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(DbHeader.TextEncodingOffset), 1);

        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(DbHeader.SatsaviVersionOffset), 3046000);

        int bodyOffset = DbHeader.HeaderSize;
        data[bodyOffset] = (byte)(PageTypeFlags.IntKey | PageTypeFlags.Leaf | PageTypeFlags.LeafData);

        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(bodyOffset + 1), 0);

        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(bodyOffset + 3), 0);

        var contentStart = (ushort)(pgsz == DbHeader.MaxPageSize ? 0 : pgsz);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(bodyOffset + 5), contentStart);

        data[bodyOffset + 7] = 0;

        var page = new MemPage
        {
            Bt = bt,
            Data = data,
            DbPage = dbPage,
            Pgno = 1,
            HdrOffset = DbHeader.HeaderSize,
            IsInit = true,
            IntKey = true,
            IntKeyLeaf = true,
            Leaf = true,
            NCell = 0,
            NFree = (int)(pgsz - bodyOffset - 8),
        };
        bt.Page1 = page;
        bt.NPage = 1;
        ComputeLocalLimits(bt);
        return ResultCode.OK;
    }

    private static void ComputeLocalLimits(BtShared bt)
    {
        uint usable = bt.UsableSize;
        bt.MaxLocal = (ushort)((usable - 12) * 64 / 255 - 23);
        bt.MinLocal = (ushort)((usable - 12) * 32 / 255 - 23);
        bt.MaxLeaf = (ushort)(usable - 35);
        bt.MinLeaf = (ushort)((usable - 12) * 32 / 255 - 23);
    }

    private ResultCode AllocatePage(out MemPage? page, out uint pgno)
    {
        page = null;
        pgno = 0;
        var bt = Bt!;

        bt.NPage++;
        pgno = bt.NPage;

        var rc = bt.Pager!.Get(pgno, out var dbPage, PagerGetFlags.NoContent);
        if (rc != ResultCode.OK) { bt.NPage--; return rc; }

        rc = bt.Pager.Write(dbPage!);
        if (rc != ResultCode.OK) { bt.Pager.Unref(dbPage!); bt.NPage--; return rc; }

        page = new MemPage
        {
            Bt = bt,
            Data = Pager.GetData(dbPage!),
            DbPage = dbPage,
            Pgno = pgno,
            HdrOffset = pgno == 1 ? (byte)DbHeader.HeaderSize : (byte)0,
        };
        return ResultCode.OK;
    }

    private static void InitPage(MemPage page, byte flags)
    {
        page.Flags = (PageTypeFlags)flags;
        page.Leaf = (flags & (byte)PageTypeFlags.Leaf) != 0;
        page.IntKey = (flags & (byte)PageTypeFlags.IntKey) != 0;
        page.IntKeyLeaf = page.IntKey && page.Leaf;
        page.NCell = 0;
        page.IsInit = true;
        if (page.Data == null) return;

        int hdr = page.HdrOffset;
        page.Data[hdr] = flags;
        BinaryPrimitives.WriteUInt16BigEndian(page.Data.AsSpan(hdr + 1), 0);
        BinaryPrimitives.WriteUInt16BigEndian(page.Data.AsSpan(hdr + 3), 0);
        uint usable = page.Bt?.UsableSize ?? (uint)(page.Data.Length);
        var contentStart = (ushort)(usable == 65536 ? 0 : usable);
        BinaryPrimitives.WriteUInt16BigEndian(page.Data.AsSpan(hdr + 5), contentStart);
        page.Data[hdr + 7] = 0;
        if (!page.Leaf)
            BinaryPrimitives.WriteUInt32BigEndian(page.Data.AsSpan(hdr + 8), 0);

        page.CellOffset = (ushort)(hdr + (page.Leaf ? 8 : 12));
        page.ChildPtrSize = page.Leaf ? (byte)0 : (byte)4;
    }

    private static ResultCode ParsePage(MemPage page)
    {
        if (page.IsInit) return ResultCode.OK;
        var data = page.Data!;
        int hdr = page.HdrOffset;

        page.Flags = (PageTypeFlags)data[hdr];
        page.Leaf = (page.Flags & PageTypeFlags.Leaf) != 0;
        page.IntKey = (page.Flags & PageTypeFlags.IntKey) != 0;
        page.IntKeyLeaf = page.IntKey && page.Leaf;
        page.ChildPtrSize = page.Leaf ? (byte)0 : (byte)4;
        page.HdrOffset = page.Pgno == 1 ? (byte)DbHeader.HeaderSize : (byte)0;
        hdr = page.HdrOffset;

        page.NCell = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(hdr + 3));
        page.CellOffset = (ushort)(hdr + (page.Leaf ? 8 : 12));
        page.MaskPage = (ushort)((page.Bt?.PageSize ?? (uint)data.Length) - 1);

        uint usable = page.Bt?.UsableSize ?? (uint)data.Length;

        if (page.IntKey)
        {
            page.MaxLocal = (ushort)(page.Bt?.MaxLeaf ?? (usable - 35));
            page.MinLocal = (ushort)(page.Bt?.MinLeaf ?? (usable * 32 / 255 - 23));
        }
        else
        {
            page.MaxLocal = (ushort)(page.Bt?.MaxLocal ?? (usable * 64 / 255 - 23));
            page.MinLocal = (ushort)(page.Bt?.MinLocal ?? (usable * 32 / 255 - 23));
        }

        page.IsInit = true;
        return ResultCode.OK;
    }

    private ResultCode GetPage(uint pgno, out MemPage? page, bool noContent = false)
    {
        page = null;
        var bt = Bt!;
        var flags = noContent ? PagerGetFlags.NoContent : PagerGetFlags.None;
        var rc = bt.Pager!.Get(pgno, out var dbPage, flags);
        if (rc != ResultCode.OK) return rc;

        var mp = dbPage!.BtPageHelper as MemPage ?? new MemPage();
        mp.Bt = bt;
        mp.Data = Pager.GetData(dbPage);
        mp.DbPage = dbPage;
        mp.Pgno = pgno;
        mp.HdrOffset = pgno == 1 ? (byte)DbHeader.HeaderSize : (byte)0;
        mp.IsInit = false;
        ParsePage(mp);
        dbPage.BtPageHelper = mp;
        page = mp;
        return ResultCode.OK;
    }

    internal void ReleasePage(MemPage? page)
    {
        if (page?.DbPage != null)
            Bt?.Pager?.Unref(page.DbPage);
    }

    private ResultCode MoveToRoot(BtCursor cur)
    {
        ReleasePage(cur.PPage);
        cur.PPage = null;
        for (int i = 0; i < cur.IPage; i++) ReleasePage(cur.ApPage[i]);
        cur.IPage = -1;
        cur.Ix = 0;

        if (cur.PgnoRoot == 0)
        {
            cur.EState = CursorState.Invalid;
            return ResultCode.Empty;
        }

        var rc = GetPage(cur.PgnoRoot, out var page);
        if (rc != ResultCode.OK) return rc;

        cur.PPage = page;
        cur.Ix = 0;
        cur.IPage = 0;
        cur.CurIntKey = page!.IntKey;
        cur.EState = page.NCell > 0 ? CursorState.Valid : CursorState.Invalid;
        return cur.EState == CursorState.Invalid ? ResultCode.Empty : ResultCode.OK;
    }

    private ResultCode MoveToChild(BtCursor cur, uint pgno)
    {
        if (cur.IPage >= BTreeConstants.MaxDepth - 2) return ResultCode.Corrupt;

        cur.ApPage[cur.IPage] = cur.PPage;
        cur.AiIdx[cur.IPage] = cur.Ix;
        cur.IPage++;

        var rc = GetPage(pgno, out var child);
        if (rc != ResultCode.OK) { cur.IPage--; return rc; }

        cur.PPage = child;
        cur.Ix = 0;
        cur.EState = child!.NCell > 0 ? CursorState.Valid : CursorState.Invalid;
        return ResultCode.OK;
    }

    private ResultCode MoveToParent(BtCursor cur)
    {
        if (cur.IPage <= 0) return ResultCode.Internal;
        ReleasePage(cur.PPage);
        cur.IPage--;
        cur.PPage = cur.ApPage[cur.IPage];
        cur.Ix = cur.AiIdx[cur.IPage];
        cur.EState = CursorState.Valid;
        return ResultCode.OK;
    }

    private static CellInfo ParseCell(MemPage page, int cellOffset)
    {
        var data = page.Data!;
        var ci = new CellInfo();
        int pos = cellOffset;

        if (!page.Leaf)
        {
            pos += 4;
        }

        if (page.IntKey)
        {
            if (page.Leaf)
            {

                (uint nPayload, int nb) = ReadVarInt(data, pos); pos += nb;
                (long key, nb) = ReadVarIntSigned(data, pos); pos += nb;
                ci.NKey = key;
                ci.NPayload = nPayload;
            }
            else
            {

                (long key, int nb) = ReadVarIntSigned(data, pos); pos += nb;
                ci.NKey = key;
                ci.NPayload = 0;
            }
        }
        else
        {

            (uint nPayload, int nb) = ReadVarInt(data, pos); pos += nb;
            ci.NKey = nPayload;
            ci.NPayload = nPayload;
        }

        ci.PayloadOffset = pos - cellOffset;

        uint maxLocal = page.MaxLocal;
        uint minLocal = page.MinLocal;
        uint usable = page.Bt?.UsableSize ?? (uint)data.Length;

        if (ci.NPayload <= maxLocal)
        {
            ci.NLocal = (ushort)ci.NPayload;
            ci.NSize = (ushort)(pos + ci.NLocal - cellOffset);
        }
        else
        {
            uint minV = minLocal + ((ci.NPayload - minLocal) % (usable - 4));
            ci.NLocal = (ushort)(minV <= maxLocal ? minV : minLocal);
            ci.NSize = (ushort)(pos + ci.NLocal + 4 - cellOffset);
        }

        return ci;
    }

    private static int GetCellOffset(MemPage page, int i)
    {
        int idx = page.CellOffset + i * 2;
        return BinaryPrimitives.ReadUInt16BigEndian(page.Data!.AsSpan(idx));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static (uint value, int bytesConsumed) ReadVarInt(byte[] data, int pos)
    {
        byte b0 = data[pos];
        if (b0 < 0x80) return (b0, 1);
        return ReadVarIntSlow(data, pos);
    }

    private static (uint value, int bytesConsumed) ReadVarIntSlow(byte[] data, int pos)
    {
        ulong v = 0;
        int n = 0;
        for (; n < 9; n++)
        {
            byte b = data[pos + n];
            if (n < 8)
            {
                v = (v << 7) | (byte)(b & 0x7f);
                if ((b & 0x80) == 0) { n++; break; }
            }
            else
            {
                v = (v << 8) | b;
                n++;
                break;
            }
        }
        return ((uint)v, n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int ReadVarInt(ReadOnlySpan<byte> data, int pos, out uint value)
    {
        byte b0 = data[pos];
        if (b0 < 0x80) { value = b0; return 1; }
        return ReadVarIntSlowSpan(data, pos, out value);
    }

    private static int ReadVarIntSlowSpan(ReadOnlySpan<byte> data, int pos, out uint value)
    {
        ulong v = 0;
        int n = 0;
        for (; n < 9; n++)
        {
            byte b = data[pos + n];
            if (n < 8)
            {
                v = (v << 7) | (byte)(b & 0x7f);
                if ((b & 0x80) == 0) { n++; break; }
            }
            else
            {
                v = (v << 8) | b;
                n++;
                break;
            }
        }
        value = (uint)v;
        return n;
    }

    private static (long value, int bytesConsumed) ReadVarIntSigned(byte[] data, int pos)
    {
        var (uv, n) = ReadVarInt(data, pos);
        return ((long)uv, n);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long ReadCellIntKey(MemPage page, int cellOffset)
    {
        var data = page.Data!;
        int pos = cellOffset;
        if (!page.Leaf) pos += 4;
        if (page.Leaf)
        {
            byte b0 = data[pos];
            if (b0 < 0x80) { pos += 1; }
            else { var (_, nb) = ReadVarIntSlow(data, pos); pos += nb; }
        }
        byte k0 = data[pos];
        if (k0 < 0x80) return k0;
        var (uv, n) = ReadVarIntSlow(data, pos);
        return (long)uv;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteVarInt(Span<byte> buf, ulong v)
    {
        if (v <= 0x7f) { buf[0] = (byte)v; return 1; }
        if (v <= 0x3fff) { buf[0] = (byte)((v >> 7) | 0x80); buf[1] = (byte)(v & 0x7f); return 2; }

        Span<byte> tmp = stackalloc byte[9];
        int n = 0;
        while (v > 0 && n < 9)
        {
            tmp[n++] = (byte)(v & (ulong)(n < 9 ? 0x7f : 0xff));
            v >>= 7;
        }
        for (int i = n - 1; i >= 0; i--)
        {
            buf[n - 1 - i] = (byte)(tmp[i] | (i > 0 ? 0x80 : 0));
        }
        return n;
    }

}

internal static class BtCursorExt
{
    private static ResultCode DescendToLeftmost(BTree owner, BtCursor cur, int childIdx)
    {
        cur.Ix = (ushort)childIdx;
        var rc = owner.MoveToChildPub(cur, GetChildPgno(cur.PPage!, childIdx));
        if (rc != ResultCode.OK) return rc;

        while (!cur.PPage!.Leaf)
        {
            rc = owner.MoveToChildPub(cur, GetChildPgno(cur.PPage, 0));
            if (rc != ResultCode.OK) return rc;
        }

        cur.Ix = 0;
        return ResultCode.OK;
    }

    private static ResultCode DescendToRightmost(BTree owner, BtCursor cur, int childIdx)
    {
        cur.Ix = (ushort)childIdx;
        var rc = owner.MoveToChildPub(cur, GetChildPgno(cur.PPage!, childIdx));
        if (rc != ResultCode.OK) return rc;

        while (!cur.PPage!.Leaf)
        {
            int n = cur.PPage.NCell;
            uint childPgno = n > 0 ? GetChildPgno(cur.PPage, n) : GetRightChild(cur.PPage);
            cur.Ix = (ushort)n;
            rc = owner.MoveToChildPub(cur, childPgno);
            if (rc != ResultCode.OK) return rc;
        }

        cur.Ix = (ushort)(cur.PPage!.NCell > 0 ? cur.PPage.NCell - 1 : 0);
        return ResultCode.OK;
    }


    public static ResultCode First(this BtCursor cur, out int pRes)
    {
        pRes = 1;
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;

        var owner = cur.Pbtree!;
        var rc = owner.MoveToRootPub(cur);
        if (rc == ResultCode.Empty) return ResultCode.OK;
        if (rc != ResultCode.OK) return rc;

        while (!cur.PPage!.Leaf)
        {

            uint childPgno = GetChildPgno(cur.PPage, 0);
            rc = owner.MoveToChildPub(cur, childPgno);
            if (rc != ResultCode.OK) return rc;
        }

        cur.Ix = 0;
        cur.EState = cur.PPage!.NCell > 0 ? CursorState.Valid : CursorState.Invalid;
        pRes = cur.EState == CursorState.Valid ? 0 : 1;
        return ResultCode.OK;
    }

    public static ResultCode Last(this BtCursor cur, out int pRes)
    {
        pRes = 1;
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;

        var owner = cur.Pbtree!;
        var rc = owner.MoveToRootPub(cur);
        if (rc == ResultCode.Empty) return ResultCode.OK;
        if (rc != ResultCode.OK) return rc;

        while (!cur.PPage!.Leaf)
        {
            int n = cur.PPage.NCell;
            uint childPgno = n > 0
                ? GetChildPgno(cur.PPage, n)
                : GetRightChild(cur.PPage);
            cur.Ix = (ushort)n;
            rc = owner.MoveToChildPub(cur, childPgno);
            if (rc != ResultCode.OK) return rc;
        }

        cur.Ix = (ushort)(cur.PPage!.NCell > 0 ? cur.PPage.NCell - 1 : 0);
        cur.EState = cur.PPage.NCell > 0 ? CursorState.Valid : CursorState.Invalid;
        pRes = cur.EState == CursorState.Valid ? 0 : 1;
        return ResultCode.OK;
    }

    public static ResultCode Next(this BtCursor cur, int flags)
    {
        if (cur.EState == CursorState.Invalid) return ResultCode.OK;
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;

        var owner = cur.Pbtree!;
        var page = cur.PPage!;

        if (page.Leaf)
        {
            cur.Ix++;
            if (cur.Ix >= page.NCell)
            {
                while (cur.IPage > 0)
                {
                    owner.MoveToParentPub(cur);
                    if (cur.Ix < cur.PPage!.NCell)
                    {
                        var rc = DescendToLeftmost(owner, cur, cur.Ix + 1);
                        if (rc != ResultCode.OK) return rc;
                        goto found;
                    }
                }
                cur.EState = CursorState.Invalid;
                return ResultCode.OK;
            }
        }
        else
        {
            var rc = DescendToLeftmost(owner, cur, cur.Ix + 1);
            if (rc != ResultCode.OK) return rc;
        }

    found:
        cur.EState = CursorState.Valid;
        return ResultCode.OK;
    }

    public static ResultCode Previous(this BtCursor cur, int flags)
    {
        if (cur.EState == CursorState.Invalid) return ResultCode.OK;
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;

        var owner = cur.Pbtree!;

        if (cur.PPage!.Leaf)
        {
            if (cur.Ix == 0)
            {
                while (cur.IPage > 0)
                {
                    owner.MoveToParentPub(cur);
                    if (cur.Ix > 0)
                    {
                        var rc = DescendToRightmost(owner, cur, cur.Ix - 1);
                        if (rc != ResultCode.OK) return rc;
                        goto found;
                    }
                }
                cur.EState = CursorState.Invalid;
                return ResultCode.OK;
            }
            cur.Ix--;
        }
        else
        {
            var rc = DescendToRightmost(owner, cur, cur.Ix);
            if (rc != ResultCode.OK) return rc;
        }

    found:
        cur.EState = cur.PPage!.NCell > 0 ? CursorState.Valid : CursorState.Invalid;
        return ResultCode.OK;
    }

    public static bool Eof(this BtCursor cur)
        => cur.EState != CursorState.Valid && cur.EState != CursorState.SkipNext;

    public static ResultCode TableMoveto(this BtCursor cur, long intKey, int bias, out int pRes)
    {
        pRes = 0;
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;

        var owner = cur.Pbtree!;
        var rc = owner.MoveToRootPub(cur);
        if (rc == ResultCode.Empty) { pRes = -1; return ResultCode.OK; }
        if (rc != ResultCode.OK) return rc;

        while (true)
        {
            var page = cur.PPage!;
            int lo = 0, hi = page.NCell - 1, mid = 0;
            int cmp = -1;

            while (lo <= hi)
            {
                mid = (lo + hi) >> 1;
                int cellOff = BTree.GetCellOffsetStatic(page, mid);
                long cellKey = BTree.ReadCellIntKey(page, cellOff);
                if (cellKey == intKey) { cmp = 0; break; }
                if (cellKey < intKey) { cmp = 1; lo = mid + 1; }
                else { cmp = -1; hi = mid - 1; }
            }

            if (page.Leaf)
            {
                if (cmp == 0)
                {
                    cur.Ix = (ushort)mid;
                    cur.EState = CursorState.Valid;
                    pRes = 0;
                }
                else
                {
                    cur.Ix = (ushort)lo;
                    cur.EState = cur.Ix < page.NCell ? CursorState.Valid : CursorState.Invalid;
                    pRes = cmp;
                }
                return ResultCode.OK;
            }

            int childIdx = cmp == 0 ? mid + 1 : lo;
            uint childPgno = childIdx >= page.NCell ? GetRightChild(page) : GetChildPgno(page, childIdx);

            cur.Ix = (ushort)(cmp == 0 ? mid : lo);
            rc = owner.MoveToChildPub(cur, childPgno);
            if (rc != ResultCode.OK) return rc;
        }
    }

    public static ResultCode Payload(this BtCursor cur, uint offset, uint amt, Span<byte> dest)
    {
        if (cur.EState != CursorState.Valid) return ResultCode.Abort;
        var page = cur.PPage!;
        int cellOff = BTree.GetCellOffsetStatic(page, cur.Ix);
        var ci = BTree.ParseCellStatic(page, cellOff);

        uint available = ci.NLocal;
        if (offset < available)
        {
            uint take = Math.Min(amt, available - offset);
            page.Data!.AsSpan((int)(cellOff + ci.PayloadOffset + offset), (int)take)
                      .CopyTo(dest);
            if (take >= amt) return ResultCode.OK;
            offset += take;
            amt -= take;
            dest = dest[(int)take..];
        }

        if (ci.NPayload > ci.NLocal && amt > 0)
        {
            int ovflOffset = cellOff + ci.PayloadOffset + ci.NLocal;
            uint ovflPgno = BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(ovflOffset));
            return ReadOverflow(cur, ovflPgno, offset - ci.NLocal, amt, dest);
        }

        return ResultCode.OK;
    }

    private static ResultCode ReadOverflow(BtCursor cur, uint ovflPgno,
        uint offset, uint amt, Span<byte> dest)
    {
        var bt = cur.Bt!;
        uint usable = bt.UsableSize;

        while (ovflPgno != 0 && amt > 0)
        {
            var rc = bt.Pager!.Get(ovflPgno, out var dbPage);
            if (rc != ResultCode.OK) return rc;

            var data = Pager.GetData(dbPage!);
            uint nextPgno = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0, 4));
            uint avail = usable - 4;

            if (offset < avail)
            {
                uint take = Math.Min(amt, avail - offset);
                data.AsSpan((int)(4 + offset), (int)take).CopyTo(dest);
                dest = dest[(int)take..];
                amt -= take;
                offset = 0;
            }
            else
            {
                offset -= avail;
            }

            bt.Pager.Unref(dbPage!);
            ovflPgno = nextPgno;
        }
        return ResultCode.OK;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint PayloadSize(this BtCursor cur)
    {
        if (cur.EState != CursorState.Valid) return 0;
        var page = cur.PPage!;
        int cellOff = BTree.GetCellOffsetStatic(page, cur.Ix);
        var ci = BTree.ParseCellStatic(page, cellOff);
        return ci.NPayload;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long IntegerKey(this BtCursor cur)
    {
        if (cur.EState != CursorState.Valid) return 0;
        var page = cur.PPage!;
        int cellOff = BTree.GetCellOffsetStatic(page, cur.Ix);
        var ci = BTree.ParseCellStatic(page, cellOff);
        return ci.NKey;
    }

    public static ResultCode Insert(this BtCursor cur, in BtreePayload payload, int flags, int seekResult)
    {
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;
        if ((cur.CurFlags & CursorFlags.Write) == 0) return ResultCode.ReadOnly;

        var owner = cur.Pbtree!;
        var bt = cur.Bt!;
        var pager = bt.Pager!;

        if (seekResult == 0 && cur.CurIntKey)
        {
            owner.SeekCount++;
            var rc2 = cur.TableMoveto(payload.NKey, 1, out int sr);
            if (rc2 != ResultCode.OK) return rc2;
            seekResult = sr;
        }

        var page = cur.PPage!;
        var rc = pager.Write(page.DbPage!);
        if (rc != ResultCode.OK) return rc;

        if (seekResult == 0)
        {
            DropCell(page, cur.Ix);
            page.NCell--;
            int hdrOff = page.HdrOffset;
            BinaryPrimitives.WriteUInt16BigEndian(page.Data!.AsSpan(hdrOff + 3), page.NCell);
        }

        byte[]? rentedCell = null;
        var cellSpan = BuildCellInto(cur, payload, out int cellLen, out rentedCell);

        var rcInsert = InsertCellSpan(cur, page, cur.Ix, cellSpan, cellLen, seekResult);
        if (rcInsert != ResultCode.Full)
        {
            if (rentedCell != null) ArrayPool<byte>.Shared.Return(rentedCell);
            return rcInsert;
        }

        byte[] cellOwned = cellSpan.Slice(0, cellLen).ToArray();
        if (rentedCell != null) ArrayPool<byte>.Shared.Return(rentedCell);
        return owner.BalanceAndInsertPub(cur, cellOwned, cellLen, cur.Ix);
    }

    public static ResultCode Delete(this BtCursor cur, int flags)
    {
        if (cur.EState != CursorState.Valid) return ResultCode.Abort;
        if ((cur.CurFlags & CursorFlags.Write) == 0) return ResultCode.ReadOnly;

        var pager = cur.Bt!.Pager!;
        var page = cur.PPage!;

        var rc = pager.Write(page.DbPage!);
        if (rc != ResultCode.OK) return rc;

        DropCell(page, cur.Ix);
        page.NCell--;

        int hdr = page.HdrOffset;
        BinaryPrimitives.WriteUInt16BigEndian(page.Data!.AsSpan(hdr + 3), page.NCell);

        if (page.NCell == 0)
            cur.EState = CursorState.Invalid;

        return ResultCode.OK;
    }

    public static void Close(this BtCursor cur)
    {
        var bt = cur.Bt;
        if (bt == null) return;

        if (bt.Cursors == cur) bt.Cursors = cur.Next;
        else
        {
            var p = bt.Cursors;
            while (p != null && p.Next != cur) p = p.Next;
            if (p != null) p.Next = cur.Next;
        }

        var owner = cur.Pbtree!;
        owner.ReleasePage(cur.PPage);
        for (int i = 0; i < cur.IPage; i++) owner.ReleasePage(cur.ApPage[i]);
        cur.EState = CursorState.Fault;
    }

    public static void Close(this BtCursor cur, BtCursorPool pool)
    {
        var bt = cur.Bt;
        if (bt == null) return;

        if (bt.Cursors == cur) bt.Cursors = cur.Next;
        else
        {
            var p = bt.Cursors;
            while (p != null && p.Next != cur) p = p.Next;
            if (p != null) p.Next = cur.Next;
        }

        var owner = cur.Pbtree!;
        owner.ReleasePage(cur.PPage);
        for (int i = 0; i < cur.IPage; i++) owner.ReleasePage(cur.ApPage[i]);

        pool.Return(cur);
    }

    public static bool HasMoved(this BtCursor cur)
        => cur.EState != CursorState.Valid && cur.EState != CursorState.Invalid;

    public static ResultCode Restore(this BtCursor cur, out int pDifferentRow)
    {
        pDifferentRow = 0;
        if (cur.EState == CursorState.RequireSeek)
        {

            var rc = cur.TableMoveto(cur.NKey, 0, out int res);
            pDifferentRow = res;
            cur.EState = CursorState.Valid;
            return rc;
        }
        return ResultCode.OK;
    }

    public static void SetHintFlags(this BtCursor cur, uint mask) => cur.Hints = (byte)mask;
    public static bool HasHint(this BtCursor cur, uint mask) => (cur.Hints & mask) != 0;

    public static void Pin(this BtCursor cur) => cur.CurFlags |= CursorFlags.Pinned;
    public static void Unpin(this BtCursor cur) => cur.CurFlags &= ~CursorFlags.Pinned;

    private static uint GetChildPgno(MemPage page, int idx)
    {

        if (idx >= page.NCell) return GetRightChild(page);
        int cellOff = BTree.GetCellOffsetStatic(page, idx);
        return BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(cellOff));
    }

    private static uint GetLeftChild(MemPage page, int idx) => GetChildPgno(page, idx);

    private static uint GetRightChild(MemPage page)
    {
        int hdr = page.HdrOffset;
        return BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(hdr + 8));
    }

    private static ResultCode InsertCellSpan(BtCursor cur, MemPage page,
        ushort idx, ReadOnlySpan<byte> cell, int cellLen, int seekResult)
    {
        var data = page.Data!;
        int hdr = page.HdrOffset;
        int ptr = page.CellOffset + idx * 2;
        uint usable = page.Bt?.UsableSize ?? (uint)data.Length;
        int ptrAreaEnd = page.CellOffset + (page.NCell + 1) * 2;

        ushort contentStart = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(hdr + 5));
        if (contentStart == 0) contentStart = (ushort)usable;
        if (contentStart - cellLen < ptrAreaEnd) return ResultCode.Full;

        var newContent = (ushort)(contentStart - cellLen);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 5), newContent);
        cell.Slice(0, cellLen).CopyTo(data.AsSpan(newContent));

        int nAfter = (page.NCell - idx) * 2;
        if (nAfter > 0)
            Array.Copy(data, ptr, data, ptr + 2, nAfter);

        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(ptr), newContent);
        page.NCell++;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 3), page.NCell);
        cur.EState = CursorState.Valid;
        return ResultCode.OK;
    }

    private static ResultCode InsertCell(BtCursor cur, MemPage page,
        ushort idx, byte[] cell, int cellLen, int seekResult)
        => InsertCellSpan(cur, page, idx, cell.AsSpan(), cellLen, seekResult);

    private static void DropCell(MemPage page, int idx)
    {
        var data = page.Data!;
        int hdr = page.HdrOffset;
        int ptr = page.CellOffset + idx * 2;

        ushort cellOff = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(ptr));
        var ci = BTree.ParseCellStatic(page, cellOff);

        int nAfter = (page.NCell - idx - 1) * 2;
        if (nAfter > 0)
            Array.Copy(data, ptr + 2, data, ptr, nAfter);

        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(ptr + nAfter), 0);

        data[hdr + 7] += (byte)Math.Min((int)ci.NSize, 255);
    }

    private static byte[] BuildCell(BtCursor cur, in BtreePayload p, out int cellLen)
    {
        byte[]? rented = null;
        var span = BuildCellInto(cur, p, out cellLen, out rented);
        var result = span.Slice(0, cellLen).ToArray();
        if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        return result;
    }

    private static Span<byte> BuildCellInto(BtCursor cur, in BtreePayload p, out int cellLen, out byte[]? rented)
    {
        var page = cur.PPage!;

        int dataLen = p.NData;
        int zeroLen = p.NZero;
        int keyLen = p.PKey?.Length ?? 0;
        int maxSize = (page.Leaf ? 0 : 4) + 9 + 9 + dataLen + zeroLen + keyLen + 16;

        rented = ArrayPool<byte>.Shared.Rent(maxSize);
        var buf = rented.AsSpan(0, maxSize);

        int pos = 0;
        if (!page.Leaf)
        {
            buf[pos++] = 0; buf[pos++] = 0; buf[pos++] = 0; buf[pos++] = 0;
        }

        if (page.IntKey)
        {
            if (page.Leaf && p.PData != null)
            {
                pos += BTree.WriteVarIntStatic(buf.Slice(pos), (ulong)(p.NData + p.NZero));
                pos += BTree.WriteVarIntStatic(buf.Slice(pos), (ulong)p.NKey);
                p.PData.AsSpan(0, p.NData).CopyTo(buf.Slice(pos));
                pos += p.NData;
                if (p.NZero > 0) { buf.Slice(pos, p.NZero).Clear(); pos += p.NZero; }
            }
            else
            {
                pos += BTree.WriteVarIntStatic(buf.Slice(pos), (ulong)p.NKey);
            }
        }
        else
        {
            int totalPayload = keyLen;
            pos += BTree.WriteVarIntStatic(buf.Slice(pos), (ulong)totalPayload);
            if (p.PKey != null)
            {
                p.PKey.AsSpan().CopyTo(buf.Slice(pos));
                pos += keyLen;
            }
        }

        cellLen = pos;
        return buf;
    }
}

internal sealed partial class BTree
{
    internal static int GetCellOffsetStatic(MemPage page, int i)
    {
        int idx = page.CellOffset + i * 2;
        return BinaryPrimitives.ReadUInt16BigEndian(page.Data!.AsSpan(idx));
    }

    internal static CellInfo ParseCellStatic(MemPage page, int cellOffset)
        => ParseCell(page, cellOffset);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int WriteVarIntStatic(Span<byte> buf, ulong v)
        => WriteVarInt(buf, v);

    internal ResultCode MoveToRootPub(BtCursor cur) => MoveToRoot(cur);
    internal ResultCode MoveToChildPub(BtCursor cur, uint pgno) => MoveToChild(cur, pgno);
    internal ResultCode MoveToParentPub(BtCursor cur) => MoveToParent(cur);

}

internal static class NullableExt
{
    public static void Let<T>(this T? item, Action<T> action) where T : class
    {
        if (item != null) action(item);
    }
}

internal enum TransactionStatePublic { None = 0, Read = 1, Write = 2 }

