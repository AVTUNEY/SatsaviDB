namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private static void ExecuteSetSubtype(in VdbeOp op, Mem[] registers)
    {
        ShallowCopy(registers[op.P1], ref registers[op.P2]);
        registers[op.P2].ESubtype = (byte)op.P3;
    }

    private static void ExecuteGetSubtype(in VdbeOp op, Mem[] registers)
    {
        registers[op.P2].SetInt64(registers[op.P1].ESubtype);
    }

    private static void ExecuteClearSubtype(in VdbeOp op, Mem[] registers)
    {
        registers[op.P1].ESubtype = 0;
    }

    private void ExecuteFilterAdd(in VdbeOp op, Mem[] registers)
    {
        ref var filterRegister = ref registers[op.P1];
        filterRegister.BloomFilter ??= new HashSet<long>(16);
        long hash = 0;
        for (int i = 0; i < op.P4.I; i++)
            hash = HashMem(registers[op.P3 + i], hash);
        filterRegister.BloomFilter.Add(hash);
    }

    private bool ShouldJumpFilter(in VdbeOp op, Mem[] registers)
    {
        var filter = registers[op.P1].BloomFilter;
        if (filter == null)
            return true;

        long hash = 0;
        for (int i = 0; i < op.P4.I; i++)
            hash = HashMem(registers[op.P3 + i], hash);
        return !filter.Contains(hash);
    }
}
