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

    public static long RowCountEst(BtCursor cur)
    {
        if (cur.PPage == null) return 0;
        return cur.PPage.NCell;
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
        // An interior root with no separator cells still owns its right child.
        // This shape can exist transiently when deletion removes one of the two
        // children of a root and the remaining child is too large to collapse
        // into page 1.
        cur.EState = page.NCell > 0 || !page.Leaf
            ? CursorState.Valid
            : CursorState.Invalid;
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

    internal ResultCode MoveToRootPub(BtCursor cur) => MoveToRoot(cur);
    internal ResultCode MoveToChildPub(BtCursor cur, uint pgno) => MoveToChild(cur, pgno);
    internal ResultCode MoveToParentPub(BtCursor cur) => MoveToParent(cur);

    internal ResultCode CountEntries(BtCursor cur, out long count)
    {
        count = 0;
        if (cur.PgnoRoot == 0)
            return ResultCode.OK;

        return CountEntriesOnPage(cur.PgnoRoot, 0, ref count);
    }

    private ResultCode CountEntriesOnPage(uint pgno, int depth, ref long count)
    {
        if (pgno == 0 || depth >= BTreeConstants.MaxDepth)
            return ResultCode.Corrupt;

        ResultCode rc = GetPage(pgno, out MemPage? page);
        if (rc != ResultCode.OK || page == null)
            return rc;

        try
        {
            // This engine keeps interior cells as duplicated separators for
            // both table and index B-trees. Logical records live on leaves.
            if (page.Leaf)
                count = checked(count + page.NCell);

            if (page.Leaf)
                return ResultCode.OK;

            for (int i = 0; i < page.NCell; i++)
            {
                int cellOffset = GetCellOffset(page, i);
                if (cellOffset < 0 || cellOffset + 4 > page.Data!.Length)
                    return ResultCode.Corrupt;

                uint child = BinaryPrimitives.ReadUInt32BigEndian(page.Data.AsSpan(cellOffset, 4));
                rc = CountEntriesOnPage(child, depth + 1, ref count);
                if (rc != ResultCode.OK)
                    return rc;
            }

            int rightOffset = page.HdrOffset + 8;
            if (rightOffset < 0 || rightOffset + 4 > page.Data!.Length)
                return ResultCode.Corrupt;

            uint rightChild = BinaryPrimitives.ReadUInt32BigEndian(page.Data.AsSpan(rightOffset, 4));
            return CountEntriesOnPage(rightChild, depth + 1, ref count);
        }
        catch (OverflowException)
        {
            return ResultCode.TooBig;
        }
        finally
        {
            ReleasePage(page);
        }
    }
}
