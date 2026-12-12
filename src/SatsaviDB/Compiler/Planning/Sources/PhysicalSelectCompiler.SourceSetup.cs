using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalSourceSetup
    {
        public List<(int cursor, int endLabel)> CursorMap { get; } = new();
        public List<(int cursor, int rootPage, string alias, TableInfo ti)> PendingOpens { get; } = new();
        public List<(int cursor, List<List<Expr>> rows, int nCols)> PendingValues { get; } = new();
        public List<(int cursor, string funcName, IReadOnlyList<Expr> args, string alias, TableInfo ti)> PendingTvfs { get; } = new();
        public List<(int Cursor, Select SubSelect, List<CteDefinition>? VisibleCtes)> PendingSubSelects { get; } = new();
    }

    private static PhysicalSourceSetup PreparePhysicalSources(
        Select sel,
        VdbeBuilder b,
        DatabaseSchema schema,
        StringInterningPool? pool,
        CompileContext ctx,
        ref int cursorCount)
    {
        var setup = new PhysicalSourceSetup();

        var cteNameSet = new HashSet<string>(SqlIdentifier.Comparer);
        if (sel.Ctes != null)
            foreach (var cte in sel.Ctes) cteNameSet.Add(cte.Name);

        foreach (var fromItem in sel.From)
        {
            if (fromItem.ValuesList != null)
            {
                int vCursor = cursorCount++;
                int nValCols = fromItem.ValuesList.Count > 0 ? fromItem.ValuesList[0].Count : 1;
                var vColNames = fromItem.ValuesColumns;
                var vTi = new TableInfo { Name = fromItem.Alias ?? "__values", Schema = "main", IsTransient = true };
                for (int ci = 0; ci < nValCols; ci++)
                    vTi.Columns.Add(new ColumnInfo
                    {
                        Name = (vColNames != null && ci < vColNames.Count) ? vColNames[ci] : $"column{ci + 1}",
                        Index = ci
                    });
                ctx.Tables.Add((fromItem.Alias ?? "__values", vTi, vCursor));
                int vEndLabel = b.MakeLabel();
                setup.CursorMap.Add((vCursor, vEndLabel));
                setup.PendingOpens.Add((vCursor, -2, fromItem.Alias ?? "__values", vTi));
                setup.PendingValues.Add((vCursor, fromItem.ValuesList, nValCols));
            }
            else if (fromItem.TableName != null)
            {
                bool isCte = cteNameSet.Contains(fromItem.TableName);
                var table = !isCte ? schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main") : null;
                int cursor = cursorCount++;

                string alias = fromItem.Alias ?? fromItem.TableName;

                if (!isCte && table != null && table.IsView && !string.IsNullOrEmpty(table.ViewSql))
                {
                    var viewSelect = new Parser(table.ViewSql, pool).ParseSelect();
                    SchemaQualifier.PrepareCommonTables(viewSelect, schema);
                    var subTi = MetadataCompiler.MakeSubSelectTableInfo(alias, viewSelect, null, schema);
                    ctx.Tables.Add((alias, subTi, cursor));
                    int endLabel = b.MakeLabel();
                    setup.CursorMap.Add((cursor, endLabel));
                    setup.PendingOpens.Add((cursor, -1, alias, subTi));
                    setup.PendingSubSelects.Add((cursor, viewSelect, null));
                }
                else
                {
                    if (!isCte && table == null)
                        throw new SatsaviException($"no such table: {fromItem.TableName}");
                    int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
                    var ti = table ?? MetadataCompiler.MakeStubTable(fromItem.TableName);
                    ctx.Tables.Add((alias, ti, cursor));
                    int endLabel = b.MakeLabel();
                    setup.CursorMap.Add((cursor, endLabel));
                    if (!isCte)
                        setup.PendingOpens.Add((cursor, rootPage, alias, ti));
                }
            }
            else if (fromItem.SubSelect != null)
            {
                int cursor = cursorCount++;

                var subTi = MetadataCompiler.MakeSubSelectTableInfo(fromItem.Alias ?? "__sub", fromItem.SubSelect, null, schema, sel.Ctes);
                ctx.Tables.Add((fromItem.Alias, subTi, cursor));
                int endLabel = b.MakeLabel();
                setup.CursorMap.Add((cursor, endLabel));
                setup.PendingOpens.Add((cursor, -1, fromItem.Alias ?? "__sub", subTi));
                setup.PendingSubSelects.Add((cursor, fromItem.SubSelect, sel.Ctes));
            }
            else if (fromItem.FuncName != null)
            {
                int cursor = cursorCount++;
                string tvfAlias = fromItem.Alias ?? fromItem.FuncName;
                var tvfTi = MetadataCompiler.MakeTvfTableInfo(fromItem.FuncName, tvfAlias);
                ctx.Tables.Add((tvfAlias, tvfTi, cursor));
                int endLabel = b.MakeLabel();
                setup.CursorMap.Add((cursor, endLabel));

                IReadOnlyList<Expr> functionArguments = fromItem.FuncArgs is null
                    ? Array.Empty<Expr>()
                    : fromItem.FuncArgs;
                setup.PendingTvfs.Add((cursor, fromItem.FuncName, functionArguments, tvfAlias, tvfTi));
            }
        }

        return setup;
    }
}
