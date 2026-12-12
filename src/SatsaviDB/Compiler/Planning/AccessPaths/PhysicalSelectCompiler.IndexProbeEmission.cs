using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static void CompileIndexPrefix(QueryPlan plan, int destReg, CompileContext ctx)
    {
        if (plan.IndexPrefixTerms == null)
            return;

        for (int i = 0; i < plan.IndexPrefixTerms.Count; i++)
            ExprCompiler.Compile(plan.IndexPrefixTerms[i].ValueExpr, destReg + i, ctx);
    }

    private static bool TryCompileIndexProbeRowidArg(
        Expr? expr,
        int innerCursor,
        int indexCursor,
        int targetReg,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (!ExprIsCursorRowid(expr, innerCursor, ctx))
            return false;
        b.AddOp2(Opcode.IdxRowid, indexCursor, targetReg);
        return true;
    }

    private static void CompileIndexProbeKey(
        IndexJoinProbe probe,
        int targetReg,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        var keyExprs = probe.OuterKeyExprs;
        int keyCount = Math.Max(1, probe.KeyColumnCount);
        if (keyExprs == null || keyExprs.Count < keyCount)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(probe.OuterKeyExpr, targetReg, ctx, columnRegs);
            else
                ExprCompiler.Compile(probe.OuterKeyExpr, targetReg, ctx);
            return;
        }

        for (int i = 0; i < keyCount; i++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(keyExprs[i], targetReg + i, ctx, columnRegs);
            else
                ExprCompiler.Compile(keyExprs[i], targetReg + i, ctx);
            if (probe.KeyAffinities != null && i < probe.KeyAffinities.Count)
                ExprCompiler.EmitValueAffinity(ctx.Builder, targetReg + i, probe.KeyAffinities[i]);
        }
    }
}
