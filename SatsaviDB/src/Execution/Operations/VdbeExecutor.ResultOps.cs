using System.Runtime.CompilerServices;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private StepResult ExecuteResultRow(in VdbeOp op, int nextPc, Mem[] registers)
    {
        int count = op.P2;
        var row = _frame.EnsureResultRow(count);
        if (count == 1)
        {
            CopySingleResult(in registers[op.P1], ref row[0]);
        }
        else
        {
            for (int i = 0; i < count; i++)
                ShallowCopy(registers[op.P1 + i], ref row[i]);
        }
        _v.Pc = nextPc;
        return StepResult.Row;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private StepResult ExecuteResultRow2(in VdbeOp op, int nextPc, Mem[] registers)
    {
        var row = _frame.EnsureResultRow(2);
        ShallowCopy(registers[op.P1], ref row[0]);
        ShallowCopy(registers[op.P2], ref row[1]);
        _v.Pc = nextPc;
        return StepResult.Row;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private StepResult ExecuteResultRow3(in VdbeOp op, int nextPc, Mem[] registers)
    {
        var row = _frame.EnsureResultRow(3);
        ShallowCopy(registers[op.P1], ref row[0]);
        ShallowCopy(registers[op.P2], ref row[1]);
        ShallowCopy(registers[op.P3], ref row[2]);
        _v.Pc = nextPc;
        return StepResult.Row;
    }
}
