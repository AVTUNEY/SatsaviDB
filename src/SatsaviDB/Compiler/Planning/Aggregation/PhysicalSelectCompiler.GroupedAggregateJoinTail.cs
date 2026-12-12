using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static void EmitPhysicalOuterKeyStreamingAggregateResult(
        PhysicalAggregateJoinTailContext tail,
        int endLabel)
    {
        var b = tail.Builder;
        var ctx = tail.CompileCtx;

        var havingMap = new Dictionary<string, int>(ExpressionText.Comparer);
        var havingExprMap = new Dictionary<Expr, int>();
        foreach (var (ci, _, _, _, _) in tail.AggInfoList)
        {
            AddHavingResultMapping(havingMap, havingExprMap, tail.ResultExprs[ci].Expression, tail.ResultBase + ci);
            string? alias = tail.ResultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = tail.ResultBase + ci;
        }

        int emptyGroupLabel = b.MakeLabel();
        b.AddOp2(Opcode.IfNot, tail.StreamingGroupRowsReg, emptyGroupLabel);

        foreach (var (ci, fn, _, _, _) in tail.AggInfoList)
            b.AddOp4Str(Opcode.AggFinal, tail.ResultBase + ci, tail.ResultBase + ci, 0, fn);

        foreach (var (ci, _) in tail.NonAggInfoList)
        {
            if (tail.AggregateJoinColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(tail.ResultExprs[ci].Expression!, tail.ResultBase + ci,
                    ctx, tail.AggregateJoinColumnRegs);
            else
                ExprCompiler.Compile(tail.ResultExprs[ci].Expression!, tail.ResultBase + ci, ctx);
        }

        EmitHavingAndResult(tail.Sel, tail.ResultBase, tail.NCols, endLabel, ctx, b, havingMap,
            tail.AggOutSorterCur, tail.NAggOrderBy, tail.AggOutSortBase, tail.Sel.OrderBy,
            tail.AggLimitReg, tail.AggOffsetReg, havingExprMap);
        b.ResolveLabel(emptyGroupLabel);
    }

    private static void EmitPhysicalAggregateJoinLoopTail(PhysicalAggregateJoinTailContext tail)
    {
        var b = tail.Builder;
        if (tail.CursorMap.Count == 0)
            return;

        if (tail.LoopInputs != null && tail.LoopFrame != null)
            EmitInnerJoinLoopTails(tail.LoopInputs, tail.LoopFrame, tail.CursorMap, b);

        var (cursor, endLabel) = tail.CursorMap[0];
        int nextCursor = tail.HasOuterIndexPlan ? tail.OuterIndexCursor : cursor;

        if (tail.IsOuterKeyStreamingGroupBy)
            EmitPhysicalOuterKeyStreamingAggregateResult(tail, endLabel);

        b.ResolveLabel(tail.OuterAdvanceLabel);
        b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[0]);
        if (tail.OuterInValueCursor >= 0)
        {
            b.ResolveLabel(tail.OuterInValueAdvanceLabel);
            b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
        }

        b.ResolveLabel(endLabel);
    }
}
