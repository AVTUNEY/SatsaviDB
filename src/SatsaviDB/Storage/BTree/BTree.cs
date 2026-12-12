using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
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
                         (vfsFlags & (int)OpenFlags.ReadOnly) != 0 ? OpenFlags.ReadOnly | OpenFlags.MainDb :
                         OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.MainDb;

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
    public int GetCacheSize() => Bt?.Pager?.GetCacheSize() ?? 0;
    public int SetSpillSize(int n) => Bt?.Pager?.SetSpillSize(n) ?? 0;
    public void SetSynchronous(int level) => Bt?.Pager?.SetSynchronous(level);
    internal void ConfigureWalGroupCommit(Func<Wal, IO.SyncFlags, ResultCode>? coordinator)
        => Bt?.Pager?.ConfigureWalGroupCommit(coordinator);

    internal void ConfigureLocalConnectionProbe(Func<bool>? sharedWithLocalConnections)
        => Bt?.Pager?.ConfigureLocalConnectionProbe(sharedWithLocalConnections);

    internal void ConfigureWalOpenProbes(Func<bool>? holdsWriterLease,
        Func<bool>? processCommitInFlight)
        => Bt?.Pager?.ConfigureWalOpenProbes(holdsWriterLease, processCommitInFlight);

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
        while (rc == ResultCode.OK && cur!.EState == CursorState.Valid)
        {
            rc = cur.Delete(0);
            nChange++;
        }
        cur!.Close();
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
        nErr = 0;
        msg = null;

        if (Bt?.Pager == null)
            return ResultCode.Error;

        var lockRc = LockBtree();
        if (lockRc != ResultCode.OK)
            return lockRc;

        var checker = new IntegrityChecker(this, Math.Max(1, maxErr));
        checker.CheckRoots(roots);
        nErr = checker.ErrorCount;
        msg = checker.Message;
        return ResultCode.OK;
    }

    public ResultCode SetVersion(int version) => ResultCode.OK;

    public uint LastPage() => Bt?.NPage ?? 0;

    public ulong SeekCount;

    private sealed class IntegrityChecker
    {
        private readonly BTree _tree;
        private readonly int _maxErrors;
        private readonly System.Text.StringBuilder _errors = new();
        private readonly HashSet<uint> _visitedPages = new();

        public IntegrityChecker(BTree tree, int maxErrors)
        {
            _tree = tree;
            _maxErrors = maxErrors;
        }

        public int ErrorCount { get; private set; }
        public string? Message => ErrorCount == 0 ? null : _errors.ToString();

        public void CheckRoots(uint[] roots)
        {
            if (roots.Length == 0)
            {
                AddError("No btree roots supplied");
                return;
            }

            foreach (var root in roots)
            {
                if (ErrorCount >= _maxErrors)
                    break;

                if (root == 0 || root > (_tree.Bt?.NPage ?? 0))
                {
                    AddError($"Root page {root} is outside database page range");
                    continue;
                }

                CheckBtreePage(root, depth: 0);
            }
        }

        private void CheckBtreePage(uint pgno, int depth)
        {
            if (ErrorCount >= _maxErrors)
                return;

            var bt = _tree.Bt!;
            if (pgno == 0 || pgno > bt.NPage)
            {
                AddError($"Page {pgno} is outside database page range");
                return;
            }

            if (depth >= BTreeConstants.MaxDepth)
            {
                AddError($"Btree rooted through page {pgno} exceeds maximum depth");
                return;
            }

            if (!_visitedPages.Add(pgno))
            {
                AddError($"Page {pgno} is referenced more than once");
                return;
            }

            var rc = _tree.GetPage(pgno, out var page);
            if (rc != ResultCode.OK || page?.Data == null)
            {
                AddError($"Unable to read btree page {pgno}: {rc}");
                return;
            }

            try
            {
                CheckPageLayout(page, depth);
            }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
            {
                AddError($"Page {pgno} has invalid cell layout");
            }
            finally
            {
                _tree.ReleasePage(page);
            }
        }

        private void CheckPageLayout(MemPage page, int depth)
        {
            var data = page.Data!;
            int hdr = page.HdrOffset;
            uint usable = page.Bt?.UsableSize ?? (uint)data.Length;
            int headerSize = page.Leaf ? 8 : 12;

            if (usable == 0 || usable > data.Length)
            {
                AddError($"Page {page.Pgno} has invalid usable size {usable}");
                return;
            }

            if (hdr < 0 || hdr + headerSize > usable)
            {
                AddError($"Page {page.Pgno} header is outside page bounds");
                return;
            }

            if (!page.Leaf)
            {
                uint rightChild = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(hdr + 8, 4));
                if (rightChild == 0 || rightChild > page.Bt!.NPage)
                    AddError($"Interior page {page.Pgno} has invalid right child {rightChild}");
            }

            int ptrAreaStart = page.CellOffset;
            int ptrAreaEnd = ptrAreaStart + page.NCell * 2;
            if (ptrAreaStart < hdr + headerSize || ptrAreaEnd > usable)
            {
                AddError($"Page {page.Pgno} cell pointer array is outside page bounds");
                return;
            }

            ushort contentStartRaw = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(hdr + 5, 2));
            int contentStart = contentStartRaw == 0 ? (int)usable : contentStartRaw;
            if (contentStart < ptrAreaEnd || contentStart > usable)
            {
                AddError($"Page {page.Pgno} content area starts outside valid range");
                return;
            }

            long previousKey = 0;
            bool hasPreviousKey = false;
            for (int i = 0; i < page.NCell; i++)
            {
                int ptr = ptrAreaStart + i * 2;
                int cellOffset = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(ptr, 2));
                if (cellOffset < contentStart || cellOffset >= usable)
                {
                    AddError($"Page {page.Pgno} cell {i} points outside content area");
                    continue;
                }

                if (!page.Leaf)
                {
                    if (cellOffset + 4 > usable)
                    {
                        AddError($"Interior page {page.Pgno} cell {i} child pointer is truncated");
                        continue;
                    }

                    uint child = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(cellOffset, 4));
                    if (child == 0 || child > page.Bt!.NPage)
                        AddError($"Interior page {page.Pgno} cell {i} has invalid child {child}");
                    else
                        CheckBtreePage(child, depth + 1);
                }

                var ci = ParseCellStatic(page, cellOffset);
                if (ci.NSize == 0 || cellOffset + ci.NSize > usable)
                {
                    AddError($"Page {page.Pgno} cell {i} extends outside page bounds");
                    continue;
                }

                if (page.IntKey && hasPreviousKey && ci.NKey <= previousKey)
                    AddError($"Page {page.Pgno} integer keys are not strictly increasing at cell {i}");
                previousKey = ci.NKey;
                hasPreviousKey = true;

                if (ci.NPayload > ci.NLocal)
                    CheckOverflowChain(page, cellOffset, ci);
            }

            if (!page.Leaf)
            {
                uint rightChild = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(hdr + 8, 4));
                if (rightChild != 0 && rightChild <= page.Bt!.NPage)
                    CheckBtreePage(rightChild, depth + 1);
            }
        }

        private void CheckOverflowChain(MemPage ownerPage, int cellOffset, CellInfo ci)
        {
            int ovflOffset = cellOffset + ci.PayloadOffset + ci.NLocal;
            uint usable = ownerPage.Bt?.UsableSize ?? (uint)ownerPage.Data!.Length;
            if (ovflOffset < 0 || ovflOffset + 4 > usable)
            {
                AddError($"Page {ownerPage.Pgno} overflow pointer is outside page bounds");
                return;
            }

            uint next = BinaryPrimitives.ReadUInt32BigEndian(ownerPage.Data!.AsSpan(ovflOffset, 4));
            uint remainingChainPages = ownerPage.Bt!.NPage;
            while (next != 0)
            {
                if (remainingChainPages-- == 0)
                {
                    AddError($"Overflow chain from page {ownerPage.Pgno} contains a cycle");
                    return;
                }

                if (next > ownerPage.Bt.NPage)
                {
                    AddError($"Overflow chain from page {ownerPage.Pgno} references invalid page {next}");
                    return;
                }

                var rc = _tree.Bt!.Pager!.Get(next, out var dbPage);
                if (rc != ResultCode.OK || dbPage == null)
                {
                    AddError($"Unable to read overflow page {next}: {rc}");
                    return;
                }

                var data = Pager.GetData(dbPage);
                next = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(0, 4));
                _tree.Bt.Pager.Unref(dbPage);
            }
        }

        private void AddError(string message)
        {
            if (ErrorCount >= _maxErrors)
                return;

            if (_errors.Length > 0)
                _errors.Append('\n');
            _errors.Append(message);
            ErrorCount++;
        }
    }

}

internal static class NullableExt
{
    public static void Let<T>(this T? item, Action<T> action) where T : class
    {
        if (item != null) action(item);
    }
}

internal enum TransactionStatePublic { None = 0, Read = 1, Write = 2 }
