namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool TryReturnSimpleRowidSeekResult(
        VdbeCursor cur,
        long rowid,
        int cursor,
        int firstPc,
        int opcodeCount,
        VdbeOp[] opcodes)
    {
        if (!TryGetSimpleRowidSeekResultShape(
                cursor,
                firstPc,
                opcodeCount,
                opcodes,
                out int resultPc,
                out int resultBase,
                out int resultCount))
        {
            return false;
        }

        _frame.EnsureResultRow(resultCount);

        var row = _frame.ResultRow;
        for (int pc = firstPc; pc < resultPc; pc++)
        {
            var resultOp = opcodes[pc];
            if (resultOp.Opcode == Opcode.Rowid)
            {
                row[resultOp.P2 - resultBase].SetInt64(rowid);
                continue;
            }

            ref var destination = ref row[resultOp.P3 - resultBase];
            if (!TryReadColumnFast(cur, resultOp.P2, ref destination, _v.CacheCtr))
                return false;
        }

        _v.Pc = resultPc + 1;
        return true;
    }

    private bool TryReturnIndexTableResult3(
        int tableCursor,
        int firstPc,
        int opcodeCount,
        VdbeOp[] opcodes)
    {
        if (firstPc + 3 >= opcodeCount)
            return false;

        var firstIndexColumn = opcodes[firstPc];
        var secondIndexColumn = opcodes[firstPc + 1];
        var tableColumn = opcodes[firstPc + 2];
        var result = opcodes[firstPc + 3];

        if (firstIndexColumn.Opcode != Opcode.Column ||
            secondIndexColumn.Opcode != Opcode.Column ||
            firstIndexColumn.P1 != secondIndexColumn.P1 ||
            tableColumn.Opcode != Opcode.FastColumn ||
            tableColumn.P1 != tableCursor ||
            result.Opcode != Opcode.ResultRow3 ||
            result.P1 != firstIndexColumn.P3 ||
            result.P2 != secondIndexColumn.P3 ||
            result.P3 != tableColumn.P3)
        {
            return false;
        }

        var indexCursor = _v.Cursor(firstIndexColumn.P1);
        var table = _v.Cursor(tableCursor);
        if (indexCursor?.IndexData == null || table == null ||
            indexCursor.NullRow || table.NullRow)
        {
            return false;
        }

        Mem[] keys;
        if (UsesNativePersistentIndex(indexCursor))
        {
            if (!TryGetPersistentIndexEntry(indexCursor, out var persistentEntry))
                return false;
            keys = persistentEntry.Keys;
        }
        else
        {
            if ((uint)indexCursor.IndexReadIdx >= (uint)indexCursor.IndexData.Entries.Count)
                return false;
            keys = indexCursor.IndexData.Entries[indexCursor.IndexReadIdx].Keys;
        }

        _frame.EnsureResultRow(3);

        var row = _frame.ResultRow;
        if ((uint)firstIndexColumn.P2 < (uint)keys.Length)
            ShallowCopy(keys[firstIndexColumn.P2], ref row[0]);
        else
            row[0].SetNull();

        if ((uint)secondIndexColumn.P2 < (uint)keys.Length)
            ShallowCopy(keys[secondIndexColumn.P2], ref row[1]);
        else
            row[1].SetNull();

        if (!TryReadColumnFast(table, tableColumn.P2, ref row[2], _v.CacheCtr))
            return false;

        _v.Pc = firstPc + 4;
        return true;
    }

    private static bool TryGetSimpleRowidSeekResultShape(
        int cursor,
        int firstPc,
        int opcodeCount,
        VdbeOp[] opcodes,
        out int resultPc,
        out int resultBase,
        out int resultCount)
    {
        int pc = firstPc;
        resultPc = -1;
        resultBase = -1;
        resultCount = 0;

        while (pc < opcodeCount)
        {
            var scanOp = opcodes[pc];
            if (scanOp.Opcode == Opcode.ResultRow)
            {
                resultPc = pc;
                resultBase = scanOp.P1;
                resultCount = scanOp.P2;
                break;
            }

            if (scanOp.P1 != cursor ||
                scanOp.P4Type == P4Type.Mem ||
                (scanOp.Opcode != Opcode.Rowid &&
                 scanOp.Opcode != Opcode.Column &&
                 scanOp.Opcode != Opcode.FastColumn))
            {
                return false;
            }

            pc++;
        }

        if (resultPc < 0 || resultCount <= 0 || resultCount > 16)
            return false;

        int written = 0;
        for (pc = firstPc; pc < resultPc; pc++)
        {
            var resultOp = opcodes[pc];
            int targetRegister = resultOp.Opcode == Opcode.Rowid ? resultOp.P2 : resultOp.P3;
            int outputIndex = targetRegister - resultBase;
            if ((uint)outputIndex >= (uint)resultCount)
                return false;
            written |= 1 << outputIndex;
        }

        return written == (1 << resultCount) - 1;
    }
}
