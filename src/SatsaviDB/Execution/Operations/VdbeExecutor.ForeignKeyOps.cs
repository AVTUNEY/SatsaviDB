namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool PassesForeignKeyCheck(in VdbeOp op, Mem[] registers)
    {
        if (_v.Db is not SatsaviConnection connection)
            return true;
        if (op.P3 == ForeignKeyTiming.EndOfStatement)
            return PassesForeignKeysBeforeRowsAreReturned();
        if (op.P3 == ForeignKeyTiming.Immediately && !connection.DeferForeignKeys)
        {
            _v.EVdbeState = VdbeState.Halt;
            _v.Rc = ExtendedResultCode.ConstraintTrigger;
            _v.ZErrMsg = ForeignKeyTiming.FailureMessage;
            return false;
        }

        var key = new Mem[op.P2];
        for (int i = 0; i < key.Length; i++)
            key[i] = Mem.CloneMem(registers[op.P1 + i]);
        connection.RecheckForeignKey(op.P4.Z!, key, op.P3 == ForeignKeyTiming.AtCommit);
        return true;
    }

    private bool PassesForeignKeysBeforeRowsAreReturned()
    {
        if (ForeignKeysHoldAtStatementEnd())
            return true;
        _v.EVdbeState = VdbeState.Halt;
        ReportForeignKeyFailure();
        return false;
    }

    private bool ForeignKeysHoldAtStatementEnd()
        => _v.CountedRowChanges == RowChangeCounting.None ||
           _v.Db is not SatsaviConnection { IsRunningNestedStatement: false } connection ||
           connection.ForeignKeysHoldAfterStatement();

    private void ReportForeignKeyFailure(bool atCommit = false)
    {
        _v.Rc = ExtendedResultCode.ConstraintForeignKey;
        _v.ZErrMsg = ForeignKeyTiming.FailureMessage;
        if (_v.NChange == 1 && !atCommit && !FinishesRowsBeforeForeignKeyChecks())
            RestoreLastInsertRowid();
    }

    private bool FinishesRowsBeforeForeignKeyChecks()
    {
        for (int i = 0; i < _v.NOp; i++)
        {
            if (_v.AOp[i].Opcode is Opcode.VCallStmt or Opcode.ResultRow)
                return true;
        }

        return false;
    }
}

internal static class ForeignKeyTiming
{
    internal const int AfterStatement = 0;
    internal const int AtCommit = 1;
    internal const int Immediately = 2;
    internal const int EndOfStatement = 3;
    internal const string FailureMessage = "FOREIGN KEY constraint failed";
}
