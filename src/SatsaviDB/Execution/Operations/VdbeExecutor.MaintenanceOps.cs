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

    private void ExecuteVacuum()
    {
        if (_v.Db is not SatsaviConnection connection)
            return;
        if (connection.InExplicitTransaction)
            throw new SatsaviException("cannot VACUUM from within a transaction", ResultCode.Error);
        connection.PerformVacuum();
    }
}
