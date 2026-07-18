using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    public VdbeExecutor(Vdbe program)
    {
        _v = program;
        _frame = new ExecutionFrame(program);
    }

    internal void Rebind(Vdbe program)
    {
        CleanupForReuse();
        _v = program;
        _frame.Rebind(program);
    }

    internal void CleanupForReuse()
    {
        ClearAggState();
        CleanupHashTables();
        CleanupGroupAggStates();
        CleanupRowidJoinGroupResultStates();
        foreach (var entry in _frame.SubqueryCache.Values)
        {
            if (entry.inSet is EphemeralStringSet set)
                EphemeralSetPool.Return(set);
        }

        _frame.SubqueryCache.Clear();
        foreach (var statement in _frame.PreparedStatements.Values)
            statement.Dispose();
        _frame.PreparedStatements.Clear();
        foreach (var commands in _frame.TriggerCommands.Values)
            commands.Dispose();
        _frame.TriggerCommands.Clear();
        _frame.BeginExecution();
    }

    internal void ResetExecution() => _frame.ResetProgram();

    internal void ReleaseStatementResources()
    {
        CleanupForReuse();
        _frame.ReleaseProgramResources();
    }

    public StepResult Step()
    {
        if (_v.EVdbeState == VdbeState.Halt)
            return (StepResult)_v.Rc;

        if (_v.EVdbeState == VdbeState.Init)
        {
            _v.Pc = 0;
            _v.EVdbeState = VdbeState.Run;

            _aggCount = 0;
            _frame.BeginExecution();

            if (_v.Db is SatsaviConnection listingConnection && listingConnection.VdbeListing)
            {
                Console.Error.WriteLine("VDBE Program Listing:");
                for (int i = 0; i < _v.NOp; i++)
                {
                    var operation = _v.AOp[i];
                    Console.Error.WriteLine(
                        $"  [{i:D3}] {operation.Opcode,-20} P1={operation.P1,4} P2={operation.P2,4} P3={operation.P3,4} P4={operation.P4.Z ?? operation.P4.I.ToString()}");
                }
            }
        }

        try
        {
            return ExecuteLoop();
        }
        catch (SatsaviException exception) when (
            exception.SatsaviErrorCode == (int)ResultCode.NoMem)
        {
            // Budget failures must halt the program so temporary operators are
            // released before the connection starts its next operation. Other
            // exception behavior remains unchanged for compatibility.
            _v.EVdbeState = VdbeState.Halt;
            throw;
        }
        finally
        {
            if (_v.EVdbeState == VdbeState.Halt)
            {
                ClearAggState();
                CleanupHashTables();
                CleanupGroupAggStates();
            }
        }
    }
}
