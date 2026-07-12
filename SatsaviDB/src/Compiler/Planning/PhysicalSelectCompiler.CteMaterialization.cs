using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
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

        var processedCteDefs = new List<CteDefinition>();
        foreach (var cte in sel.Ctes)
        {
            bool isRecursive = cte.Body.CompoundOp == CompoundOp.UnionAll
                && cte.Body.Prior != null
                && HasSelfRef(cte.Body.From, cte.Name);

            if (isRecursive)
            {
                CompileRecursiveCte(cte, b, schema, ctx, ref cursorCount, cursorMap);
                processedCteDefs.Add(cte);
                continue;
            }

            int cteCursor = cursorCount++;
            b.AllocCursor(cteCursor + 1);
            b.AddOp2(Opcode.OpenEphemeral, cteCursor, 0);

            var cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames);
            string cteBodySql = StatementSerializer.SelectToSql(cte.Body);

            if (processedCteDefs.Count > 0)
            {
                var withSb = new StringBuilder();
                for (int i = 0; i < processedCteDefs.Count; i++)
                {
                    if (i > 0)
                        withSb.Append(", ");

                    withSb.Append(processedCteDefs[i].Name)
                        .Append(" AS (")
                        .Append(StatementSerializer.SelectToSql(processedCteDefs[i].Body))
                        .Append(')');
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
            if (!string.Equals(ti.Name, cteName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(alias, cteName, StringComparison.OrdinalIgnoreCase))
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
