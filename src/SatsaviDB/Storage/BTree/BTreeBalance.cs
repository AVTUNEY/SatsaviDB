using System;
using System.Buffers.Binary;
using System.Collections.Generic;

namespace SatsaviDB.Storage;

internal sealed partial class BTree
{
    internal ResultCode BalanceAndInsert(BtCursor cur, byte[] newCell, int newCellLen, ushort newCellIdx, byte[]? newBlobKey,
        out bool inserted)
    {
        inserted = true;
        var page = cur.PPage!;

        if (cur.IPage == 0)
        {
            var grc = GrowRoot(cur);
            if (grc != ResultCode.OK) return grc;
            page = cur.PPage!;

            int rootIdx = (newCellIdx >= page.NCell) ? page.NCell : newCellIdx;
            if (rootIdx > page.NCell) rootIdx = page.NCell;
            newCellIdx = (ushort)rootIdx;
        }

        if (page.Leaf && page.IntKey && !FitsAfterSplit(page, newCellLen, newCellIdx))
        {
            inserted = false;
            return SplitAndInsert(cur, null, 0, newCellIdx, null);
        }

        return SplitAndInsert(cur, newCell, newCellLen, newCellIdx, newBlobKey);
    }

    private ResultCode GrowRoot(BtCursor cur)
    {
        var root = cur.PPage!;
        bool wasLeaf = root.Leaf;

        var rc = AllocatePage(out var child, out uint childPgno);
        if (rc != ResultCode.OK) return rc;

        var rootData = root.Data!;
        var childData = child!.Data!;
        int rootHdr = root.HdrOffset;
        int childHdrSize = wasLeaf ? 8 : 12;
        int rootCellCount = root.NCell;
        var oldFlags = root.Flags;

        rc = Bt!.Pager!.Write(root.DbPage!);
        if (rc != ResultCode.OK) { Bt.Pager.Unref(child.DbPage!); return rc; }

        rootData.AsSpan().CopyTo(childData);

        if (rootHdr > 0)
        {
            int oldCellPtrStart = rootHdr + childHdrSize;
            int cellPtrLen = rootCellCount * 2;
            if (cellPtrLen > 0)
                Array.Copy(childData, oldCellPtrStart, childData, childHdrSize, cellPtrLen);
            rootData.AsSpan(rootHdr, childHdrSize).CopyTo(childData);
            if (cellPtrLen > 0 && oldCellPtrStart > childHdrSize + cellPtrLen)
                Array.Clear(childData, oldCellPtrStart, cellPtrLen);
        }

        child.HdrOffset = 0;
        child.IsInit = false;
        ParsePage(child);

        byte interiorFlags;
        if (wasLeaf)
            interiorFlags = (byte)(oldFlags & ~PageTypeFlags.Leaf);
        else
            interiorFlags = (byte)oldFlags;

        InitPage(root, interiorFlags);
        BinaryPrimitives.WriteUInt32BigEndian(rootData.AsSpan(root.HdrOffset + 8), childPgno);

        cur.ApPage[0] = root;
        cur.AiIdx[0] = 0;
        cur.ApPage[1] = child;
        cur.IPage = 1;
        cur.PPage = child;
        cur.Ix = (ushort)Math.Min(cur.Ix, child.NCell);

        return ResultCode.OK;
    }

    private ResultCode SplitAndInsert(BtCursor cur, byte[]? newCell, int newCellLen, ushort newCellIdx, byte[]? newBlobKey)
    {
        Interlocked.Increment(ref Bt!.SplitCount);
        var page = cur.PPage!;
        var oldFlags = page.Flags;
        bool isLeaf = page.Leaf;
        bool isIntKey = page.IntKey;

        var allCells = new List<BalanceCell>(page.NCell + 1);
        for (int i = 0; i <= page.NCell; i++)
        {
            if (i == newCellIdx && newCell != null)
            {
                var cellCopy = GC.AllocateUninitializedArray<byte>(newCellLen);
                newCell.AsSpan(0, newCellLen).CopyTo(cellCopy);
                allCells.Add(new BalanceCell(cellCopy,
                    isIntKey || newBlobKey == null ? null : newBlobKey.AsSpan().ToArray()));
            }
            if (i < page.NCell)
            {
                int co = GetCellOffsetStatic(page, i);
                var pageData = page.Data!;
                if (co < page.CellOffset || co >= pageData.Length)
                    return ResultCode.Corrupt;
                var ci = ParseCell(page, co);
                if (ci.NSize > pageData.Length - co)
                    return ResultCode.Corrupt;
                var buf = GC.AllocateUninitializedArray<byte>(ci.NSize);
                pageData.AsSpan(co, ci.NSize).CopyTo(buf);
                byte[]? blobKey = null;
                if (!isIntKey)
                {
                    var keyRc = ReadBlobKey(cur, i, out blobKey);
                    if (keyRc != ResultCode.OK) return keyRc;
                }
                allCells.Add(new BalanceCell(buf, blobKey));
            }
        }

        uint oldRightPtr = 0;
        if (!isLeaf)
            oldRightPtr = BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(page.HdrOffset + 8));

        int total = allCells.Count;
        int splitAt = newCell == null ? newCellIdx
            : isLeaf ? ChooseLeafSplit(allCells, newCellIdx, page.NCell)
            : total / 2;
        if (splitAt < 1) splitAt = 1;
        if (splitAt >= total) splitAt = total - 1;

        long dividerKey;
        byte[] dividerKeyBytes;
        uint promotedRightChild = 0;
        int leftCount = splitAt;
        int rightStart = splitAt;

        if (isLeaf)
        {
            BalanceCell firstRightCell = allCells[rightStart];
            dividerKey = ParseCellKey(firstRightCell.Cell, isLeaf: true, isIntKey);
            dividerKeyBytes = isIntKey ? Array.Empty<byte>() : firstRightCell.BlobKey!;
        }
        else
        {
            var lastLeftCell = allCells[leftCount - 1];
            dividerKey = ParseCellKey(lastLeftCell.Cell, isLeaf: false, isIntKey);
            dividerKeyBytes = isIntKey ? Array.Empty<byte>() : lastLeftCell.BlobKey!;
            promotedRightChild = BinaryPrimitives.ReadUInt32BigEndian(lastLeftCell.Cell.AsSpan(0, 4));
            leftCount--;
        }

        var rcAlloc = AllocatePage(out var rightSibling, out uint rightPgno);
        if (rcAlloc != ResultCode.OK) return rcAlloc;
        InitPage(rightSibling!, (byte)oldFlags);

        var rcW = Bt!.Pager!.Write(page.DbPage!);
        if (rcW != ResultCode.OK) { Bt.Pager.Unref(rightSibling!.DbPage!); return rcW; }

        InitPage(page, (byte)oldFlags);

        var rcLeft = WriteCellsToPage(page, allCells, 0, leftCount);
        if (rcLeft != ResultCode.OK) { Bt.Pager.Unref(rightSibling!.DbPage!); return rcLeft; }

        var rcRight = WriteCellsToPage(rightSibling!, allCells, rightStart, total - rightStart);
        if (rcRight != ResultCode.OK) { Bt.Pager.Unref(rightSibling!.DbPage!); return rcRight; }

        if (!isLeaf)
        {
            BinaryPrimitives.WriteUInt32BigEndian(page.Data!.AsSpan(page.HdrOffset + 8), promotedRightChild);
            BinaryPrimitives.WriteUInt32BigEndian(rightSibling!.Data!.AsSpan(rightSibling.HdrOffset + 8), oldRightPtr);
        }

        var rcWriteRight = Bt.Pager.Write(rightSibling!.DbPage!);
        Bt.Pager.Unref(rightSibling!.DbPage!);
        if (rcWriteRight != ResultCode.OK) return rcWriteRight;

        var parent = cur.ApPage[cur.IPage - 1]!;
        ushort idxInParent = cur.AiIdx[cur.IPage - 1];

        var dividerRc = BuildInteriorDividerCell(cur, parent, page.Pgno, dividerKey, dividerKeyBytes, isIntKey, out byte[] dividerCell);
        if (dividerRc != ResultCode.OK) return dividerRc;

        var rcParent = InsertIntoInteriorPage(cur, parent, idxInParent, dividerCell,
            isIntKey ? null : dividerKeyBytes, rightPgno, isInsertedLeftChild: true);
        if (rcParent != ResultCode.OK) return rcParent;

        cur.EState = CursorState.Invalid;
        return ResultCode.OK;
    }

    private ResultCode InsertIntoInteriorPage(BtCursor cur, MemPage parent, ushort idxInParent,
        byte[] dividerCell, byte[]? dividerBlobKey, uint newRightSiblingPgno, bool isInsertedLeftChild)
    {
        var rcW = Bt!.Pager!.Write(parent.DbPage!);
        if (rcW != ResultCode.OK) return rcW;

        ushort ncellBefore = parent.NCell;

        var rcIns = TryInsertInteriorCell(parent, idxInParent, dividerCell);

        if (rcIns == ResultCode.OK)
        {
            if (idxInParent < ncellBefore)
            {

                int newCo = GetCellOffsetStatic(parent, idxInParent + 1);
                BinaryPrimitives.WriteUInt32BigEndian(parent.Data!.AsSpan(newCo, 4), newRightSiblingPgno);
            }
            else
            {

                BinaryPrimitives.WriteUInt32BigEndian(parent.Data!.AsSpan(parent.HdrOffset + 8), newRightSiblingPgno);
            }
            var rcWAfter = Bt!.Pager!.Write(parent.DbPage!);
            return rcWAfter;
        }

        if (rcIns != ResultCode.Full) return rcIns;

        ushort savedIx = cur.Ix;
        var savedPage = cur.PPage;
        sbyte savedIPage = cur.IPage;

        cur.IPage = (sbyte)(cur.IPage - 1);
        cur.PPage = parent;
        cur.Ix = idxInParent;

        var rcSplit = SplitAndInsertInterior(cur, dividerCell, dividerBlobKey, idxInParent, newRightSiblingPgno);

        cur.IPage = savedIPage;
        cur.PPage = savedPage;
        cur.Ix = savedIx;

        return rcSplit;
    }

    private ResultCode SplitAndInsertInterior(BtCursor cur, byte[] dividerCell, byte[]? dividerBlobKey,
        ushort newCellIdx, uint newRightSiblingPgno)
    {
        Interlocked.Increment(ref Bt!.SplitCount);
        var page = cur.PPage!;

        if (cur.IPage == 0)
        {
            var grc = GrowRoot(cur);
            if (grc != ResultCode.OK) return grc;
            page = cur.PPage!;
            if (newCellIdx > page.NCell) newCellIdx = (ushort)page.NCell;
        }

        uint oldRightPtr = BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(page.HdrOffset + 8));
        uint postInsertRightPtr = newCellIdx == page.NCell ? newRightSiblingPgno : oldRightPtr;

        var allCells = new List<BalanceCell>(page.NCell + 1);

        for (int i = 0; i <= page.NCell; i++)
        {
            if (i == newCellIdx)
            {
                allCells.Add(new BalanceCell(dividerCell, dividerBlobKey));

                if (i < page.NCell)
                {
                    int co = GetCellOffsetStatic(page, i);
                    var ci = ParseCell(page, co);
                    var buf = GC.AllocateUninitializedArray<byte>(ci.NSize);
                    page.Data!.AsSpan(co, ci.NSize).CopyTo(buf);
                    BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(0, 4), newRightSiblingPgno);
                    byte[]? blobKey = null;
                    if (!page.IntKey)
                    {
                        var keyRc = ReadBlobKey(cur, i, out blobKey);
                        if (keyRc != ResultCode.OK) return keyRc;
                    }
                    allCells.Add(new BalanceCell(buf, blobKey));
                }
            }
            else if (i < page.NCell)
            {
                int co = GetCellOffsetStatic(page, i);
                var ci = ParseCell(page, co);
                var buf = GC.AllocateUninitializedArray<byte>(ci.NSize);
                page.Data!.AsSpan(co, ci.NSize).CopyTo(buf);
                byte[]? blobKey = null;
                if (!page.IntKey)
                {
                    var keyRc = ReadBlobKey(cur, i, out blobKey);
                    if (keyRc != ResultCode.OK) return keyRc;
                }
                allCells.Add(new BalanceCell(buf, blobKey));
            }
        }

        var oldFlags = page.Flags;
        int total = allCells.Count;
        int splitAt = ChooseInteriorSplit(allCells);

        var promotedDivider = allCells[splitAt];
        uint promotedRightChild = BinaryPrimitives.ReadUInt32BigEndian(promotedDivider.Cell.AsSpan(0, 4));

        var rcAlloc = AllocatePage(out var rightSibling, out uint rightPgno);
        if (rcAlloc != ResultCode.OK) return rcAlloc;
        InitPage(rightSibling!, (byte)oldFlags);

        var rcW = Bt!.Pager!.Write(page.DbPage!);
        if (rcW != ResultCode.OK) { Bt.Pager.Unref(rightSibling!.DbPage!); return rcW; }

        InitPage(page, (byte)oldFlags);

        var rcLeft = WriteCellsToPage(page, allCells, 0, splitAt);
        if (rcLeft != ResultCode.OK) { Bt.Pager.Unref(rightSibling!.DbPage!); return rcLeft; }

        BinaryPrimitives.WriteUInt32BigEndian(page.Data!.AsSpan(page.HdrOffset + 8), promotedRightChild);

        var rcRight = WriteCellsToPage(rightSibling!, allCells, splitAt + 1, total - splitAt - 1);
        if (rcRight != ResultCode.OK) { Bt.Pager.Unref(rightSibling!.DbPage!); return rcRight; }

        BinaryPrimitives.WriteUInt32BigEndian(rightSibling!.Data!.AsSpan(rightSibling.HdrOffset + 8), postInsertRightPtr);

        var rcWriteRight = Bt.Pager.Write(rightSibling!.DbPage!);
        Bt.Pager.Unref(rightSibling!.DbPage!);
        if (rcWriteRight != ResultCode.OK) return rcWriteRight;

        var parent = cur.ApPage[cur.IPage - 1]!;
        ushort idxInParent = cur.AiIdx[cur.IPage - 1];

        long dividerKey = ParseCellKey(promotedDivider.Cell, isLeaf: false, isIntKey: page.IntKey);
        byte[] keyBytes = page.IntKey ? Array.Empty<byte>() : promotedDivider.BlobKey!;
        var dividerRc = BuildInteriorDividerCell(cur, parent, page.Pgno, dividerKey, keyBytes,
            page.IntKey, out byte[] newDivider);
        if (dividerRc != ResultCode.OK) return dividerRc;

        return InsertIntoInteriorPage(cur, parent, idxInParent, newDivider,
            page.IntKey ? null : keyBytes, rightPgno, isInsertedLeftChild: true);
    }

    private static long ParseCellKey(byte[] cell, bool isLeaf, bool isIntKey)
    {
        int pos = 0;
        if (!isLeaf) pos = 4;
        if (isIntKey)
        {
            if (isLeaf)
            {
                var (_, nb1) = ReadVarInt(cell, pos);
                pos += nb1;
                var (key, _) = ReadVarInt64(cell, pos);
                return unchecked((long)key);
            }
            else
            {
                var (key, _) = ReadVarInt64(cell, pos);
                return unchecked((long)key);
            }
        }
        return 0;
    }

    private static ResultCode BuildInteriorDividerCell(BtCursor cur, MemPage parent, uint leftChildPgno,
        long key, byte[] keyBytesForIndex, bool isIntKey, out byte[] cell)
    {
        cell = Array.Empty<byte>();
        if (isIntKey)
        {

            Span<byte> tmp = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(tmp, leftChildPgno);
            int n = WriteVarInt(tmp.Slice(4), (ulong)key);
            int intKeyLen = 4 + n;
            var intKeyArr = GC.AllocateUninitializedArray<byte>(intKeyLen);
            tmp.Slice(0, intKeyLen).CopyTo(intKeyArr);
            cell = intKeyArr;
            return ResultCode.OK;
        }

        var savedPage = cur.PPage;
        var savedState = cur.EState;
        var savedIx = cur.Ix;
        try
        {
            cur.PPage = parent;
            cur.EState = CursorState.Valid;
            cur.Ix = 0;
            var payload = new BtreePayload { PKey = keyBytesForIndex, NKey = keyBytesForIndex.Length };
            var rc = BtCursorExt.BuildCellOwned(cur, payload, out cell);
            if (rc != ResultCode.OK) return rc;
            if (cell.Length < 4) return ResultCode.Corrupt;
            BinaryPrimitives.WriteUInt32BigEndian(cell.AsSpan(0, 4), leftChildPgno);
            return ResultCode.OK;
        }
        finally
        {
            cur.PPage = savedPage;
            cur.EState = savedState;
            cur.Ix = savedIx;
            cur.HasCachedCellInfo = false;
        }
    }

    private static ResultCode WriteCellsToPage(
        MemPage page,
        List<BalanceCell> cells,
        int start,
        int count)
    {
        var data = page.Data!;
        int hdr = page.HdrOffset;
        uint usable = page.Bt!.UsableSize;
        int ptrAreaEnd = page.CellOffset + count * 2;

        int totalContent = 0;
        for (int i = 0; i < count; i++) totalContent += cells[start + i].Cell.Length;

        int contentStart = (int)usable - totalContent;
        if (contentStart < ptrAreaEnd)
        {
            return ResultCode.Full;
        }

        int cur = (int)usable;
        for (int i = count - 1; i >= 0; i--)
        {
            var cell = cells[start + i].Cell;
            cur -= cell.Length;
            cell.AsSpan().CopyTo(data.AsSpan(cur));
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(page.CellOffset + i * 2), (ushort)cur);
        }

        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 3), (ushort)count);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 5), (ushort)contentStart);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 1), 0);
        data[hdr + 7] = 0;
        page.NCell = (ushort)count;
        page.IsInit = true;
        return ResultCode.OK;
    }

    internal ResultCode TryCollapseRoot(MemPage root)
    {
        if (root.Leaf || root.NCell != 0)
            return ResultCode.OK;

        uint childPgno = BinaryPrimitives.ReadUInt32BigEndian(
            root.Data!.AsSpan(root.HdrOffset + 8, 4));
        if (childPgno <= 1 || childPgno > Bt!.NPage)
            return ResultCode.Corrupt;

        var rc = GetPage(childPgno, out var child);
        if (rc != ResultCode.OK) return rc;
        try
        {
            int headerSize = child!.Leaf ? 8 : 12;
            int pointerEnd = root.HdrOffset + headerSize + child.NCell * 2;
            int totalCellBytes = 0;
            var cells = new List<BalanceCell>(child.NCell);
            for (int i = 0; i < child.NCell; i++)
            {
                int offset = GetCellOffsetStatic(child, i);
                var info = ParseCell(child, offset);
                totalCellBytes += info.NSize;
                var bytes = GC.AllocateUninitializedArray<byte>(info.NSize);
                child.Data!.AsSpan(offset, info.NSize).CopyTo(bytes);
                cells.Add(new BalanceCell(bytes, null));
            }

            if ((int)Bt.UsableSize - totalCellBytes < pointerEnd)
                return ResultCode.OK;

            uint rightChild = child.Leaf
                ? 0
                : BinaryPrimitives.ReadUInt32BigEndian(
                    child.Data!.AsSpan(child.HdrOffset + 8, 4));

            rc = Bt.Pager!.Write(root.DbPage!);
            if (rc != ResultCode.OK) return rc;
            InitPage(root, (byte)child.Flags);
            rc = WriteCellsToPage(root, cells, 0, cells.Count);
            if (rc != ResultCode.OK) return rc;
            if (!root.Leaf)
                BinaryPrimitives.WriteUInt32BigEndian(
                    root.Data!.AsSpan(root.HdrOffset + 8, 4), rightChild);

            return FreePage(childPgno);
        }
        finally
        {
            ReleasePage(child);
        }
    }

    internal void ConvertToEmptyLeaf(MemPage page, PageTypeFlags leafFlags)
        => InitPage(page, (byte)(leafFlags | PageTypeFlags.Leaf));

    private static int ChooseInteriorSplit(List<BalanceCell> cells)
    {
        long totalBytes = 0;
        foreach (BalanceCell cell in cells)
            totalBytes += cell.Cell.Length + 2L;

        long leftBytes = 0;
        long smallest = long.MaxValue;
        int best = Math.Min(cells.Count / 2, cells.Count - 1);
        for (int i = 0; i < cells.Count; i++)
        {
            long promoted = cells[i].Cell.Length + 2L;
            long larger = Math.Max(leftBytes, totalBytes - leftBytes - promoted);
            if (i > 0 && larger <= smallest)
            {
                smallest = larger;
                best = i;
            }
            leftBytes += promoted;
        }
        return best;
    }

    private bool FitsAfterSplit(MemPage page, int newCellLength, int newCellIndex)
    {
        if (newCellIndex == 0 || newCellIndex >= page.NCell)
            return true;

        int capacity = (int)Bt!.UsableSize - 8;
        int before = 0;
        int after = 0;
        for (int i = 0; i < page.NCell; i++)
        {
            int size = ParseCell(page, GetCellOffsetStatic(page, i)).NSize + 2;
            if (i < newCellIndex)
                before += size;
            else
                after += size;
        }

        int inserted = newCellLength + 2;
        return before + inserted <= capacity || after + inserted <= capacity;
    }

    private static int ChooseLeafSplit(List<BalanceCell> cells, ushort insertedAt,
        ushort previousCellCount)
    {
        int total = cells.Count;

        if (insertedAt >= previousCellCount)
            return total - 1;
        if (insertedAt == 0)
            return 1;

        long totalBytes = 0;
        for (int i = 0; i < total; i++)
            totalBytes += cells[i].Cell.Length + 2L;

        long leftBytes = 0;
        long bestDifference = long.MaxValue;
        int best = total / 2;
        for (int i = 1; i < total; i++)
        {
            leftBytes += cells[i - 1].Cell.Length + 2L;
            long difference = Math.Abs(totalBytes - 2 * leftBytes);
            if (difference >= bestDifference) continue;
            bestDifference = difference;
            best = i;
        }
        return best;
    }

    private static ResultCode TryInsertInteriorCell(MemPage page, ushort idx, byte[] cell)
    {
        var data = page.Data!;
        int hdr = page.HdrOffset;
        int ptr = page.CellOffset + idx * 2;
        uint usable = page.Bt!.UsableSize;
        int cellLen = cell.Length;

        ushort contentStart = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(hdr + 5));
        if (contentStart == 0) contentStart = (ushort)usable;

        int ptrAreaEnd = page.CellOffset + (page.NCell + 1) * 2;
        if (contentStart - cellLen < ptrAreaEnd) return ResultCode.Full;

        var newContent = (ushort)(contentStart - cellLen);
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 5), newContent);
        cell.AsSpan().CopyTo(data.AsSpan(newContent));

        int nAfter = (page.NCell - idx) * 2;
        if (nAfter > 0)
            Array.Copy(data, ptr, data, ptr + 2, nAfter);

        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(ptr), newContent);
        page.NCell++;
        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 3), page.NCell);
        return ResultCode.OK;
    }

    private static ResultCode ReadBlobKey(BtCursor cur, int index, out byte[] key)
    {
        key = Array.Empty<byte>();
        ushort savedIx = cur.Ix;
        var savedState = cur.EState;
        bool savedCache = cur.HasCachedCellInfo;
        try
        {
            cur.Ix = (ushort)index;
            cur.EState = CursorState.Valid;
            cur.HasCachedCellInfo = false;
            uint size = cur.PayloadSize();
            if (size > int.MaxValue) return ResultCode.TooBig;
            key = GC.AllocateUninitializedArray<byte>((int)size);
            return cur.Payload(0, size, key);
        }
        finally
        {
            cur.Ix = savedIx;
            cur.EState = savedState;
            cur.HasCachedCellInfo = savedCache;
        }
    }

    private readonly struct BalanceCell
    {
        internal readonly byte[] Cell;
        internal readonly byte[]? BlobKey;

        internal BalanceCell(byte[] cell, byte[]? blobKey)
        {
            Cell = cell;
            BlobKey = blobKey;
        }
    }

    internal ResultCode BalanceAndInsertPub(BtCursor cur, byte[] newCell, int newCellLen,
        ushort newCellIdx, byte[]? newBlobKey, out bool inserted)
        => BalanceAndInsert(cur, newCell, newCellLen, newCellIdx, newBlobKey, out inserted);

    private static int VarIntLen(ulong v)
    {
        if (v <= 0x7f) return 1;
        if (v <= 0x3fff) return 2;
        int n = 0;
        ulong x = v;
        while (x > 0 && n < 9) { n++; x >>= 7; }
        return n;
    }
}
