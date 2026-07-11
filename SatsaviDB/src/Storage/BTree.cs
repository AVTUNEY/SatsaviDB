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

    internal void SimulateCrashCloseForTests()
    {
        var cur = Bt?.Cursors;
        while (cur != null)
        {
            var next = cur.Next;
            cur.EState = CursorState.Fault;
            cur.SkipNext = (int)ResultCode.Error;
            cur = next;
        }

        Bt?.Pager?.SimulateCrashCloseForTests();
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

    public string GetFilename()=> Bt?.Pager?.Filename ?? "";
    public string GetJournalname() => Bt?.Pager?.Journalname ?? "";

    public ResultCode CopyFile(BTree src) => ResultCode.OK;

    public ResultCode IntegrityCheck(uint[] roots, int maxErr, out int nErr, out string? msg)
    {
        nErr = 0; msg = null;
        return ResultCode.OK;
    }

    public ResultCode SetVersion(int version) => ResultCode.OK;

    public uint LastPage() => Bt?.NPage ?? 0;

    public ulong SeekCount;

}

internal static class NullableExt
{
    public static void Let<T>(this T? item, Action<T> action) where T : class
    {
        if (item != null) action(item);
    }
}

internal enum TransactionStatePublic { None = 0, Read = 1, Write = 2 }
