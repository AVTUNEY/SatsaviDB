using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ShouldJumpEphemeralSetContains(in VdbeOp op, Mem[] registers)
    {
        ref Mem setRegister = ref registers[op.P1];
        setRegister.Obj ??= EphemeralSetPool.Rent();
        var set = (HashSet<string>)setRegister.Obj;
        return set.Contains(op.P5 == VdbeOpFlags.DistinctKeyBinary
            ? MemToString(registers[op.P3])
            : CollatedSetKey(in registers[op.P3], op.P5));
    }

    private string CollatedSetKey(in Mem value, int collationCode)
    {
        if (collationCode == VdbeOpFlags.DistinctKeyBinary || (value.Flags & MemFlags.Str) == 0 || value.Z == null)
            return MemToString(value);
        string text = System.Text.Encoding.UTF8.GetString(value.Z, 0, value.N);
        if (collationCode == VdbeOpFlags.DistinctKeyRtrim)
            return "S" + text.TrimEnd(' ');
        return string.Create(text.Length + 1, text, static (key, source) =>
        {
            key[0] = 'S';
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                key[i + 1] = c >= 'A' && c <= 'Z' ? (char)(c + 32) : c;
            }
        });
    }

    private void ExecuteEphemeralSetAdd(in VdbeOp op, Mem[] registers)
    {
        ref Mem setRegister = ref registers[op.P1];
        setRegister.Obj ??= EphemeralSetPool.Rent();
        var set = (HashSet<string>)setRegister.Obj;
        set.Add(MemToString(registers[op.P3]));
    }

    private bool ShouldJumpIntegerSetTest(in VdbeOp op, Mem[] registers)
    {
        ref Mem setRegister = ref registers[op.P1];
        if (!TryIntegerSetKey(in registers[op.P3], out long key))
            return !RowidSetIn(ref setRegister).TryAddOther(InSubqueryKey(in registers[op.P3], Affinity.Blob, 0));
        if ((ulong)key < 64)
        {
            ulong mask = 1UL << (int)key;
            if ((setRegister.SmallIntSetBits & mask) != 0)
                return true;

            setRegister.SmallIntSetBits |= mask;
            setRegister.SmallIntSetValid = true;
            return false;
        }

        return !RowidSetIn(ref setRegister).TryAdd(key);
    }

    private static bool TryIntegerSetKey(in Mem value, out long key)
    {
        key = value.I;
        if ((value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return true;
        return (value.Flags & MemFlags.Real) != 0 && TryIntegralReal(value.R, out key);
    }

    private static PooledRowidSet RowidSetIn(ref Mem setRegister)
    {
        if (setRegister.Obj is PooledRowidSet existing)
            return existing;

        ulong smallBits = setRegister.SmallIntSetBits;
        bool smallValid = setRegister.SmallIntSetValid;
        setRegister.ReleaseTransientCollections();
        setRegister.SmallIntSetBits = smallBits;
        setRegister.SmallIntSetValid = smallValid;
        PooledRowidSet set = PooledRowidSetPool.Rent();
        setRegister.Obj = set;
        return set;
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
