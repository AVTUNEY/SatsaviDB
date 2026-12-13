using SatsaviDB.Storage;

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

    private bool ExecuteVacuum(in VdbeOp op, Mem[] registers)
    {
        if (_v.Db is not SatsaviConnection connection)
            return true;
        if (connection.InExplicitTransaction)
            throw new SatsaviException("cannot VACUUM from within a transaction", ResultCode.Error);
        return op.P1 switch
        {
            VacuumOperation.Compact => CompactDatabase(connection, op.P4.Z!),
            VacuumOperation.CopyToFile => CopyDatabase(connection, op.P4.Z!, in registers[op.P2]),
            _ => true,
        };
    }

    private bool CompactDatabase(SatsaviConnection connection, string schemaName)
    {
        CloseBtreeCursorsBeforeRollback();
        if (!TryResolveDatabaseBtree(schemaName, write: true, out BTree? btree))
            return false;
        if (btree!.HasOpenCursors)
            throw new SatsaviException("cannot VACUUM - SQL statements in progress", ResultCode.Error);
        var rc = btree.Compact(out IReadOnlyDictionary<uint, uint> newRoots);
        if (rc != ResultCode.OK)
            throw new SatsaviException($"cannot VACUUM database {schemaName}: {rc}", rc);
        connection.MoveRootPages(schemaName, newRoots);
        return true;
    }

    private static bool CopyDatabase(SatsaviConnection connection, string schemaName, in Mem fileName)
    {
        if ((fileName.Flags & (MemFlags.Str | MemFlags.Blob)) == 0)
            throw new SatsaviException("non-text filename", ResultCode.Error);
        connection.VacuumInto(schemaName, MemToInvariantString(in fileName));
        return true;
    }
}
