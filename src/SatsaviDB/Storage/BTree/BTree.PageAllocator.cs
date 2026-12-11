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
        dbPage!.BtPageHelper = page;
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
            else
            {
                bt.Pager!.PageCount(out int n);
                if ((uint)n > bt.NPage)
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

        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(DbHeader.SchemaFormatOffset), FileFormatVersion.Baseline);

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
        dbPage!.BtPageHelper = page;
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

    internal ResultCode AllocatePage(out MemPage? page, out uint pgno)
    {
        page = null;
        pgno = 0;
        var bt = Bt!;

        if (bt.Page1?.Data != null)
        {
            var header = bt.Page1.Data;
            uint freeHead = BinaryPrimitives.ReadUInt32BigEndian(
                header.AsSpan(DbHeader.FreelistHeadOffset));
            uint freeCount = BinaryPrimitives.ReadUInt32BigEndian(
                header.AsSpan(DbHeader.FreelistCountOffset));
            if (freeCount > 0)
            {
                if (freeHead <= 1 || freeHead > bt.NPage)
                    return ResultCode.Corrupt;

                var reuseRc = bt.Pager!.Get(freeHead, out var reusedDbPage);
                if (reuseRc != ResultCode.OK) return reuseRc;
                uint nextFree = BinaryPrimitives.ReadUInt32BigEndian(
                    Pager.GetData(reusedDbPage!).AsSpan(0, 4));
                if (freeCount > 1 && (nextFree <= 1 || nextFree > bt.NPage))
                {
                    bt.Pager.Unref(reusedDbPage!);
                    return ResultCode.Corrupt;
                }

                reuseRc = bt.Pager.Write(bt.Page1.DbPage!);
                if (reuseRc == ResultCode.OK)
                    reuseRc = bt.Pager.Write(reusedDbPage!);
                if (reuseRc != ResultCode.OK)
                {
                    bt.Pager.Unref(reusedDbPage!);
                    return reuseRc;
                }

                BinaryPrimitives.WriteUInt32BigEndian(
                    header.AsSpan(DbHeader.FreelistHeadOffset),
                    freeCount == 1 ? 0 : nextFree);
                BinaryPrimitives.WriteUInt32BigEndian(
                    header.AsSpan(DbHeader.FreelistCountOffset), freeCount - 1);
                reusedDbPage!.BtPageHelper = null;
                Pager.GetData(reusedDbPage).AsSpan(0, (int)bt.UsableSize).Clear();

                pgno = freeHead;
                page = new MemPage
                {
                    Bt = bt,
                    Data = Pager.GetData(reusedDbPage),
                    DbPage = reusedDbPage,
                    Pgno = pgno,
                    HdrOffset = 0,
                };
                reusedDbPage.BtPageHelper = page;
                return ResultCode.OK;
            }
        }

        if (bt.Page1?.DbPage == null)
            return ResultCode.Corrupt;

        if (!bt.Pager!.UsesWal)
        {
            var headerWriteRc = bt.Pager.Write(bt.Page1.DbPage);
            if (headerWriteRc != ResultCode.OK)
                return headerWriteRc;
        }

        bt.NPage++;
        pgno = bt.NPage;

        var rc = bt.Pager.Get(pgno, out var dbPage, PagerGetFlags.NoContent);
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
        dbPage!.BtPageHelper = page;
        return ResultCode.OK;
    }

    internal ResultCode FreePage(uint pgno)
    {
        var bt = Bt!;
        if (pgno <= 1 || pgno > bt.NPage || bt.Page1?.Data == null)
            return ResultCode.Corrupt;

        var rc = bt.Pager!.Get(pgno, out var dbPage);
        if (rc != ResultCode.OK) return rc;
        try
        {
            rc = bt.Pager.Write(bt.Page1.DbPage!);
            if (rc != ResultCode.OK) return rc;
            rc = bt.Pager.Write(dbPage!);
            if (rc != ResultCode.OK) return rc;

            var header = bt.Page1.Data;
            uint oldHead = BinaryPrimitives.ReadUInt32BigEndian(
                header.AsSpan(DbHeader.FreelistHeadOffset));
            uint oldCount = BinaryPrimitives.ReadUInt32BigEndian(
                header.AsSpan(DbHeader.FreelistCountOffset));
            if (oldCount == uint.MaxValue) return ResultCode.Full;

            var data = Pager.GetData(dbPage!);
            data.AsSpan(0, (int)bt.UsableSize).Clear();
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(0, 4), oldHead);
            dbPage!.BtPageHelper = null;
            BinaryPrimitives.WriteUInt32BigEndian(
                header.AsSpan(DbHeader.FreelistHeadOffset), pgno);
            BinaryPrimitives.WriteUInt32BigEndian(
                header.AsSpan(DbHeader.FreelistCountOffset), oldCount + 1);
            return ResultCode.OK;
        }
        finally
        {
            bt.Pager.Unref(dbPage!);
        }
    }

    internal uint FreelistCount()
        => Bt?.Page1?.Data is { } data
            ? BinaryPrimitives.ReadUInt32BigEndian(
                data.AsSpan(DbHeader.FreelistCountOffset))
            : 0;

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
}
