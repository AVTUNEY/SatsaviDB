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

    internal void Detach()
    {
        _v = Vdbe.Detached;
        _frame.Rebind(Vdbe.Detached);
    }

    internal void CleanupForReuse()
    {
        CompleteStatementScope();
        ReleaseRetainedHashTables(keepComplete: false);
        _frame.RetainsBuildStructures = false;
        ReleaseExecutionState();
        foreach (var statement in _frame.PreparedStatements.Values)
            statement.Dispose();
        _frame.PreparedStatements.Clear();
        foreach (var commands in _frame.TriggerCommands.Values)
            commands.Dispose();
        _frame.TriggerCommands.Clear();
        _frame.BeginExecution();
    }

    internal void ResetExecution() => ResetExecution(keepRetainedBuilds: false);

    internal void ResetForNextEvaluation() => ResetExecution(keepRetainedBuilds: true);

    internal void RetainBuildStructures() => _frame.RetainsBuildStructures = true;

    private void ResetExecution(bool keepRetainedBuilds)
    {
        CompleteStatementScope();
        ReleaseRetainedHashTables(keepComplete: keepRetainedBuilds);
        ReleaseExecutionState();
        foreach (var statement in _frame.PreparedStatements.Values)
        {
            if (keepRetainedBuilds)
                statement.ResetNestedEvaluation();
            else
                statement.ResetNestedExecution();
        }
        _frame.ResetProgram();
    }

    private void ReleaseExecutionState()
    {
        _insertedRowSetLastRowid = false;
        if (_frame.PendingRetainedBuilds != 0)
            ReleaseRetainedHashTables(keepComplete: true);
        if (_aggSlots != null || _aggSlotIndex != null)
            ClearAggState();
        if (_frame.HashTables.Count != 0)
            CleanupHashTables();
        if (_groupAggStates.Count != 0)
            CleanupGroupAggStates();
        if (_rowidJoinGroupResultStates.Count != 0)
            CleanupRowidJoinGroupResultStates();
    }

    internal void ReleaseStatementResources()
    {
        CleanupForReuse();
        _frame.ReleaseProgramResources();
    }

    private void PublishRowChanges(long changes)
    {
        if (_v.CountedRowChanges == RowChangeCounting.None || _v.Db is not SatsaviConnection connection)
            return;
        connection.Changes = changes;
        connection.TotalChanges += changes;
    }

    public StepResult Step()
    {
        if (_v.EVdbeState == VdbeState.Halt)
            return (StepResult)_v.Rc;

        if (_v.EVdbeState == VdbeState.Init)
        {
            _v.Pc = 0;
            _v.EVdbeState = VdbeState.Run;

            ReleaseExecutionState();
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
            StepResult result = ExecuteLoop();
            if (_frame.PendingRetainedBuilds != 0 && result is StepResult.Row or StepResult.Done)
                CompleteRetainedHashBuilds();
            if (result == StepResult.Done)
            {
                CompleteStatementScope();
                PublishRowChanges(_v.NChange);
            }
            else if (result != StepResult.Row)
            {
                EndFailedStatementScope();
            }
            return result;
        }
        catch (PagerCrashInjectionException)
        {
            throw;
        }
        catch (SatsaviException exception) when (
            exception.SatsaviErrorCode == (int)ResultCode.NoMem)
        {
            _v.EVdbeState = VdbeState.Halt;
            AbortStatementScopeAfterException();
            PublishRowChanges(0);
            throw;
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            if (EndStatementScopeAfterException())
            {
                _v.EVdbeState = VdbeState.Halt;
                return StepResult.Error;
            }

            ReleaseExecutionState();
            _frame.ResetProgram();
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
