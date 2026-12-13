namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteAnalyze()
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        connection.RefreshIndexStatistics();
        connection.RefreshTableStatistics();
        long changes = connection.Changes;
        long totalChanges = connection.TotalChanges;
        long lastInsertRowid = connection.LastInsertRowid;
        connection.PersistStatistics();
        connection.Changes = changes;
        connection.TotalChanges = totalChanges;
        connection.LastInsertRowid = lastInsertRowid;
        connection.ClearQueryPlanCache();
        connection.InvalidateSchemaKey();
    }

    private static void ExecuteIncrementalVacuumMarker(in VdbeOp op)
    {
    }

    private void ExecuteVacuum(in VdbeOp op, Mem[] registers)
    {
        if (_v.Db is not SatsaviConnection connection)
            return;
        if (connection.InExplicitTransaction)
            throw new SatsaviException("cannot VACUUM from within a transaction", ResultCode.Error);
        if (op.P2 <= 0)
        {
            connection.PerformVacuum();
            return;
        }

        if ((registers[op.P2].Flags & (MemFlags.Str | MemFlags.Blob)) == 0)
            throw new SatsaviException("non-text filename", ResultCode.Error);
        connection.VacuumInto(op.P4.Z!, MemToInvariantString(in registers[op.P2]));
    }
}
