using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SatsaviDB.IO;
using SatsaviDB.Types;

namespace SatsaviDB.Storage;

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool TryNextOnCurrentLeaf(this BtCursor cur)
    {
        if (cur.EState != CursorState.Valid)
            return false;

        var page = cur.PPage;
        if (page == null || !page.Leaf)
            return false;

        ushort next = (ushort)(cur.Ix + 1);
        if (next >= page.NCell)
            return false;

        cur.Ix = next;
        return true;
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

    public static bool Eof(this BtCursor? cur)
        => cur == null || (cur.EState != CursorState.Valid && cur.EState != CursorState.SkipNext);

    public static ResultCode TableMoveto(this BtCursor cur, long intKey, int bias, out int pRes)
    {
        pRes = 0;
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;

        var owner = cur.Pbtree!;
        if (cur.EState == CursorState.Valid && cur.PPage?.Leaf == true)
        {
            const int maxLocalAdvance = 8;
            for (int steps = 0; steps <= maxLocalAdvance && cur.EState == CursorState.Valid && cur.PPage?.Leaf == true; steps++)
            {
                var currentPage = cur.PPage;
                if (cur.Ix >= currentPage.NCell)
                    break;

                var currentOff = BTree.GetCellOffsetStatic(currentPage, cur.Ix);
                long currentKey = BTree.ReadCellIntKey(currentPage, currentOff);
                if (currentKey == intKey)
                {
                    pRes = 0;
                    return ResultCode.OK;
                }

                if (currentKey > intKey)
                    break;

                if (steps == maxLocalAdvance)
                    break;

                var nextRc = cur.Next(0);
                if (nextRc != ResultCode.OK)
                    return nextRc;
            }
        }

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
                var cellOff = BTree.GetCellOffsetStatic(page, mid);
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

            cur.Ix = (ushort)childIdx;
            rc = owner.MoveToChildPub(cur, childPgno);
            if (rc != ResultCode.OK) return rc;
        }
    }

    public static ResultCode BlobMoveto(this BtCursor cur, ReadOnlySpan<byte> key, out int pRes)
    {
        pRes = 0;
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;
        if (cur.CurIntKey) return ResultCode.Mismatch;

        if (cur.EState == CursorState.Valid && cur.PPage?.Leaf == true)
        {
            const int maxLocalAdvance = 8;
            for (int steps = 0;
                 steps <= maxLocalAdvance && cur.EState == CursorState.Valid && cur.PPage?.Leaf == true;
                 steps++)
            {
                var currentPage = cur.PPage;
                if (cur.Ix >= currentPage.NCell)
                    break;

                var localRc = CompareCurrentBlobKey(cur, key, out int localCmp);
                if (localRc != ResultCode.OK)
                    return localRc;
                if (localCmp == 0)
                {
                    pRes = 0;
                    return ResultCode.OK;
                }

                if (localCmp > 0 || steps == maxLocalAdvance)
                    break;

                localRc = cur.Next(0);
                if (localRc != ResultCode.OK)
                    return localRc;
            }
        }

        var owner = cur.Pbtree!;
        var rc = owner.MoveToRootPub(cur);
        if (rc == ResultCode.Empty)
        {
            pRes = -1;
            return ResultCode.OK;
        }
        if (rc != ResultCode.OK) return rc;

        while (true)
        {
            var page = cur.PPage!;
            int lo = 0;
            int hi = page.NCell - 1;
            int mid = 0;
            int cmp = -1;

            while (lo <= hi)
            {
                mid = (lo + hi) >> 1;
                cur.Ix = (ushort)mid;
                cur.EState = CursorState.Valid;
                cur.HasCachedCellInfo = false;
                rc = CompareCurrentBlobKey(cur, key, out cmp);
                if (rc != ResultCode.OK) return rc;
                if (cmp == 0) break;
                if (cmp < 0)
                    lo = mid + 1;
                else
                    hi = mid - 1;
            }

            if (page.Leaf)
            {
                cur.Ix = (ushort)(cmp == 0 ? mid : lo);
                cur.EState = cur.Ix < page.NCell ? CursorState.Valid : CursorState.Invalid;
                cur.HasCachedCellInfo = false;
                pRes = cmp;
                return ResultCode.OK;
            }

            int childIdx = cmp == 0 ? mid + 1 : lo;
            uint childPgno = childIdx >= page.NCell
                ? GetRightChild(page)
                : GetChildPgno(page, childIdx);
            cur.Ix = (ushort)childIdx;
            rc = owner.MoveToChildPub(cur, childPgno);
            if (rc != ResultCode.OK) return rc;
        }
    }

    public static ResultCode BlobSeekLowerBound(this BtCursor cur, ReadOnlySpan<byte> key, bool strictGreater, out bool found)
    {
        found = false;
        var rc = cur.BlobMoveto(key, out int pRes);
        if (rc != ResultCode.OK) return rc;

        if (cur.Eof() && cur.PPage?.Leaf == true && cur.PPage.NCell > 0 && cur.Ix >= cur.PPage.NCell)
        {
            cur.Ix = (ushort)(cur.PPage.NCell - 1);
            cur.EState = CursorState.Valid;
            rc = cur.Next(0);
            if (rc != ResultCode.OK) return rc;
        }
        if (cur.Eof()) return ResultCode.OK;

        if (strictGreater && pRes == 0)
        {
            rc = cur.Next(0);
            if (rc != ResultCode.OK) return rc;
        }

        found = !cur.Eof();
        return ResultCode.OK;
    }

    private static ResultCode CompareCurrentBlobKey(BtCursor cur, ReadOnlySpan<byte> key, out int comparison)
    {
        comparison = 0;
        uint size = cur.PayloadSize();
        if (size > int.MaxValue) return ResultCode.TooBig;

        byte[]? rented = null;
        Span<byte> current = size <= 256
            ? stackalloc byte[(int)size]
            : (rented = ArrayPool<byte>.Shared.Rent((int)size)).AsSpan(0, (int)size);
        try
        {
            var rc = cur.Payload(0, size, current);
            if (rc != ResultCode.OK) return rc;
            comparison = cur.PKeyInfo?.Comparer != null
                ? cur.PKeyInfo.Comparer(current, key)
                : current.SequenceCompareTo(key);
            return ResultCode.OK;
        }
        finally
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static ResultCode TableSeekLowerBound(this BtCursor cur, long intKey, bool strictGreater, out bool found)
    {
        found = false;

        var rc = cur.TableMoveto(intKey, 0, out int pRes);
        if (rc != ResultCode.OK)
            return rc;

        if (cur.Eof() && cur.PPage?.Leaf == true && cur.PPage.NCell > 0 && cur.Ix >= cur.PPage.NCell)
        {
            cur.Ix = (ushort)(cur.PPage.NCell - 1);
            cur.EState = CursorState.Valid;
            rc = cur.Next(0);
            if (rc != ResultCode.OK)
                return rc;
        }

        if (cur.Eof())
            return ResultCode.OK;

        if (strictGreater && pRes == 0)
        {
            rc = cur.Next(0);
            if (rc != ResultCode.OK)
                return rc;
        }

        while (!cur.Eof())
        {
            var page = cur.PPage!;
            var cellOff = BTree.GetCellOffsetStatic(page, cur.Ix);
            long currentKey = BTree.ReadCellIntKey(page, cellOff);
            int cmp = currentKey.CompareTo(intKey);

            if (cmp > 0 || (!strictGreater && cmp == 0))
            {
                found = true;
                return ResultCode.OK;
            }

            rc = cur.Next(0);
            if (rc != ResultCode.OK)
                return rc;
        }

        return ResultCode.OK;
    }

    public static ResultCode Payload(this BtCursor cur, uint offset, uint amt, Span<byte> dest)
    {
        if (cur.EState != CursorState.Valid) return ResultCode.Abort;
        var page = cur.PPage!;
        var (cellOff, ci) = GetCurrentCell(cur);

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

    public static ResultCode PayloadPrefix(this BtCursor cur, Span<byte> dest, out uint payloadSize, out uint copied)
    {
        payloadSize = 0;
        copied = 0;
        if (cur.EState != CursorState.Valid) return ResultCode.Abort;

        var page = cur.PPage!;
        var (cellOff, ci) = GetCurrentCell(cur);
        payloadSize = ci.NPayload;
        if (payloadSize == 0 || dest.Length == 0)
            return ResultCode.OK;

        uint amt = Math.Min((uint)dest.Length, payloadSize);
        uint available = ci.NLocal;
        if (available > 0)
        {
            uint take = Math.Min(amt, available);
            page.Data!.AsSpan(cellOff + ci.PayloadOffset, (int)take).CopyTo(dest);
            copied += take;
            if (copied >= amt) return ResultCode.OK;
            dest = dest[(int)take..];
        }

        if (ci.NPayload > ci.NLocal)
        {
            int ovflOffset = cellOff + ci.PayloadOffset + ci.NLocal;
            uint ovflPgno = BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(ovflOffset));
            var rc = ReadOverflow(cur, ovflPgno, 0, amt - copied, dest);
            if (rc == ResultCode.OK) copied = amt;
            return rc;
        }

        return ResultCode.OK;
    }

    public static bool TryGetLocalPayload(this BtCursor cur, out ReadOnlySpan<byte> payload)
    {
        payload = default;
        if (cur.EState != CursorState.Valid)
            return false;

        var page = cur.PPage!;
        var (cellOff, ci) = GetCurrentCell(cur);
        if (ci.NPayload == 0)
        {
            payload = ReadOnlySpan<byte>.Empty;
            return true;
        }

        if (ci.NPayload > ci.NLocal)
            return false;

        payload = page.Data!.AsSpan(cellOff + ci.PayloadOffset, (int)ci.NPayload);
        return true;
    }

    public static bool TryGetLocalPayloadAndIntegerKey(this BtCursor cur, out long intKey, out ReadOnlySpan<byte> payload)
    {
        intKey = 0;
        payload = default;
        if (cur.EState != CursorState.Valid)
            return false;

        var page = cur.PPage!;
        var (cellOff, ci) = GetCurrentCell(cur);
        intKey = ci.NKey;
        if (ci.NPayload == 0)
        {
            payload = ReadOnlySpan<byte>.Empty;
            return true;
        }

        if (ci.NPayload > ci.NLocal)
            return false;

        payload = page.Data!.AsSpan(cellOff + ci.PayloadOffset, (int)ci.NPayload);
        return true;
    }

    private static ResultCode ReadOverflow(BtCursor cur, uint ovflPgno,
        uint offset, uint amt, Span<byte> dest)
    {
        var bt = cur.Bt!;
        uint usable = bt.UsableSize;
        uint remainingChainPages = bt.NPage;

        while (ovflPgno != 0 && amt > 0)
        {
            if (remainingChainPages-- == 0)
                return ResultCode.Corrupt;

            if (ovflPgno == 0 || ovflPgno > bt.NPage)
                return ResultCode.Corrupt;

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
        return amt == 0 ? ResultCode.OK : ResultCode.Corrupt;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint PayloadSize(this BtCursor cur)
    {
        if (cur.EState != CursorState.Valid) return 0;
        return GetCurrentCell(cur).Info.NPayload;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long IntegerKey(this BtCursor cur)
    {
        if (cur.EState != CursorState.Valid) return 0;
        return GetCurrentCell(cur).Info.NKey;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (int CellOffset, CellInfo Info) GetCurrentCell(BtCursor cur)
    {
        var page = cur.PPage!;
        if (cur.HasCachedCellInfo &&
            ReferenceEquals(cur.CachedCellPage, page) &&
            cur.CachedCellIndex == cur.Ix)
        {
            return (cur.CachedCellOffset, cur.CachedCellInfo);
        }

        int cellOff = BTree.GetCellOffsetStatic(page, cur.Ix);
        var ci = BTree.ParseCellStatic(page, cellOff);
        cur.CachedCellPage = page;
        cur.CachedCellIndex = cur.Ix;
        cur.CachedCellOffset = cellOff;
        cur.CachedCellInfo = ci;
        cur.HasCachedCellInfo = true;
        return (cellOff, ci);
    }

    public static ResultCode Insert(this BtCursor cur, in BtreePayload payload, int flags, int seekResult)
    {
        if (cur.EState == CursorState.Fault) return (ResultCode)cur.SkipNext;
        if ((cur.CurFlags & CursorFlags.Write) == 0) return ResultCode.ReadOnly;

        var owner = cur.Pbtree!;
        var bt = cur.Bt!;
        var pager = bt.Pager!;

        bool useCurrentPosition = (flags & (int)BtreeInsertFlags.UseCurrentPosition) != 0;
        if (HasStalePageMetadata(cur.PPage))
        {
            var repositionRc = owner.MoveToRootPub(cur);
            if (repositionRc != ResultCode.OK && repositionRc != ResultCode.Empty)
                return repositionRc;
            useCurrentPosition = false;
            seekResult = 0;
            cur.HasCachedCellInfo = false;
        }
        if (!useCurrentPosition && seekResult == 0 && cur.CurIntKey)
        {
            owner.SeekCount++;
            var rc2 = cur.TableMoveto(payload.NKey, 1, out int sr);
            if (rc2 != ResultCode.OK) return rc2;
            seekResult = sr;
        }
        else if (!useCurrentPosition && seekResult == 0 && payload.PKey != null)
        {
            owner.SeekCount++;
            var rc2 = cur.BlobMoveto(payload.PKey, out int sr);
            if (rc2 != ResultCode.OK) return rc2;
            seekResult = sr;
        }

        var page = cur.PPage!;
        var rc = pager.Write(page.DbPage!);
        if (rc != ResultCode.OK) return rc;

        if (useCurrentPosition && seekResult == 0 && cur.EState == CursorState.Valid)
        {
            var (currentOffset, currentInfo) = GetCurrentCell(cur);
            int newPayloadLength = page.IntKey
                ? (page.Leaf && payload.PData != null ? payload.NData + payload.NZero : 0)
                : payload.PKey?.Length ?? 0;
            bool currentHasOverflow = currentInfo.NPayload > currentInfo.NLocal;
            bool newHasOverflow = newPayloadLength > ComputeLocalPayloadLength(page, newPayloadLength);
            if (!currentHasOverflow && !newHasOverflow)
            {
                if (page.IntKey && page.Leaf && payload.PData != null &&
                    currentInfo.NPayload == (uint)newPayloadLength)
                {
                    var destination = page.Data!.AsSpan(
                        currentOffset + currentInfo.PayloadOffset,
                        newPayloadLength);
                    payload.PData.AsSpan(0, payload.NData).CopyTo(destination);
                    if (payload.NZero > 0)
                        destination.Slice(payload.NData, payload.NZero).Clear();
                    cur.HasCachedCellInfo = false;
                    return ResultCode.OK;
                }

                byte[]? overwriteBuffer = null;
                var overwriteCell = BuildCellInto(cur, payload, out int overwriteLength,
                    out overwriteBuffer, out var overwriteRc);
                if (overwriteRc != ResultCode.OK)
                {
                    if (overwriteBuffer != null) ArrayPool<byte>.Shared.Return(overwriteBuffer);
                    return overwriteRc;
                }
                if (overwriteLength == currentInfo.NSize)
                {
                    overwriteCell.Slice(0, overwriteLength)
                        .CopyTo(page.Data!.AsSpan(currentOffset, overwriteLength));
                    if (overwriteBuffer != null) ArrayPool<byte>.Shared.Return(overwriteBuffer);
                    cur.HasCachedCellInfo = false;
                    return ResultCode.OK;
                }
                if (overwriteBuffer != null) ArrayPool<byte>.Shared.Return(overwriteBuffer);
            }
        }

        cur.HasCachedCellInfo = false;

        if (seekResult == 0)
        {
            if (!CanDropCell(page, cur.Ix))
            {
                cur.EState = CursorState.Invalid;
                return ResultCode.Corrupt;
            }

            var freeRc = FreeCellOverflow(cur, page, cur.Ix);
            if (freeRc != ResultCode.OK)
                return freeRc;

            DropCell(page, cur.Ix);
            page.NCell--;
            int hdrOff = page.HdrOffset;
            BinaryPrimitives.WriteUInt16BigEndian(page.Data!.AsSpan(hdrOff + 3), page.NCell);
        }

        byte[]? rentedCell = null;
        var cellSpan = BuildCellInto(cur, payload, out int cellLen, out rentedCell, out var buildRc);
        if (buildRc != ResultCode.OK)
        {
            if (rentedCell != null) ArrayPool<byte>.Shared.Return(rentedCell);
            return buildRc;
        }

        var rcInsert = InsertCellSpan(cur, page, cur.Ix, cellSpan, cellLen, seekResult);
        if (rcInsert != ResultCode.Full)
        {
            if (rentedCell != null) ArrayPool<byte>.Shared.Return(rentedCell);
            return rcInsert;
        }

        byte[] cellOwned = GC.AllocateUninitializedArray<byte>(cellLen);
        cellSpan.Slice(0, cellLen).CopyTo(cellOwned);
        if (rentedCell != null) ArrayPool<byte>.Shared.Return(rentedCell);
        rc = owner.BalanceAndInsertPub(cur, cellOwned, cellLen, cur.Ix, payload.PKey, out bool inserted);
        if (rc == ResultCode.OK && !inserted)
        {
            rc = InsertAfterSplit(cur, payload.NKey, cellOwned, cellLen);
        }

        return rc == ResultCode.OK && cur.CurIntKey ? ReturnToInsertedRow(cur, payload.NKey) : rc;
    }

    private static ResultCode InsertAfterSplit(BtCursor cur, long rowid, byte[] cell, int cellLength)
    {
        cur.HasCachedCellInfo = false;
        cur.EState = CursorState.Invalid;
        var rc = cur.TableMoveto(rowid, 0, out int difference);
        if (rc != ResultCode.OK) return rc;
        if (difference == 0) return ResultCode.Corrupt;

        var page = cur.PPage!;
        rc = cur.Bt!.Pager!.Write(page.DbPage!);
        if (rc != ResultCode.OK) return rc;
        rc = InsertCellSpan(cur, page, cur.Ix, cell, cellLength, difference);
        if (rc != ResultCode.Full) return rc;
        rc = cur.Pbtree!.BalanceAndInsertPub(cur, cell, cellLength, cur.Ix, null, out bool inserted);
        return rc == ResultCode.OK && !inserted ? ResultCode.Corrupt : rc;
    }

    private static ResultCode ReturnToInsertedRow(BtCursor cur, long rowid)
    {
        cur.HasCachedCellInfo = false;
        cur.EState = CursorState.Invalid;
        var rc = cur.TableMoveto(rowid, 0, out int difference);
        return rc == ResultCode.OK && difference != 0 ? ResultCode.Corrupt : rc;
    }

    public static ResultCode Delete(this BtCursor cur, int flags)
    {
        if (cur.EState != CursorState.Valid) return ResultCode.Abort;
        if ((cur.CurFlags & CursorFlags.Write) == 0) return ResultCode.ReadOnly;
        cur.HasCachedCellInfo = false;

        var pager = cur.Bt!.Pager!;
        var page = cur.PPage!;

        var rc = pager.Write(page.DbPage!);
        if (rc != ResultCode.OK) return rc;

        if (!CanDropCell(page, cur.Ix))
        {
            cur.EState = CursorState.Invalid;
            return ResultCode.Corrupt;
        }

        rc = FreeCellOverflow(cur, page, cur.Ix);
        if (rc != ResultCode.OK) return rc;

        DropCell(page, cur.Ix);
        page.NCell--;

        int hdr = page.HdrOffset;
        BinaryPrimitives.WriteUInt16BigEndian(page.Data!.AsSpan(hdr + 3), page.NCell);

        if (page.NCell == 0 && page.Leaf && cur.IPage > 0)
        {
            rc = ReclaimEmptyLeaf(cur);
            if (rc != ResultCode.OK) return rc;
            return ResultCode.OK;
        }

        if (page.NCell == 0 || cur.Ix >= page.NCell)
            cur.EState = CursorState.Invalid;
        else
            cur.EState = CursorState.Valid;

        return ResultCode.OK;
    }

    internal static ResultCode TryOverwriteLocalPayload(
        this BtCursor cur,
        int payloadOffset,
        ReadOnlySpan<byte> replacement,
        out bool overwritten)
    {
        overwritten = false;
        if (cur.EState != CursorState.Valid)
            return ResultCode.Abort;
        if ((cur.CurFlags & CursorFlags.Write) == 0)
            return ResultCode.ReadOnly;

        var page = cur.PPage;
        if (page == null || !page.Leaf || !page.IntKey || payloadOffset < 0)
            return ResultCode.OK;

        var (cellOffset, info) = GetCurrentCell(cur);
        if (info.NPayload != info.NLocal ||
            payloadOffset > info.NLocal - replacement.Length)
            return ResultCode.OK;

        var rc = cur.Bt!.Pager!.Write(page.DbPage!);
        if (rc != ResultCode.OK)
            return rc;

        replacement.CopyTo(page.Data!.AsSpan(
            cellOffset + info.PayloadOffset + payloadOffset,
            replacement.Length));
        overwritten = true;
        return ResultCode.OK;
    }

    private static ResultCode ReclaimEmptyLeaf(BtCursor cur)
    {
        var owner = cur.Pbtree!;
        var emptyLeaf = cur.PPage!;
        var parent = cur.ApPage[cur.IPage - 1]!;
        int childIndex = FindChildIndex(parent, emptyLeaf.Pgno);
        if (childIndex < 0)
            return ResultCode.Corrupt;

        var rc = cur.Bt!.Pager!.Write(parent.DbPage!);
        if (rc != ResultCode.OK) return rc;

        if (parent.NCell == 0)
        {
            if (GetRightChild(parent) != emptyLeaf.Pgno)
                return ResultCode.Corrupt;

            owner.ConvertToEmptyLeaf(parent, emptyLeaf.Flags);
            rc = owner.FreePage(emptyLeaf.Pgno);
            if (rc != ResultCode.OK) return rc;

            owner.ReleasePage(emptyLeaf);
            cur.IPage--;
            cur.PPage = parent;
            cur.ApPage[cur.IPage] = null;
            cur.Ix = 0;
            cur.EState = CursorState.Invalid;
            return cur.IPage > 0 ? ReclaimEmptyLeaf(cur) : ResultCode.OK;
        }

        int separatorIndex;
        if (childIndex == 0)
        {
            separatorIndex = 0;
        }
        else if (childIndex < parent.NCell)
        {
            separatorIndex = childIndex - 1;
            int precedingOffset = BTree.GetCellOffsetStatic(parent, separatorIndex);
            uint precedingChild = BinaryPrimitives.ReadUInt32BigEndian(
                parent.Data!.AsSpan(precedingOffset, 4));
            int followingOffset = BTree.GetCellOffsetStatic(parent, childIndex);
            BinaryPrimitives.WriteUInt32BigEndian(
                parent.Data.AsSpan(followingOffset, 4), precedingChild);
        }
        else
        {
            if (parent.NCell == 0)
                return ResultCode.Corrupt;
            separatorIndex = parent.NCell - 1;
            int separatorOffset = BTree.GetCellOffsetStatic(parent, separatorIndex);
            uint newRightChild = BinaryPrimitives.ReadUInt32BigEndian(
                parent.Data!.AsSpan(separatorOffset, 4));
            BinaryPrimitives.WriteUInt32BigEndian(
                parent.Data.AsSpan(parent.HdrOffset + 8, 4), newRightChild);
        }

        rc = FreeCellOverflow(cur, parent, separatorIndex);
        if (rc != ResultCode.OK) return rc;
        DropCell(parent, separatorIndex);
        parent.NCell--;
        BinaryPrimitives.WriteUInt16BigEndian(
            parent.Data!.AsSpan(parent.HdrOffset + 3, 2), parent.NCell);

        rc = owner.FreePage(emptyLeaf.Pgno);
        if (rc != ResultCode.OK) return rc;

        if (cur.IPage == 1 && parent.NCell == 0)
        {
            rc = owner.TryCollapseRoot(parent);
            if (rc != ResultCode.OK) return rc;
        }

        rc = owner.MoveToRootPub(cur);
        if (rc != ResultCode.OK && rc != ResultCode.Empty) return rc;
        cur.EState = CursorState.Invalid;
        return ResultCode.OK;
    }

    private static int FindChildIndex(MemPage parent, uint childPgno)
    {
        for (int i = 0; i < parent.NCell; i++)
        {
            if (GetChildPgno(parent, i) == childPgno)
                return i;
        }
        return GetRightChild(parent) == childPgno ? parent.NCell : -1;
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
        var cellOff = BTree.GetCellOffsetStatic(page, idx);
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
        if (contentStart - cellLen < ptrAreaEnd)
        {
            CompactPage(page);
            contentStart = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(hdr + 5));
            if (contentStart == 0) contentStart = (ushort)usable;
            if (contentStart - cellLen < ptrAreaEnd) return ResultCode.Full;
        }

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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasStalePageMetadata(MemPage? page)
    {
        if (page == null)
            return false;
        if (page.Data == null || page.DbPage == null)
            return true;
        if (!ReferenceEquals(page, page.DbPage.BtPageHelper))
            return true;

        int hdr = page.Pgno == 1 ? DbHeader.HeaderSize : 0;
        var flags = (PageTypeFlags)page.Data[hdr];
        ushort count = BinaryPrimitives.ReadUInt16BigEndian(page.Data.AsSpan(hdr + 3));
        return page.Flags != flags || page.NCell != count;
    }

    private static ResultCode InsertCell(BtCursor cur, MemPage page,
        ushort idx, byte[] cell, int cellLen, int seekResult)
        => InsertCellSpan(cur, page, idx, cell.AsSpan(), cellLen, seekResult);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CanDropCell(MemPage page, int idx)
        => page.NCell > 0 && (uint)idx < page.NCell;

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

        AddFreeBlock(page, cellOff, ci.NSize);
    }

    private static void AddFreeBlock(MemPage page, int offset, int size)
    {
        var data = page.Data!;
        int hdr = page.HdrOffset;
        if (size < 4)
        {
            data[hdr + 7] = (byte)Math.Min(255, data[hdr + 7] + size);
            return;
        }

        ushort previous = 0;
        ushort current = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(hdr + 1));
        while (current != 0 && current < offset)
        {
            previous = current;
            current = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(current));
        }

        int mergedOffset = offset;
        int mergedSize = size;
        ushort mergedNext = current;
        if (current != 0 && offset + size == current)
        {
            mergedSize += BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(current + 2));
            mergedNext = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(current));
        }

        if (previous != 0)
        {
            int previousSize = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(previous + 2));
            if (previous + previousSize == offset)
            {
                mergedOffset = previous;
                mergedSize += previousSize;
            }
            else
            {
                BinaryPrimitives.WriteUInt16BigEndian(
                    data.AsSpan(previous), checked((ushort)mergedOffset));
            }
        }
        else
        {
            BinaryPrimitives.WriteUInt16BigEndian(
                data.AsSpan(hdr + 1), checked((ushort)mergedOffset));
        }

        BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(mergedOffset), mergedNext);
        BinaryPrimitives.WriteUInt16BigEndian(
            data.AsSpan(mergedOffset + 2), checked((ushort)mergedSize));
    }

    private static ResultCode FreeCellOverflow(BtCursor cur, MemPage page, int idx)
    {
        int cellOffset = BTree.GetCellOffsetStatic(page, idx);
        var cellInfo = BTree.ParseCellStatic(page, cellOffset);
        if (cellInfo.NPayload <= cellInfo.NLocal)
            return ResultCode.OK;

        int overflowOffset = cellOffset + cellInfo.PayloadOffset + cellInfo.NLocal;
        uint overflowPage = BinaryPrimitives.ReadUInt32BigEndian(
            page.Data!.AsSpan(overflowOffset, 4));
        var owner = cur.Pbtree!;
        var bt = cur.Bt!;
        uint remainingPages = bt.NPage;

        while (overflowPage != 0)
        {
            if (remainingPages-- == 0 || overflowPage <= 1 || overflowPage > bt.NPage)
                return ResultCode.Corrupt;

            var rc = bt.Pager!.Get(overflowPage, out var overflowDbPage);
            if (rc != ResultCode.OK) return rc;
            uint next = BinaryPrimitives.ReadUInt32BigEndian(
                Pager.GetData(overflowDbPage!).AsSpan(0, 4));
            bt.Pager.Unref(overflowDbPage!);

            rc = owner.FreePage(overflowPage);
            if (rc != ResultCode.OK) return rc;
            overflowPage = next;
        }
        return ResultCode.OK;
    }

    private static void CompactPage(MemPage page)
    {
        var data = page.Data!;
        int hdr = page.HdrOffset;
        uint usable = page.Bt?.UsableSize ?? (uint)data.Length;
        int count = page.NCell;
        int ptrAreaEnd = page.CellOffset + count * 2;

        if (count == 0)
        {
            ushort emptyStart = (ushort)(usable == 65536 ? 0 : usable);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 5), emptyStart);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 1), 0);
            data[hdr + 7] = 0;
            return;
        }

        int[]? rentedOffsets = null;
        int[]? rentedSizes = null;
        byte[]? scratch = null;
        Span<int> offsets = count <= 128
            ? stackalloc int[count]
            : (rentedOffsets = ArrayPool<int>.Shared.Rent(count)).AsSpan(0, count);
        Span<int> sizes = count <= 128
            ? stackalloc int[count]
            : (rentedSizes = ArrayPool<int>.Shared.Rent(count)).AsSpan(0, count);
        int totalCellBytes = 0;
        try
        {
            for (int i = 0; i < count; i++)
            {
                int cellOff = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(page.CellOffset + i * 2));
                var ci = BTree.ParseCellStatic(page, cellOff);
                if (ci.NSize < 0 || cellOff < 0 || cellOff + ci.NSize > usable)
                    return;
                offsets[i] = cellOff;
                sizes[i] = ci.NSize;
                totalCellBytes += ci.NSize;
            }

            int contentStart = (int)usable - totalCellBytes;
            if (contentStart < ptrAreaEnd)
                return;

            scratch = ArrayPool<byte>.Shared.Rent(totalCellBytes);
            int scratchPos = 0;
            for (int i = 0; i < count; i++)
            {
                data.AsSpan(offsets[i], sizes[i]).CopyTo(scratch.AsSpan(scratchPos, sizes[i]));
                offsets[i] = scratchPos;
                scratchPos += sizes[i];
            }

            int cur = (int)usable;
            for (int i = count - 1; i >= 0; i--)
            {
                int size = sizes[i];
                cur -= size;
                scratch.AsSpan(offsets[i], size).CopyTo(data.AsSpan(cur, size));
                BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(page.CellOffset + i * 2), (ushort)cur);
            }

            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 5), (ushort)contentStart);
            BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(hdr + 1), 0);
            data[hdr + 7] = 0;
            int clearFrom = ptrAreaEnd;
            if (clearFrom < contentStart)
                data.AsSpan(clearFrom, contentStart - clearFrom).Clear();
        }
        finally
        {
            if (scratch != null) ArrayPool<byte>.Shared.Return(scratch);
            if (rentedOffsets != null) ArrayPool<int>.Shared.Return(rentedOffsets);
            if (rentedSizes != null) ArrayPool<int>.Shared.Return(rentedSizes);
        }
    }

    internal static byte[] BuildCell(BtCursor cur, in BtreePayload p, out int cellLen)
    {
        byte[]? rented = null;
        var span = BuildCellInto(cur, p, out cellLen, out rented, out var rc);
        if (rc != ResultCode.OK)
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            cellLen = 0;
            return Array.Empty<byte>();
        }
        var result = GC.AllocateUninitializedArray<byte>(cellLen);
        span.Slice(0, cellLen).CopyTo(result);
        if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        return result;
    }

    internal static ResultCode BuildCellOwned(BtCursor cur, in BtreePayload payload, out byte[] cell)
    {
        cell = Array.Empty<byte>();
        byte[]? rented = null;
        var span = BuildCellInto(cur, payload, out int cellLen, out rented, out var rc);
        if (rc != ResultCode.OK)
        {
            if (rented != null) ArrayPool<byte>.Shared.Return(rented);
            return rc;
        }

        cell = GC.AllocateUninitializedArray<byte>(cellLen);
        span.Slice(0, cellLen).CopyTo(cell);
        if (rented != null) ArrayPool<byte>.Shared.Return(rented);
        return ResultCode.OK;
    }

    private static Span<byte> BuildCellInto(BtCursor cur, in BtreePayload p, out int cellLen, out byte[]? rented, out ResultCode rc)
    {
        var page = cur.PPage!;

        int dataLen = p.NData;
        int zeroLen = p.NZero;
        int keyLen = p.PKey?.Length ?? 0;
        int payloadLen = page.IntKey
            ? (page.Leaf && p.PData != null ? dataLen + zeroLen : 0)
            : keyLen;
        int localPayloadLen = ComputeLocalPayloadLength(page, payloadLen);
        bool hasOverflow = payloadLen > localPayloadLen;
        uint firstOverflowPage = 0;

        rc = ResultCode.OK;
        cellLen = 0;
        rented = null;

        if (hasOverflow)
        {
            ReadOnlySpan<byte> payloadSource = page.IntKey
                ? (p.PData == null ? ReadOnlySpan<byte>.Empty : p.PData.AsSpan(0, dataLen))
                : (p.PKey == null ? ReadOnlySpan<byte>.Empty : p.PKey.AsSpan(0, keyLen));

            rc = WriteOverflowPayload(cur, payloadSource, payloadLen, page.IntKey ? zeroLen : 0, localPayloadLen, out firstOverflowPage);
            if (rc != ResultCode.OK)
                return Span<byte>.Empty;
        }

        int maxSize = (page.Leaf ? 0 : 4) + 9 + 9 + localPayloadLen + (hasOverflow ? 4 : 0) + 16;

        rented = ArrayPool<byte>.Shared.Rent(maxSize);
        if (object.ReferenceEquals(rented, p.PData) || object.ReferenceEquals(rented, p.PKey))
        {
            ArrayPool<byte>.Shared.Return(rented);
            rented = new byte[maxSize];
        }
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
                pos += CopyPayloadSlice(p.PData.AsSpan(0, p.NData), p.NZero, 0, localPayloadLen, buf.Slice(pos));
                if (hasOverflow)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(pos, 4), firstOverflowPage);
                    pos += 4;
                }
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
                p.PKey.AsSpan(0, localPayloadLen).CopyTo(buf.Slice(pos));
                pos += localPayloadLen;
                if (hasOverflow)
                {
                    BinaryPrimitives.WriteUInt32BigEndian(buf.Slice(pos, 4), firstOverflowPage);
                    pos += 4;
                }
            }
        }

        cellLen = pos;
        return buf;
    }

    private static int ComputeLocalPayloadLength(MemPage page, int payloadLen)
    {
        if (payloadLen <= 0)
            return 0;

        uint usable = page.Bt != null
            ? page.Bt.UsableSize
            : page.Data != null
                ? (uint)page.Data.Length
                : DbHeader.DefaultPageSize;
        uint maxLocal;
        if (page.MaxLocal != 0)
            maxLocal = page.MaxLocal;
        else if (page.IntKey && page.Leaf)
            maxLocal = page.Bt != null ? page.Bt.MaxLeaf : usable - 35;
        else
            maxLocal = page.Bt != null ? page.Bt.MaxLocal : (usable - 12) * 64 / 255 - 23;

        uint minLocal;
        if (page.MinLocal != 0)
            minLocal = page.MinLocal;
        else if (page.IntKey && page.Leaf)
            minLocal = page.Bt != null ? page.Bt.MinLeaf : (usable - 12) * 32 / 255 - 23;
        else
            minLocal = page.Bt != null ? page.Bt.MinLocal : (usable - 12) * 32 / 255 - 23;

        uint payload = (uint)payloadLen;
        if (payload <= maxLocal)
            return payloadLen;

        uint minV = minLocal + ((payload - minLocal) % (usable - 4));
        return (int)(minV <= maxLocal ? minV : minLocal);
    }

    private static ResultCode WriteOverflowPayload(BtCursor cur, ReadOnlySpan<byte> payload,
        int payloadLen, int zeroLen, int offset, out uint firstPage)
    {
        firstPage = 0;
        var owner = cur.Pbtree!;
        var bt = cur.Bt!;
        int usablePayload = (int)bt.UsableSize - 4;
        int remaining = payloadLen - offset;
        MemPage? previous = null;

        while (remaining > 0)
        {
            var rc = owner.AllocatePage(out var page, out uint pgno);
            if (rc != ResultCode.OK)
            {
                owner.ReleasePage(previous);
                return rc;
            }

            if (firstPage == 0)
                firstPage = pgno;

            if (previous != null)
            {
                BinaryPrimitives.WriteUInt32BigEndian(previous.Data!.AsSpan(0, 4), pgno);
                owner.ReleasePage(previous);
            }

            var data = page!.Data!;
            data.AsSpan().Clear();
            int take = Math.Min(remaining, usablePayload);
            CopyPayloadSlice(payload, zeroLen, offset, take, data.AsSpan(4));
            offset += take;
            remaining -= take;
            previous = page;
        }

        if (previous != null)
        {
            BinaryPrimitives.WriteUInt32BigEndian(previous.Data!.AsSpan(0, 4), 0);
            owner.ReleasePage(previous);
        }

        return ResultCode.OK;
    }

    private static int CopyPayloadSlice(ReadOnlySpan<byte> payload, int zeroLen, int offset, int count, Span<byte> dest)
    {
        int copied = 0;
        int dataAvailable = Math.Max(0, payload.Length - offset);
        if (dataAvailable > 0)
        {
            int takeData = Math.Min(count, dataAvailable);
            payload.Slice(offset, takeData).CopyTo(dest);
            copied += takeData;
        }

        int zeroCount = count - copied;
        if (zeroCount > 0)
        {
            dest.Slice(copied, zeroCount).Clear();
            copied += zeroCount;
        }

        return copied;
    }
}
