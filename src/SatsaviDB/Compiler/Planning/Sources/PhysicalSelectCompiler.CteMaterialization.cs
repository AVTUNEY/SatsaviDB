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

        if (ctx.CtePrefix.Length == 0)
            ctx.VisibleCtes = sel.Ctes;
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

            var cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames);
            MetadataCompiler.ApplyResultTypes(cteTi, cte.Body, schema, sel.Ctes);
            string cteBodySql = StatementSerializer.SelectToSql(cte.Body);

            if (processedCteDefs.Count > 0)
            {
                var withSb = new StringBuilder();
                for (int i = 0; i < processedCteDefs.Count; i++)
                {
                    if (i > 0)
                        withSb.Append(", ");

                    withSb.Append(StatementSerializer.CteToSql(processedCteDefs[i]));
                }

                if (withSb.Length > 0)
                    cteBodySql = "WITH " + withSb + " " + cteBodySql;
            }

            b.AddOp4Str(Opcode.SubQueryEval, cteCursor, 0, 0, cteBodySql);
            ctx.CteDefs[cte.Name] = (cteCursor, cteTi);

            RewriteCteSourceCursors(cte.Name, cteTi, cteCursor, ctx, cursorMap);
            processedCteDefs.Add(cte);
        }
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
        List<(int cursor, int endLabel)> cursorMap)
    {
        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            var (alias, ti, oldCursor) = ctx.Tables[i];
            if (!SqlIdentifier.Equals(ti.Name, cteName)
                && !SqlIdentifier.Equals(alias, cteName))
            {
                continue;
            }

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
