using System.Text;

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
        GlobalConfig.Instance.QueryPlanCache.Clear();
        connection.ClearQueryPlanCache();
        connection.InvalidateSchemaKey();
    }

    private static void ExecuteIncrementalVacuumMarker(in VdbeOp op)
    {
        // Incremental vacuum is reserved; full VACUUM uses the connection maintenance path.
    }

    private void ExecuteVacuum()
    {
        if (_v.Db is SatsaviConnection connection)
            connection.PerformVacuum();
    }

    private bool ExecuteForeignKeyCheck(in VdbeOp op, int nextPc, Mem[] registers)
    {
        if (_v.Db is not SatsaviConnection connection)
            return false;

        string? targetTable = op.P4.Z;
        var schema = connection.Schema;
        int resultBase = op.P1;
        var queries = _fkQueryBuilder ??= new StringBuilder(512);
        queries.Clear();
        bool firstQuery = true;
        int globalForeignKeyId = 0;

        foreach (var table in schema.AllTables())
        {
            if (targetTable != null &&
                !string.Equals(table.Name, targetTable, StringComparison.OrdinalIgnoreCase))
            {
                globalForeignKeyId += table.ForeignKeys.Count;
                continue;
            }

            for (int foreignKeyIndex = 0; foreignKeyIndex < table.ForeignKeys.Count; foreignKeyIndex++)
            {
                var foreignKey = table.ForeignKeys[foreignKeyIndex];
                var parentTable = schema.FindTable(foreignKey.ParentTable);
                string parentPrimaryKey;
                if (foreignKey.ParentColName != null)
                {
                    parentPrimaryKey = foreignKey.ParentColName;
                }
                else if (parentTable != null)
                {
                    var primaryKeyColumn = parentTable.PkColumnIndex >= 0
                        ? parentTable.Columns[parentTable.PkColumnIndex]
                        : parentTable.Columns.Count > 0
                            ? parentTable.Columns[0]
                            : null;
                    parentPrimaryKey = primaryKeyColumn?.Name ?? "rowid";
                }
                else
                {
                    parentPrimaryKey = "rowid";
                }

                string childColumn = table.Columns.Count > foreignKey.LocalColIndex
                    ? table.Columns[foreignKey.LocalColIndex].Name
                    : "rowid";

                if (!firstQuery)
                    queries.Append(" UNION ALL ");
                queries.Append(
                    $"SELECT '{table.Name.Replace("'", "''")}', child.rowid, '{foreignKey.ParentTable.Replace("'", "''")}', {globalForeignKeyId + foreignKeyIndex} FROM \"{table.Name}\" AS child WHERE child.\"{childColumn}\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"{foreignKey.ParentTable}\" AS parent WHERE parent.\"{parentPrimaryKey}\" = child.\"{childColumn}\")");
                firstQuery = false;
            }

            globalForeignKeyId += table.ForeignKeys.Count;
        }

        if (firstQuery)
            return false;

        using var statement = connection.Prepare(queries.ToString());
        statement.Vdbe.NoAutoCommit = true;
        while (statement.Step() == StepResult.Row)
        {
            var sourceRow = statement.Vdbe.PResultRow;
            if (sourceRow == null || sourceRow.Length < 4)
                continue;

            for (int resultIndex = 0; resultIndex < 4; resultIndex++)
                Copy(sourceRow[resultIndex], ref registers[resultBase + resultIndex]);

            var result = _frame.EnsureResultRow(4);
            ShallowCopy(registers[resultBase], ref result[0]);
            ShallowCopy(registers[resultBase + 1], ref result[1]);
            ShallowCopy(registers[resultBase + 2], ref result[2]);
            ShallowCopy(registers[resultBase + 3], ref result[3]);
            _v.Pc = nextPc;
            return true;
        }

        return false;
    }
}
