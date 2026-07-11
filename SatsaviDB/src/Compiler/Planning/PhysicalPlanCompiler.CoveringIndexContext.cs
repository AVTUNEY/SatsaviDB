using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static class CoveringIndexContextConfigurator
    {
        public static void AddOverrides(
            CompileContext ctx,
            TableInfo table,
            IndexInfo index,
            int tableCursor,
            int indexCursor)
        {
            ctx.ColumnReadOverrides ??= new Dictionary<(int Cursor, int Column), CompileContext.ColumnReadOverride>();
            for (int i = 0; i < table.Columns.Count; i++)
            {
                var column = table.Columns[i];
                if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
                {
                    ctx.ColumnReadOverrides[(tableCursor, i)] =
                        new CompileContext.ColumnReadOverride(indexCursor, -1, true);
                    continue;
                }

                int indexColumn = CoveringIndexAnalyzer.FindIndexColumn(index, column.Name);
                if (indexColumn >= 0)
                {
                    ctx.ColumnReadOverrides[(tableCursor, i)] =
                        new CompileContext.ColumnReadOverride(indexCursor, indexColumn, false);
                }
            }
        }
    }
}
