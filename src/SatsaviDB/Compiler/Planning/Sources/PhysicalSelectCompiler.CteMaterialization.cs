using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private const int NoCursor = -1;

    private static void MaterializePhysicalCtes(
        Select sel,
        VdbeBuilder b,
        DatabaseSchema schema,
        CompileContext ctx,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        if (sel.Ctes == null)
            return;

        ctx.VisibleCtes = ExprCompiler.MergeVisibleCtes(ctx.VisibleCtes, sel.Ctes);
        var processedCteDefs = new List<CteDefinition>();
        foreach (var cte in sel.Ctes)
        {
            bool isRecursive = IsRecursive(cte);
            if (!ReadsTable(sel.From, cte.Name))
            {
                ctx.CteDefs[cte.Name] = (NoCursor,
                    MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames, schema, sel.Ctes));
                processedCteDefs.Add(cte);
                continue;
            }

            if (isRecursive && ReadsEveryRow(sel) && !LimitsOrOrdersRecursion(cte))
            {
                RecursionRows recursion = CompileRecursion(cte, null, b, schema, ctx, ref cursorCount).Rows;
                RewriteCteSourceCursors(cte.Name, recursion.Table, recursion.Cursor, ctx, cursorMap, b);
                processedCteDefs.Add(cte);
                continue;
            }

            int cteCursor = cursorCount++;
            b.AllocCursor(cteCursor + 1);
            b.AddOp2(Opcode.OpenEphemeral, cteCursor, 0);

            var cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames, schema, sel.Ctes);
            if (isRecursive)
                processedCteDefs.Add(cte);
            Select source = WithVisibleCtes(isRecursive ? SelectAllFrom(cte.Name) : cte.Body, processedCteDefs);
            b.AddOp4Str(Opcode.SubQueryEval, cteCursor, SubqueryMode(sel, source), 0, StatementSerializer.SelectToSql(source));
            ctx.CteDefs[cte.Name] = (cteCursor, cteTi);

            RewriteCteSourceCursors(cte.Name, cteTi, cteCursor, ctx, cursorMap, b);
            if (!isRecursive)
                processedCteDefs.Add(cte);
        }
    }

    internal static TableInfo EmitSourceRows(
        FromItem item, int cursor, List<CteDefinition>? visibleCtes, VdbeBuilder b, DatabaseSchema schema)
    {
        FromItem source = item.ShallowCopy();
        source.Join = JoinType.None;
        source.JoinOn = null;
        var reader = new Select
        {
            Columns = new List<ResultColumn> { new() { IsStar = true } },
            From = new List<FromItem> { source },
        };
        TableInfo rows = MetadataCompiler.MakeSubSelectTableInfo(
            item.Alias ?? item.TableName ?? item.FuncName ?? "__source", reader, null, schema, visibleCtes);
        b.AllocCursor(cursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, cursor, 0);
        b.AddOp4Str(Opcode.SubQueryEval, cursor, 0, 0, SqlReading(reader, visibleCtes ?? []));
        return rows;
    }

    private static string SqlReading(Select body, List<CteDefinition> visibleCtes)
        => StatementSerializer.SelectToSql(WithVisibleCtes(body, visibleCtes));

    private static Select WithVisibleCtes(Select body, List<CteDefinition>? visibleCtes)
    {
        Select source = body.ShallowCopy();
        source.Ctes = ExprCompiler.MergeVisibleCtes(visibleCtes, body.Ctes);
        return source;
    }

    private static void RewriteCteSourceCursors(
        string cteName,
        TableInfo cteTi,
        int cteCursor,
        CompileContext ctx,
        List<(int cursor, int endLabel)> cursorMap,
        VdbeBuilder b)
    {
        bool isFirstReader = true;
        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            var (alias, ti, oldCursor) = ctx.Tables[i];
            if (!ti.IsTransient || ti.Columns.Count > 0 || !SqlIdentifier.Equals(ti.Name, cteName))
                continue;

            if (!isFirstReader)
            {
                b.AddOp2(Opcode.OpenDup, oldCursor, cteCursor);
                ctx.Tables[i] = (alias, cteTi, oldCursor);
                continue;
            }

            isFirstReader = false;
            ctx.Tables[i] = (alias, cteTi, cteCursor);
            for (int j = 0; j < cursorMap.Count; j++)
            {
                if (cursorMap[j].cursor == oldCursor)
                {
                    cursorMap[j] = (cteCursor, cursorMap[j].endLabel);
                    break;
                }
            }
        }
    }
}
