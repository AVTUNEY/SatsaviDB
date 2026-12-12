using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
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
            bool isRecursive = cte.Body.CompoundOp is CompoundOp.UnionAll or CompoundOp.Union
                && cte.Body.Prior != null
                && HasSelfRef(cte.Body.From, cte.Name);

            if (isRecursive)
            {
                CompileRecursiveCte(cte, RowsReadFromCte(sel, cte), b, schema, ctx, ref cursorCount, cursorMap);
                processedCteDefs.Add(cte);
                continue;
            }

            int cteCursor = cursorCount++;
            b.AllocCursor(cteCursor + 1);
            b.AddOp2(Opcode.OpenEphemeral, cteCursor, 0);

            var cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames, schema, sel.Ctes);
            b.AddOp4Str(Opcode.SubQueryEval, cteCursor, 0, 0, SqlReading(cte.Body, processedCteDefs));
            ctx.CteDefs[cte.Name] = (cteCursor, cteTi);

            RewriteCteSourceCursors(cte.Name, cteTi, cteCursor, ctx, cursorMap, b);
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
    {
        Select source = body.ShallowCopy();
        source.Ctes = ExprCompiler.MergeVisibleCtes(visibleCtes, body.Ctes);
        return StatementSerializer.SelectToSql(source);
    }

    private static long? RowsReadFromCte(Select select, CteDefinition cte)
    {
        if (select.Limit is not { Kind: ExprKind.Lit_Int, IntVal: >= 0 } limit ||
            select.Offset is not (null or { Kind: ExprKind.Lit_Int, IntVal: >= 0 }) ||
            select.Prior != null || select.Distinct || select.Where != null || select.Having != null ||
            select.GroupBy is { Count: > 0 } || select.OrderBy is { Count: > 0 } || select.WindowDefs != null ||
            select.From.Count != 1 || !SqlIdentifier.Equals(select.From[0].TableName, cte.Name) ||
            select.Ctes!.Count != 1)
            return null;
        foreach (ResultColumn column in select.Columns)
        {
            if (column.Expression is { } expression &&
                (SqlCompilerUtilities.ContainsAggCall(expression) || HasWindowFunc(expression) ||
                 ContainsSubquery(expression)))
                return null;
        }

        long offset = select.Offset?.IntVal ?? 0;
        return limit.IntVal > long.MaxValue - offset ? null : limit.IntVal + offset;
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
