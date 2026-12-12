using System.Buffers.Binary;

namespace SatsaviDB.Storage;

internal sealed partial class BTree
{
    public ResultCode DropTable(uint tableRoot, out int moved)
    {
        moved = 0;
        for (BtCursor? cursor = Bt!.Cursors; cursor != null; cursor = cursor.Next)
        {
            if (cursor.PgnoRoot == tableRoot)
                return ResultCode.Locked;
        }

        var rc = ClearTable(tableRoot, out _);
        return rc == ResultCode.OK ? FreePage(tableRoot) : rc;
    }

    public ResultCode ClearTable(uint tableRoot, out long nChange)
    {
        nChange = 0;
        var bt = Bt!;
        if (bt.Page1 == null || bt.Pager == null)
            return ResultCode.Error;

        long remainingPages = bt.NPage;
        return ReleaseSubtree(tableRoot, isRoot: true, ref remainingPages, ref nChange);
    }

    internal ResultCode FreeOverflowChain(uint firstPage)
    {
        var bt = Bt!;
        uint remainingPages = bt.NPage;
        uint overflowPage = firstPage;
        while (overflowPage != 0)
        {
            if (remainingPages-- == 0 || overflowPage <= 1 || overflowPage > bt.NPage)
                return ResultCode.Corrupt;

            var rc = bt.Pager!.Get(overflowPage, out var overflowDbPage);
            if (rc != ResultCode.OK) return rc;
            uint next = BinaryPrimitives.ReadUInt32BigEndian(Pager.GetData(overflowDbPage!).AsSpan(0, 4));
            bt.Pager.Unref(overflowDbPage!);

            rc = FreePage(overflowPage);
            if (rc != ResultCode.OK) return rc;
            overflowPage = next;
        }
        return ResultCode.OK;
    }

    private ResultCode ReleaseSubtree(uint pgno, bool isRoot, ref long remainingPages, ref long entryCount)
    {
        if (remainingPages-- <= 0 || pgno <= 1 || pgno > Bt!.NPage)
            return ResultCode.Corrupt;

        var rc = GetPage(pgno, out var page);
        if (rc != ResultCode.OK) return rc;
        try
        {
            for (int i = 0; i < page!.NCell; i++)
            {
                int offset = GetCellOffsetStatic(page, i);
                if (!page.Leaf)
                {
                    uint child = BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(offset, 4));
                    rc = ReleaseSubtree(child, isRoot: false, ref remainingPages, ref entryCount);
                    if (rc != ResultCode.OK) return rc;
                }

                rc = FreeCellOverflow(page, offset);
                if (rc != ResultCode.OK) return rc;
            }

            if (page.Leaf)
            {
                entryCount += page.NCell;
            }
            else
            {
                uint rightChild = BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(page.HdrOffset + 8, 4));
                rc = ReleaseSubtree(rightChild, isRoot: false, ref remainingPages, ref entryCount);
                if (rc != ResultCode.OK) return rc;
            }

            if (isRoot)
            {
                rc = Bt!.Pager!.Write(page.DbPage!);
                if (rc == ResultCode.OK)
                    ConvertToEmptyLeaf(page, page.Flags);
                return rc;
            }
        }
        finally
        {
            ReleasePage(page);
        }

        return FreePage(pgno);
    }

    internal ResultCode FreeCellOverflow(MemPage page, int cellOffset)
    {
        var cell = ParseCellStatic(page, cellOffset);
        if (cell.NPayload <= cell.NLocal)
            return ResultCode.OK;
        int pointer = cellOffset + cell.PayloadOffset + cell.NLocal;
        return FreeOverflowChain(BinaryPrimitives.ReadUInt32BigEndian(page.Data!.AsSpan(pointer, 4)));
    }
}
