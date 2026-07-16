using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    private bool ShouldJumpSequenceTest(in VdbeOp op)
    {
        var cursor = _v.Cursor(op.P1);
        return cursor != null && cursor.SeqCount > 0;
    }

    private void ExecuteRowSetAdd(in VdbeOp op, Mem[] registers)
    {
        ref var register = ref registers[op.P1];
        if (register.Obj is not PooledRowidSet rowSet)
        {
            register.ReleaseTransientCollections();
            rowSet = PooledRowidSetPool.Rent();
            register.Obj = rowSet;
        }
        rowSet.TryAdd(IntVal(registers[op.P2]));
    }

    private bool ShouldJumpRowSetRead(in VdbeOp op, Mem[] registers)
    {
        ref var register = ref registers[op.P1];
        if (register.Obj is not PooledRowidSet rowSet || !rowSet.TryReadSmallest(out long first))
            return true;
        registers[op.P3].SetInt64(first);
        return false;
    }

    private bool ShouldJumpRowSetTest(in VdbeOp op, Mem[] registers)
    {
        ref var register = ref registers[op.P1];
        long rowid = IntVal(registers[op.P3]);
        if (register.Obj is not PooledRowidSet rowSet)
        {
            register.ReleaseTransientCollections();
            rowSet = PooledRowidSetPool.Rent();
            register.Obj = rowSet;
        }
        return !rowSet.TryAdd(rowid);
    }

    private void ExecuteRowidListAdd(in VdbeOp op, Mem[] registers)
    {
        ref var register = ref registers[op.P1];
        if (register.Obj is not PooledRowidList list)
        {
            register.ReleaseTransientCollections();
            list = PooledRowidListPool.Rent();
            register.Obj = list;
        }

        list.Add(IntVal(registers[op.P2]));
    }

    private static bool ShouldJumpRowidListRead(in VdbeOp op, Mem[] registers)
    {
        ref var register = ref registers[op.P1];
        if (register.Obj is not PooledRowidList list || !list.TryRead(out long rowid))
            return true;

        registers[op.P3].SetInt64(rowid);
        return false;
    }
}
