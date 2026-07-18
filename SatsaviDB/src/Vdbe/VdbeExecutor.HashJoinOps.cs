using SatsaviDB.Storage;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    private void ExecuteBuildHashTable(in VdbeOp op)
    {
        if (op.P4.P is not HashJoinSpec specification ||
            _frame.HashTables.ContainsKey(specification.HashTableId))
        {
            return;
        }

        var hashTable = HashTablePool.Rent(specification.EstimatedRows);
        hashTable.AttachMemoryBudget((_v.Db as SatsaviConnection)?.ExecutionMemory);
        _frame.HashTables[specification.HashTableId] = hashTable;
    }

    private void ExecuteProbeHashTable(in VdbeOp op, Mem[] registers)
    {
        if (_frame.HashTables.TryGetValue(op.P1, out var hashTable))
        {
            ulong hash = HashJoinTable.HashMem(registers[op.P2]);
            registers[op.P3].SetInt64(hashTable.ProbeFirst(hash));
        }
        else
        {
            registers[op.P3].SetInt64(0);
        }
    }

    private void ExecuteNextHashMatch(in VdbeOp op, Mem[] registers)
    {
        long rowid = _frame.HashTables.TryGetValue(op.P1, out var hashTable)
            ? hashTable.ProbeNext()
            : 0;
        registers[op.P2].SetInt64(rowid);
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
