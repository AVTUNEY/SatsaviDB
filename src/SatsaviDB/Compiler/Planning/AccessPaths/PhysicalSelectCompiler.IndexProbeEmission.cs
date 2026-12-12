using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static void CompileIndexPrefix(QueryPlan plan, int destReg, CompileContext ctx)
    {
        if (plan.IndexPrefixTerms == null)
            return;

        for (int i = 0; i < plan.IndexPrefixTerms.Count; i++)
            ExprCompiler.Compile(plan.IndexPrefixTerms[i].ValueExpr, destReg + i, ctx);
    }

    private static void EmitExitOnNullKey(int keyReg, int keyCount, int exitLabel, VdbeBuilder b)
    {
        for (int i = 0; i < keyCount; i++)
            b.AddOp2(Opcode.IsNull, keyReg + i, exitLabel);
    }

    private static void EmitIsNullSeek(
        QueryPlan plan, int indexCursor, int keyReg, int exitLabel, CompileContext ctx, VdbeBuilder b, bool reverse = false)
    {
        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        CompileIndexPrefix(plan, keyReg, ctx);
        EmitExitOnNullKey(keyReg, prefixCount, exitLabel, b);
        b.AddOp2(Opcode.Null, 0, keyReg + prefixCount);
        if (!reverse && IndexScanBounds.StartsWithNulls(plan, ctx.Schema.FindIndex(plan.IndexName!)))
            b.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
        else
            b.AddOp4Int(reverse ? Opcode.SeekLE : Opcode.SeekGE, indexCursor, exitLabel, keyReg, prefixCount + 1);
    }

    private static void EmitIndexRangeSeek(
        QueryPlan plan, IndexScanBounds bounds, int indexCursor, int keyReg, int exitLabel, CompileContext ctx, VdbeBuilder b)
    {
        int keyCount = EmitIndexRangeKey(plan, bounds.First, keyReg, exitLabel, ctx, b);
        if (keyCount == 0)
        {
            b.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
            return;
        }

        var seek = bounds.First == null || bounds.IncludesFirst ? Opcode.SeekGE : Opcode.SeekGT;
        b.AddOp4Int(seek, indexCursor, exitLabel, keyReg, keyCount);
    }

    private static void EmitIndexRangeStop(
        QueryPlan plan, IndexScanBounds bounds, int indexCursor, int exitLabel, CompileContext ctx, VdbeBuilder b)
    {
        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        if (bounds.Last == null && prefixCount == 0)
            return;
        int keyReg = ctx.AllocTemp(prefixCount + 1);
        int keyCount = EmitIndexRangeKey(plan, bounds.Last, keyReg, exitLabel, ctx, b);
        var stop = bounds.Last == null || bounds.IncludesLast ? Opcode.IdxGT : Opcode.IdxGE;
        b.AddOp4Int(stop, indexCursor, exitLabel, keyReg, keyCount);
    }

    private static int EmitIndexRangeKey(
        QueryPlan plan, WhereTerm? bound, int keyReg, int exitLabel, CompileContext ctx, VdbeBuilder b)
    {
        int keyCount = plan.IndexPrefixTerms?.Count ?? 0;
        CompileIndexPrefix(plan, keyReg, ctx);
        if (bound != null)
            ExprCompiler.Compile(bound.Value.ValueExpr, keyReg + keyCount++, ctx);
        EmitExitOnNullKey(keyReg, keyCount, exitLabel, b);
        return keyCount;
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
            if (probe.KeyAffinities == null || i >= probe.KeyAffinities.Count || !ExprCompiler.ConvertsOperands(probe.KeyAffinities[i]))
                continue;
            ExprCompiler.ForgetConvertedColumn(keyExprs[i], targetReg + i, probe.KeyAffinities[i], ctx, columnRegs);
            ExprCompiler.EmitValueAffinity(ctx.Builder, targetReg + i, probe.KeyAffinities[i]);
        }
    }
}
