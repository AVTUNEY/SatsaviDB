namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteAnalyze()
    {
        if (_v.Db is not SatsaviConnection connection)
            return;

        connection.RefreshIndexStatistics();
        connection.RefreshTableStatistics();
        connection.PersistStatistics();
        connection.ClearQueryPlanCache();
        connection.InvalidateSchemaKey();
    }

    private static void ExecuteIncrementalVacuumMarker(in VdbeOp op)
    {
    }

    private void ExecuteVacuum()
    {
        if (_v.Db is SatsaviConnection connection)
            connection.PerformVacuum();
    }
}
