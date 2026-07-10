using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static void EmitGroupedAggregateRow(GroupedAggregateRowEmissionContext emission)
    {
        var sel = emission.Sel;
        var b = emission.Builder;
        var ctx = emission.CompileCtx;
        var resultExprs = emission.ResultExprs;

        if (emission.IsOuterKeyStreamingGroupBy)
        {
            foreach (var (ci, fn, na, star, _) in emission.AggInfoList)
            {
                int actualArgCount = star ? 0 : na;
                if (actualArgCount > 0)
                {
                    int argReg = ctx.AllocTemp(actualArgCount);
                    for (int j = 0; j < actualArgCount; j++)
                    {
                        var argExpr = resultExprs[ci].Expression!.Args![j];
                        if (emission.IndexProbeRowidOnly[1] &&
                            TryCompileIndexProbeRowidArg(argExpr, emission.CursorMap[1].cursor,
                                emission.IdxProbeCursor[1], argReg + j, ctx, b))
                            continue;

                        if (emission.ColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(argExpr, argReg + j, ctx, emission.ColumnRegs);
                        else
                            ExprCompiler.Compile(argExpr, argReg + j, ctx);
                    }

                    b.AddOp4Str(Opcode.AggStep, actualArgCount, argReg, emission.ResultBase + ci, fn);
                }
                else
                {
                    b.AddOp4Str(Opcode.AggStep, 0, 0, emission.ResultBase + ci, fn);
                }
            }

            return;
        }

        if (emission.UseJoinHashAgg)
        {
            EmitGroupAggStep(sel, b, ctx, resultExprs, emission.NGroupBy,
                emission.GroupKeyBase, emission.GroupArgBase, emission.GroupAggStateId,
                emission.GroupAggSpec!, emission.ColumnRegs);
            return;
        }

        EmitGroupedSorterInsertRow(
            sel,
            b,
            ctx,
            resultExprs,
            emission.NGroupBy,
            emission.GroupSortBase,
            emission.GroupSorterCursor,
            emission.TotalSorterCols,
            emission.TotalAggSlots,
            emission.TotalStoredNonAggSlots,
            emission.HiddenWrappedArgSlots,
            emission.AggInfoList,
            emission.GroupedStoredNonAggInfoList,
            emission.HiddenWrappedAggs,
            emission.FilterSlotMap,
            emission.ColumnRegs);
    }

    private static void EmitGroupedSorterInsertRow(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int nGroupBy,
        int grpSortBase,
        int groupSorterCur,
        int totalSorterCols,
        int totalAggSlots,
        int totalStoredNonAggSlots,
        int hiddenWrappedArgSlots,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> groupedStoredNonAggInfoList,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        Dictionary<int, int> filterSlotMap,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int k = 0; k < nGroupBy; k++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(sel.GroupBy![k], grpSortBase + k, ctx, columnRegs);
            else
                ExprCompiler.Compile(sel.GroupBy![k], grpSortBase + k, ctx);
        }

        foreach (var (ci, _, na, star, slot) in aggInfoList)
        {
            int actualArgCount = star ? 0 : na;
            for (int j = 0; j < actualArgCount; j++)
            {
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!.Args![j],
                        grpSortBase + nGroupBy + slot + j, ctx, columnRegs);
                else
                    ExprCompiler.Compile(resultExprs[ci].Expression!.Args![j],
                        grpSortBase + nGroupBy + slot + j, ctx);
            }
        }

        foreach (var (ci, slot) in groupedStoredNonAggInfoList)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!,
                    grpSortBase + nGroupBy + totalAggSlots + slot, ctx, columnRegs);
            else
                ExprCompiler.Compile(resultExprs[ci].Expression!,
                    grpSortBase + nGroupBy + totalAggSlots + slot, ctx);
        }

        foreach (var (_, argCount, star, argSlot, _, aggExpr) in hiddenWrappedAggs)
        {
            if (star || aggExpr.Args == null)
                continue;

            for (int j = 0; j < argCount && j < aggExpr.Args.Count; j++)
            {
                int targetReg = grpSortBase + nGroupBy + totalAggSlots + totalStoredNonAggSlots + argSlot + j;
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(aggExpr.Args[j], targetReg, ctx, columnRegs);
                else
                    ExprCompiler.Compile(aggExpr.Args[j], targetReg, ctx);
            }
        }

        int filterBaseOffset = nGroupBy + totalAggSlots + totalStoredNonAggSlots + hiddenWrappedArgSlots;
        foreach (var (ci, filterSlot) in filterSlotMap)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!.Filter!,
                    grpSortBase + filterBaseOffset + filterSlot, ctx, columnRegs);
            else
                ExprCompiler.Compile(resultExprs[ci].Expression!.Filter!,
                    grpSortBase + filterBaseOffset + filterSlot, ctx);
        }

        b.AddOp3(Opcode.SorterInsert, groupSorterCur, grpSortBase, totalSorterCols);
    }

    private static void EmitLegacyAggregateOuterNullRow(
        LegacyAggregateJoinTailContext tail,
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

    private static void EmitLegacyOuterKeyStreamingAggregateResult(
        LegacyAggregateJoinTailContext tail,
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

    private static void EmitLegacyAggregateJoinLoopTail(LegacyAggregateJoinTailContext tail)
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
                        EmitLegacyAggregateOuterNullRow(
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
                EmitLegacyOuterKeyStreamingAggregateResult(tail, endLabel);

            b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[i]);
            if (i == 0 && tail.OuterInValueCursor >= 0)
            {
                b.ResolveLabel(tail.OuterInValueAdvanceLabel);
                b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
            }

            b.ResolveLabel(endLabel);

            if (i > 0 && tail.MatchedRegs[i] >= 0 && !tail.IsOuterKeyStreamingGroupBy)
                EmitLegacyAggregateOuterNullRow(tail, cursor, tail.MatchedRegs[i]);
        }
    }

}
