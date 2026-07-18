using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ShouldJumpEphemeralSetContains(in VdbeOp op, Mem[] registers)
    {
        ref Mem setRegister = ref registers[op.P1];
        setRegister.Obj ??= EphemeralSetPool.Rent();
        var set = (HashSet<string>)setRegister.Obj;
        return set.Contains(MemToString(registers[op.P3]));
    }

    private void ExecuteEphemeralSetAdd(in VdbeOp op, Mem[] registers)
    {
        ref Mem setRegister = ref registers[op.P1];
        setRegister.Obj ??= EphemeralSetPool.Rent();
        var set = (HashSet<string>)setRegister.Obj;
        set.Add(MemToString(registers[op.P3]));
    }

    private static bool ShouldJumpIntegerSetTest(in VdbeOp op, Mem[] registers)
    {
        ref Mem setRegister = ref registers[op.P1];
        long key = IntVal(registers[op.P3]);
        if ((ulong)key < 64)
        {
            ulong mask = 1UL << (int)key;
            if ((setRegister.SmallIntSetBits & mask) != 0)
                return true;

            setRegister.SmallIntSetBits |= mask;
            setRegister.SmallIntSetValid = true;
            return false;
        }

        if (setRegister.Obj is not PooledRowidSet set)
        {
            ulong smallBits = setRegister.SmallIntSetBits;
            bool smallValid = setRegister.SmallIntSetValid;
            setRegister.ReleaseTransientCollections();
            setRegister.SmallIntSetBits = smallBits;
            setRegister.SmallIntSetValid = smallValid;
            set = PooledRowidSetPool.Rent();
            setRegister.Obj = set;
        }

        return !set.TryAdd(key);
    }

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
