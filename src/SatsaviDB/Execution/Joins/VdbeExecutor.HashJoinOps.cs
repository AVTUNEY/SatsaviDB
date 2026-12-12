using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteBuildHashTable(in VdbeOp op)
    {
        if (op.P4.P is not HashJoinSpec specification ||
            _frame.HashTables.ContainsKey(specification.HashTableId))
        {
            return;
        }

        var hashTable = HashTablePool.Rent(specification.EstimatedRows);
        hashTable.AttachMemoryBudget(ExecutionMemory);
        _frame.HashTables[specification.HashTableId] = hashTable;
    }

    private void ExecuteProbeHashTable(in VdbeOp op, Mem[] registers)
    {
        long rowid = 0;
        bool found = _frame.HashTables.TryGetValue(op.P1, out var hashTable) &&
                     hashTable.TryProbeFirst(HashJoinTable.HashMem(registers[op.P2]), out rowid);
        SetHashMatch(ref registers[op.P3], found, rowid);
    }

    private void ExecuteNextHashMatch(in VdbeOp op, Mem[] registers)
    {
        long rowid = 0;
        bool found = _frame.HashTables.TryGetValue(op.P1, out var hashTable) &&
                     hashTable.TryProbeNext(out rowid);
        SetHashMatch(ref registers[op.P2], found, rowid);
    }

    private static void SetHashMatch(ref Mem target, bool found, long rowid)
    {
        if (found)
            target.SetInt64(rowid);
        else
            target.SetNull();
    }

    private void ExecuteAddRowToHashTable(in VdbeOp op, Mem[] registers)
    {
        if (!_frame.HashTables.TryGetValue(op.P1, out var hashTable))
            return;

        var cursor = _v.Cursor(op.P2);
        if (cursor == null)
            return;

        ulong hash = HashJoinTable.HashMem(registers[op.P3]);
        long rowid = 0;
        if (!cursor.NullRow)
        {
            if (cursor.IsEphemeral)
                rowid = cursor.EphReadIdx + 1;
            else if (cursor.FtsTable != null)
                rowid = cursor.FtsCurrentRowid;
            else if (cursor.RTreeTable != null)
                rowid = cursor.RTreeCurrentRowid;
            else if (cursor.PBtCursor != null)
                rowid = cursor.PBtCursor.IntegerKey();
        }

        var row = new RowData
        {
            Cursor = op.P2,
            RowId = rowid,
            Values = null,
            EstimatedMemoryUsage = 50
        };
        hashTable.Insert(hash, row);
    }
}
