using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecutePageCount(in VdbeOp op, Mem[] registers)
    {
        long pageCount = _v.Btree == null
            ? 0
            : op.P1 == 1
                ? _v.Btree.FreelistCount()
                : _v.Btree.LastPage();
        registers[op.P2].SetInt64(pageCount);
    }

    private void ExecuteMaxPageCount(in VdbeOp op, Mem[] registers)
    {
        if (op.P3 > 0)
            _v.Btree?.MaxPageCount((uint)op.P3);
        registers[op.P2].SetInt64(_v.Btree?.LastPage() ?? 0);
    }

    private void ExecuteReadDatabasePageSize(in VdbeOp op, Mem[] registers)
    {
        int pageSize = _v.Btree?.GetPageSize() ?? (int)DbHeader.DefaultPageSize;
        registers[op.P2].SetInt64(pageSize);
    }

    private void ExecuteResetChangeCount()
    {
        _v.NChange = 0;
    }

    private void ExecuteCount(in VdbeOp op, Mem[] registers)
        => registers[op.P2].SetInt64(ReadCount(op.P1));

    private long ReadCount(int cursorNumber)
    {
        var cursor = _v.Cursor(cursorNumber);
        long count = 0;
        if (cursor != null)
        {
            if (cursor.PVCur is JsonTableCursorState jsonState)
            {
                count = jsonState.CountRows();
            }
            else if (cursor.FtsTable != null)
            {
                count = cursor.FtsMatchRows?.Count ?? cursor.FtsTable.Docs.Count;
            }
            else if (cursor.Fts5VocabRows != null)
            {
                count = cursor.Fts5VocabRows.Count;
            }
            else if (cursor.RTreeTable != null && cursor.RTreeMatchRowids == null)
            {
                count = cursor.RTreeTable.Entries.Count;
            }
            else if (cursor.IsEphemeral && cursor.EphRows != null)
            {
                count = cursor.EphRowCount;
            }
            else if (cursor.PBtCursor != null)
            {
                ResultCode rc = cursor.PBtCursor.Pbtree!.CountEntries(cursor.PBtCursor, out count);
                if (rc != ResultCode.OK)
                {
                    count = 0;
                    cursor.PBtCursor.First(out int result);
                    while (result == 0 && cursor.PBtCursor.EState == CursorState.Valid)
                    {
                        count++;
                        rc = cursor.PBtCursor.Next(0);
                        if (rc != ResultCode.OK || cursor.PBtCursor.Eof())
                            break;
                    }
                }
            }
            else if (cursor.IndexData != null)
            {
                count = cursor.IndexData.Entries.Count;
            }
        }

        return count;
    }
}
