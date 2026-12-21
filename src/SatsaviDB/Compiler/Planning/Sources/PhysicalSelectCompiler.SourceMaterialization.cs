using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalMaterializedSources
    {
        public Dictionary<int, (TableInfo ti, string? alias)> RTreeCursors { get; } = new();
        public Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> TvfJoinInfo { get; } = new();
    }

    private static PhysicalMaterializedSources MaterializePhysicalSources(
        Select reader,
        PhysicalSourceSetup sourceSetup,
        VdbeBuilder b,
        CompileContext ctx,
        List<(int cursor, int endLabel)> cursorMap)
    {
        var materialized = new PhysicalMaterializedSources();

        OpenPendingTableSources(sourceSetup, b, materialized);
        MaterializeValuesSources(sourceSetup, b, ctx);
        MaterializeTableValuedFunctions(sourceSetup, b, ctx, cursorMap, materialized);
        MaterializeSubSelectSources(reader, sourceSetup, b);

        return materialized;
    }

    private static void OpenPendingTableSources(
        PhysicalSourceSetup sourceSetup,
        VdbeBuilder b,
        PhysicalMaterializedSources materialized)
    {
        foreach (var (cursor, rootPage, _, ti) in sourceSetup.PendingOpens)
        {
            b.AllocCursor(cursor + 1);
            if (ti.IsFts5 || ti.IsRTree || ti.IsFts5Vocab)
            {
                b.AddOp4Str(Opcode.OpenRead, cursor, 0, 0, SchemaRouting.TableTag(ti));
            }
            else if (rootPage >= 0)
            {
                bool isAttached = !SqlIdentifier.Equals(ti.Schema, "main");
                if (isAttached)
                    b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{ti.Schema}.{ti.Name}");
                else
                    b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);
            }
            else
            {
                b.AddOp2(Opcode.OpenEphemeral, cursor, 0);
            }
        }

        foreach (var (cursor, _, alias, ti) in sourceSetup.PendingOpens)
        {
            if (ti.IsRTree)
                materialized.RTreeCursors[cursor] = (ti, alias);
        }
    }

    private static void MaterializeValuesSources(
        PhysicalSourceSetup sourceSetup,
        VdbeBuilder b,
        CompileContext ctx)
    {
        foreach (var (vCur, rows, nvc) in sourceSetup.PendingValues)
        {
            int vRowidReg = b.AllocReg(1);
            int vRecReg = b.AllocReg(1);
            int vColBase = b.AllocReg(Math.Max(nvc, 1));
            b.AddOp2(Opcode.Integer, 0, vRowidReg);

            foreach (var row in rows)
            {
                for (int ci = 0; ci < nvc; ci++)
                {
                    if (ci < row.Count)
                        ExprCompiler.Compile(row[ci], vColBase + ci, ctx);
                    else
                        b.AddOp2(Opcode.Null, 0, vColBase + ci);
                }

                b.AddOp3(Opcode.MakeRecord, vColBase, nvc, vRecReg);
                b.AddOp2(Opcode.AddImm, vRowidReg, 1);
                b.AddOp3(Opcode.Insert, vCur, vRecReg, vRowidReg);
            }
        }
    }

    private static void MaterializeTableValuedFunctions(
        PhysicalSourceSetup sourceSetup,
        VdbeBuilder b,
        CompileContext ctx,
        List<(int cursor, int endLabel)> cursorMap,
        PhysicalMaterializedSources materialized)
    {
        foreach (var (tvfCur, funcName, args, _, _) in sourceSetup.PendingTvfs)
        {
            b.AllocCursor(tvfCur + 1);
            b.AddOp2(Opcode.OpenEphemeral, tvfCur, 0);

            int arg0Reg = ctx.AllocTemp(Math.Max(args.Count, 1));
            int tvfPos = cursorMap.FindIndex(c => c.cursor == tvfCur);
            if (tvfPos > 0)
            {
                materialized.TvfJoinInfo[tvfCur] = (funcName, args, arg0Reg);
                continue;
            }

            for (int ai = 0; ai < args.Count; ai++)
                ExprCompiler.Compile(args[ai], arg0Reg + ai, ctx);

            if (args.Count == 0)
                b.AddOp2(Opcode.Null, 0, arg0Reg);

            b.AddOp4Str(Opcode.TvfOpen, tvfCur, arg0Reg, args.Count, funcName);
        }
    }

    private static void MaterializeSubSelectSources(
        Select reader,
        PhysicalSourceSetup sourceSetup,
        VdbeBuilder b)
    {
        foreach (var (cursor, subSelect, visibleCtes) in sourceSetup.PendingSubSelects)
        {
            Select source = WithVisibleCtes(subSelect, visibleCtes);
            b.AddOp4Str(Opcode.SubQueryEval, cursor, SubqueryMode(reader, source), 0, StatementSerializer.SelectToSql(source));
        }
    }
}
