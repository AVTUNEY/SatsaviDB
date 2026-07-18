using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ExecuteRowidRangeResult(in VdbeOp op, int nextPc)
    {
        var cur = _v.Cursor(op.P1);
        if (cur?.PBtCursor == null || cur.NullRow)
        {
            return false;
        }

        long rowid = cur.PBtCursor.IntegerKey();
        if ((op.P5 & 0x02) != 0)
        {
            long upper = op.P4.I64;
            if (((op.P5 & 0x01) != 0) ? rowid > upper : rowid >= upper)
            {
                cur.NullRow = true;
                return false;
            }
        }

        _frame.EnsureResultRow(1);
        _frame.ResultRow[0].SetInt64(rowid);

        var rc2 = cur.PBtCursor.Next(0);
        if (rc2 == ResultCode.OK && !cur.PBtCursor.Eof())
        {
            cur.NullRow = false;
            InvalidateCursorRowCache(cur);
            _v.CacheCtr++;
        }
        else
        {
            cur.NullRow = true;
        }

        _v.Pc = nextPc;
        return true;

    }

    private bool ExecuteIsNullRowidResult(in VdbeOp op, int nextPc)
    {
        var cur = _v.Cursor(op.P1);
        if (cur?.PBtCursor == null || cur.NullRow)
        {
            return false;
        }

        while (true)
        {
            bool isNull = TryReadColumnIsNullFast(cur, op.P3, cacheCtr: null, out bool columnIsNull) &&
                          columnIsNull;
            long rowid = isNull ? cur.PBtCursor.IntegerKey() : 0;

            var rc2 = cur.PBtCursor.Next(0);
            if (rc2 == ResultCode.OK && !cur.PBtCursor.Eof())
            {
                cur.NullRow = false;
            }
            else
            {
                cur.NullRow = true;
            }

            if (isNull)
            {
                _frame.EnsureResultRow(1);
                _frame.ResultRow[0].SetInt64(rowid);
                _v.Pc = nextPc;
                return true;
            }

            if (cur.NullRow)
            {
                return false;
            }
        }

    }

    private bool ExecuteIndexRowidKeyResult(in VdbeOp op, int nextPc)
    {
        var cur = _v.Cursor(op.P1);
        if (UsesNativePersistentIndex(cur))
        {
            if (cur!.NullRow || !TryGetPersistentIndexEntry(cur, out var nativeEntry) ||
                (uint)op.P3 >= (uint)nativeEntry.Keys.Length)
            {
                return false;
            }
            _frame.EnsureResultRow(2);
            _frame.ResultRow[0].SetInt64(nativeEntry.Rowid);
            ShallowCopy(nativeEntry.Keys[op.P3], ref _frame.ResultRow[1]);
            AdvancePersistentIndex(cur);
            _v.Pc = nextPc;
            return true;
        }
        if (cur?.IndexData == null ||
            cur.NullRow ||
            cur.IndexReadIdx < 0 ||
            cur.IndexReadIdx >= cur.IndexData.Entries.Count)
        {
            return false;
        }

        var entry = cur.IndexData.Entries[cur.IndexReadIdx];
        int keyColumn = op.P3;
        if ((uint)keyColumn >= (uint)entry.Keys.Length)
        {
            return false;
        }

        _frame.EnsureResultRow(2);

        _frame.ResultRow[0].SetInt64(entry.Rowid);
        ShallowCopy(entry.Keys[keyColumn], ref _frame.ResultRow[1]);

        cur.IndexReadIdx++;
        if (cur.IndexReadIdx < cur.IndexData.Entries.Count)
        {
            cur.NullRow = false;
            InvalidateCursorRowCache(cur);
            _v.CacheCtr++;
        }
        else
        {
            cur.NullRow = true;
        }

        _v.Pc = nextPc;
        return true;

    }

    private bool ExecuteIndexRowidResult(in VdbeOp op, int nextPc)
    {
        var cur = _v.Cursor(op.P1);
        if (UsesNativePersistentIndex(cur))
        {
            if (cur!.NullRow || !TryGetPersistentIndexEntry(cur, out var nativeEntry))
            {
                return false;
            }
            _frame.EnsureResultRow(1);
            _frame.ResultRow[0].SetInt64(nativeEntry.Rowid);
            AdvancePersistentIndex(cur);
            _v.Pc = nextPc;
            return true;
        }
        if (cur?.IndexData == null ||
            cur.NullRow ||
            cur.IndexReadIdx < 0 ||
            cur.IndexReadIdx >= cur.IndexData.Entries.Count)
        {
            return false;
        }

        _frame.EnsureResultRow(1);

        _frame.ResultRow[0].SetInt64(cur.IndexData.Entries[cur.IndexReadIdx].Rowid);

        cur.IndexReadIdx++;
        if (cur.IndexReadIdx < cur.IndexData.Entries.Count)
        {
            cur.NullRow = false;
            InvalidateCursorRowCache(cur);
            _v.CacheCtr++;
        }
        else
        {
            cur.NullRow = true;
        }

        _v.Pc = nextPc;
        return true;

    }

    private bool ExecuteIndexCoveredResult(in VdbeOp op, int nextPc)
    {
        var cur = _v.Cursor(op.P1);
        var spec = op.P4.Ai;
        int nResult = op.P3;
        if (UsesNativePersistentIndex(cur))
        {
            if (spec == null || nResult <= 0 || spec.Length < nResult ||
                cur!.NullRow || !TryGetPersistentIndexEntry(cur, out var nativeEntry))
            {
                return false;
            }
            _frame.EnsureResultRow(nResult);
            for (int i = 0; i < nResult; i++)
            {
                int source = spec[i];
                if (source < 0) _frame.ResultRow[i].SetInt64(nativeEntry.Rowid);
                else if ((uint)source < (uint)nativeEntry.Keys.Length)
                    ShallowCopy(nativeEntry.Keys[source], ref _frame.ResultRow[i]);
                else _frame.ResultRow[i].SetNull();
            }
            if (op.P5 != 0)
            {
                var previousRc = cur.PBtCursor!.Previous(0);
                InvalidateCursorRowCache(cur);
                cur.NullRow = previousRc != ResultCode.OK || cur.PBtCursor.Eof();
            }
            else
            {
                AdvancePersistentIndex(cur);
            }
            _v.Pc = nextPc;
            return true;
        }
        if (cur?.IndexData == null ||
            spec == null ||
            nResult <= 0 ||
            spec.Length < nResult ||
            cur.NullRow ||
            cur.IndexReadIdx < 0 ||
            cur.IndexReadIdx >= cur.IndexData.Entries.Count)
        {
            return false;
        }

        var entry = cur.IndexData.Entries[cur.IndexReadIdx];
        _frame.EnsureResultRow(nResult);

        if (nResult == 1)
        {
            int source = spec[0];
            if (source < 0)
                _frame.ResultRow[0].SetInt64(entry.Rowid);
            else if ((uint)source < (uint)entry.Keys.Length)
                ShallowCopy(entry.Keys[source], ref _frame.ResultRow[0]);
            else
                _frame.ResultRow[0].SetNull();
        }
        else if (nResult == 2)
        {
            int source0 = spec[0];
            if (source0 < 0)
                _frame.ResultRow[0].SetInt64(entry.Rowid);
            else if ((uint)source0 < (uint)entry.Keys.Length)
                ShallowCopy(entry.Keys[source0], ref _frame.ResultRow[0]);
            else
                _frame.ResultRow[0].SetNull();

            int source1 = spec[1];
            if (source1 < 0)
                _frame.ResultRow[1].SetInt64(entry.Rowid);
            else if ((uint)source1 < (uint)entry.Keys.Length)
                ShallowCopy(entry.Keys[source1], ref _frame.ResultRow[1]);
            else
                _frame.ResultRow[1].SetNull();
        }
        else
        {
            for (int i = 0; i < nResult; i++)
            {
                int source = spec[i];
                if (source < 0)
                    _frame.ResultRow[i].SetInt64(entry.Rowid);
                else if ((uint)source < (uint)entry.Keys.Length)
                    ShallowCopy(entry.Keys[source], ref _frame.ResultRow[i]);
                else
                    _frame.ResultRow[i].SetNull();
            }
        }

        cur.IndexReadIdx += op.P5 != 0 ? -1 : 1;
        if (cur.IndexReadIdx >= 0 && cur.IndexReadIdx < cur.IndexData.Entries.Count)
        {
            cur.NullRow = false;
            InvalidateCursorRowCache(cur);
            _v.CacheCtr++;
        }
        else
        {
            cur.NullRow = true;
        }

        _v.Pc = nextPc;
        return true;

    }

}
