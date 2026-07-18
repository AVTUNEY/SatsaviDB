namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteSql(in VdbeOp op)
    {
        string? sql = op.P4.Z;
        if (string.IsNullOrEmpty(sql) || _v.Db is not SatsaviConnection connection)
            return;

        using var command = connection.CreateCommand();
        command.BypassOperationLease = true;
        command.CommandText = sql;
        try
        {
            command.ExecuteNonQuery();
        }
        catch
        {
            // Preserve SqlExec behavior: nested SQL failures do not halt the parent program.
        }
    }

    private void ExecuteProgram(in VdbeOp op)
    {
        var program = op.P4.PProgram;
        if (program == null || program.NOp == 0)
            return;

        var nested = new Vdbe
        {
            Db = _v.Db,
            Btree = _v.Btree,
            AMem = new Mem[program.NMem + 1],
            ApCsr = new VdbeCursor[Math.Max(program.NCsr + 1, 1)],
            AOp = program.AOp,
            NOp = program.NOp,
            NMem = program.NMem,
            NCursor = program.NCsr,
            EVdbeState = VdbeState.Init,
        };
        for (int memoryIndex = 0; memoryIndex <= program.NMem; memoryIndex++)
            nested.AMem[memoryIndex] = new Mem();
        for (int cursorIndex = 0; cursorIndex < nested.ApCsr.Length; cursorIndex++)
            nested.ApCsr[cursorIndex] = new VdbeCursor();

        var executor = new VdbeExecutor(nested);
        StepResult result;
        do
        {
            result = executor.Step();
        } while (result == StepResult.Row);
    }

    private void ExecuteTriggerParameter(in VdbeOp op, Mem[] registers)
    {
        if (_v.TriggerParams != null && op.P1 < _v.TriggerParams.Length)
            registers[op.P2] = _v.TriggerParams[op.P1];
        else
            registers[op.P2].SetNull();
    }

    private void ExecuteForeignKeyCounter(in VdbeOp op)
    {
        bool deferred = op.P1 == 0 ||
                        (_v.Db is SatsaviConnection connection && connection.DeferForeignKeys);
        if (deferred && _v.Db is SatsaviConnection deferredConnection)
            deferredConnection.DeferredFkViolations += op.P2;
        else
            _v.FkViolations += op.P2;
    }

    private bool ShouldJumpForeignKeyIfZero(in VdbeOp op)
    {
        int count;
        if (op.P1 == 0 && _v.Db is SatsaviConnection connection)
            count = connection.DeferredFkViolations;
        else
            count = op.P1 == 0 ? _v.FkViolations : _v.FkImmViolations;
        return count == 0;
    }
}
