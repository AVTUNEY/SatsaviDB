using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    internal const ushort HashBuildReusable = 0x01;

    private void ExecuteBuildHashTable(in VdbeOp op, Mem[] registers)
    {
        bool reusable = (op.P5 & HashBuildReusable) != 0;
        if (reusable)
            registers[op.P3].SetInt64(0);
        if (op.P4.P is not HashJoinSpec specification ||
            _frame.HashTables.ContainsKey(specification.HashTableId))
        {
            return;
        }

        Pager? sourcePager = reusable && _frame.RetainsBuildStructures
            ? RetainableHashSource(specification.InnerCursor)
            : null;
        if (sourcePager != null && TryReuseHashTable(specification, sourcePager))
        {
            registers[op.P3].SetInt64(1);
            return;
        }

        var hashTable = HashTablePool.Rent(specification.EstimatedRows);
        hashTable.AttachMemoryBudget(ExecutionMemory);
        _frame.HashTables[specification.HashTableId] = hashTable;
        if (sourcePager != null)
            RetainHashTable(specification, hashTable, sourcePager);
    }

    private Pager? RetainableHashSource(int innerCursor)
    {
        var cursor = _v.Cursor(innerCursor);
        if (cursor is not
            {
                ECurType: CursorType.BTree, IsTable: true, IsEphemeral: false, FtsTable: null, RTreeTable: null,
                PVCur: null, CompoundRows: null, PBtCursor.Bt.Pager: { } pager,
            })
        {
            return null;
        }

        return pager;
    }

    private bool TryReuseHashTable(HashJoinSpec specification, Pager sourcePager)
    {
        if (!_frame.RetainedHashTables.TryGetValue(specification.HashTableId, out var retained))
            return false;
        uint rootPage = _v.Cursor(specification.InnerCursor)!.PgnoRoot;
        if (retained.Matches(sourcePager, rootPage))
        {
            _frame.HashTables[specification.HashTableId] = retained.Table;
            return true;
        }

        _frame.RetainedHashTables.Remove(specification.HashTableId);
        HashTablePool.Return(retained.Table);
        return false;
    }

    private void RetainHashTable(HashJoinSpec specification, HashJoinTable hashTable, Pager sourcePager)
    {
        uint rootPage = _v.Cursor(specification.InnerCursor)!.PgnoRoot;
        _frame.RetainedHashTables[specification.HashTableId] =
            new RetainedHashTable(hashTable, sourcePager, rootPage, sourcePager.ContentVersion);
        _frame.PendingRetainedBuilds++;
    }

    private bool IsRetainedHashTable(HashJoinTable hashTable)
    {
        foreach (var retained in _frame.RetainedHashTables.Values)
        {
            if (ReferenceEquals(retained.Table, hashTable))
                return true;
        }

        return false;
    }

    private void CompleteRetainedHashBuilds()
    {
        foreach (var retained in _frame.RetainedHashTables.Values)
            retained.Complete = true;
        _frame.PendingRetainedBuilds = 0;
    }

    private void ReleaseRetainedHashTables(bool keepComplete)
    {
        if (_frame.RetainedHashTables.Count == 0)
            return;
        List<int>? released = null;
        foreach (var (id, retained) in _frame.RetainedHashTables)
        {
            if (keepComplete && retained.Complete)
                continue;
            (released ??= new List<int>()).Add(id);
            _frame.HashTables.Remove(id);
            HashTablePool.Return(retained.Table);
        }

        if (released != null)
        {
            foreach (int id in released)
                _frame.RetainedHashTables.Remove(id);
        }

        _frame.PendingRetainedBuilds = 0;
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
