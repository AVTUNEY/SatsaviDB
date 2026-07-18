using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static void EmitPhysicalAggregateOuterNullRow(
        PhysicalAggregateJoinTailContext tail,
        int cursor,
        int matchedReg,
        int? noMatchLabel = null)
    {
        var b = tail.Builder;
        var ctx = tail.CompileCtx;

        int afterNull = b.MakeLabel();
        b.AddOp2(Opcode.If, matchedReg, afterNull);
        if (noMatchLabel.HasValue)
            b.ResolveLabel(noMatchLabel.Value);

        b.AddOp2(Opcode.NullRow, cursor, 0);
        if (tail.LateWhere != null)
        {
            int nullCondReg = ctx.AllocTemp();
            ExprCompiler.Compile(tail.LateWhere, nullCondReg, ctx);
            b.AddOp2(Opcode.IfNot, nullCondReg, afterNull);
        }

        if (tail.UseJoinHashAgg)
        {
            EmitGroupAggStep(tail.Sel, b, ctx, tail.ResultExprs, tail.NGroupBy,
                tail.GroupKeyBase, tail.GroupArgBase, tail.GroupAggStateId, tail.GroupAggSpec!);
        }
        else
        {
            EmitGroupedSorterInsertRow(
                tail.Sel,
                b,
                ctx,
                tail.ResultExprs,
                tail.NGroupBy,
                tail.GroupSortBase,
                tail.GroupSorterCursor,
                tail.TotalSorterCols,
                tail.TotalAggSlots,
                tail.TotalStoredNonAggSlots,
                tail.HiddenWrappedArgSlots,
                tail.AggInfoList,
                tail.GroupedStoredNonAggInfoList,
                tail.HiddenWrappedAggs,
                tail.FilterSlotMap);
        }

        b.ResolveLabel(afterNull);
    }

    private static void EmitPhysicalOuterKeyStreamingAggregateResult(
        PhysicalAggregateJoinTailContext tail,
        int endLabel)
    {
        var b = tail.Builder;
        var ctx = tail.CompileCtx;

        var havingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var havingExprMap = new Dictionary<Expr, int>();
        foreach (var (ci, _, _, _, _) in tail.AggInfoList)
        {
            AddHavingResultMapping(havingMap, havingExprMap, tail.ResultExprs[ci].Expression, tail.ResultBase + ci);
            string? alias = tail.ResultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = tail.ResultBase + ci;
        }

        if (tail.MatchedRegs[1] >= 0)
        {
            int afterNull = b.MakeLabel();
            b.AddOp2(Opcode.If, tail.MatchedRegs[1], afterNull);
            foreach (var (ci, fn, na, star, _) in tail.AggInfoList)
                if (star || na == 0)
                    b.AddOp4Str(Opcode.AggStep, 0, 0, tail.ResultBase + ci, fn);
            b.ResolveLabel(afterNull);
        }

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
    }

    private static void EmitPhysicalAggregateJoinLoopTail(PhysicalAggregateJoinTailContext tail)
    {
        var b = tail.Builder;

        for (int i = tail.CursorMap.Count - 1; i >= 0; i--)
        {
            var (cursor, endLabel) = tail.CursorMap[i];
            if (i > 0 && tail.LoopTops[i] == -2)
            {
                b.AddOp2(Opcode.NextHashMatch, tail.HashJoinHtId[i], tail.HashJoinMatchReg[i]);
                b.AddOp2(Opcode.If, tail.HashJoinMatchReg[i], tail.HashJoinMatchTop[i]);
                if (tail.MatchedRegs[i] >= 0)
                {
                    if (!tail.IsOuterKeyStreamingGroupBy)
                    {
                        EmitPhysicalAggregateOuterNullRow(
                            tail,
                            cursor,
                            tail.MatchedRegs[i],
                            tail.HashJoinNoMatchLabel[i]);
                    }
                    else
                    {
                        b.ResolveLabel(tail.HashJoinNoMatchLabel[i]); // OKS: no action; accumulators stay null
                    }
                }

                b.ResolveLabel(endLabel);
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -1)
            {
                b.ResolveLabel(endLabel);
                continue;
            }

            int nextCursor = i == 0 && tail.HasOuterIndexPlan
                ? tail.OuterIndexCursor
                : (i > 0 && tail.IndexProbe[i] != null) ? tail.IdxProbeCursor[i] : cursor;

            if (tail.IsOuterKeyStreamingGroupBy && i == 0)
                EmitPhysicalOuterKeyStreamingAggregateResult(tail, endLabel);

            b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[i]);
            if (i == 0 && tail.OuterInValueCursor >= 0)
            {
                b.ResolveLabel(tail.OuterInValueAdvanceLabel);
                b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
            }

            b.ResolveLabel(endLabel);

            if (i > 0 && tail.MatchedRegs[i] >= 0 && !tail.IsOuterKeyStreamingGroupBy)
                EmitPhysicalAggregateOuterNullRow(tail, cursor, tail.MatchedRegs[i]);
        }
    }
}
