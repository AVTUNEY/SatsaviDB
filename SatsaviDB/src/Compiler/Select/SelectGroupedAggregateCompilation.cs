using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static void EmitGroupAggStep(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int nGroupBy,
        int groupKeyBase,
        int groupArgBase,
        int groupAggStateId,
        GroupAggSpec groupAggSpec,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int k = 0; k < nGroupBy; k++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(sel.GroupBy![k], groupKeyBase + k, ctx, columnRegs);
            else
                ExprCompiler.Compile(sel.GroupBy![k], groupKeyBase + k, ctx);
        }

        var emittedArgSlots = groupAggSpec.ArgSlotCount > 0 ? new bool[groupAggSpec.ArgSlotCount] : [];
        foreach (var fn in groupAggSpec.Functions)
        {
            if (fn.ArgCount <= 0)
                continue;

            var args = resultExprs[fn.ResultColumnIndex].Expression!.Args!;
            for (int j = 0; j < fn.ArgCount; j++)
            {
                int slot = fn.ArgOffset + j;
                if ((uint)slot >= (uint)emittedArgSlots.Length || emittedArgSlots[slot])
                    continue;
                emittedArgSlots[slot] = true;
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(args[j], groupArgBase + slot, ctx, columnRegs);
                else
                    ExprCompiler.Compile(args[j], groupArgBase + slot, ctx);
            }
        }

        b.AddOp4(Opcode.GroupAggStep, groupAggStateId, groupKeyBase, groupArgBase,
            new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
    }

    private static void EmitHashGroupByFastPath(
        Select sel,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        int nGroupBy,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns,
        int aggOutSorterCur,
        int nAggOrderBy,
        int aggOutSortBase,
        int aggLimitReg,
        int aggOffsetReg,
        ref int cursorCount)
    {
        int groupAggStateId = cursorCount++;
        var groupAggSpec = BuildGroupAggSpec(groupAggStateId, nGroupBy, resultExprs,
            aggInfoList, groupKeyResultColumns);

        b.AddOp4(Opcode.GroupAggOpen, groupAggStateId, 0, 0,
            new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);

        int groupKeyBase = ctx.AllocTemp(nGroupBy);
        int groupArgBase = groupAggSpec.ArgSlotCount > 0 ? ctx.AllocTemp(groupAggSpec.ArgSlotCount) : 0;

        b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
        int hashLoopTop = b.Vdbe.NOp;

        int hashSkipLabel = b.MakeLabel();
        if (sel.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, hashSkipLabel);
        }

        EmitGroupAggStep(sel, b, ctx, resultExprs, nGroupBy,
            groupKeyBase, groupArgBase, groupAggStateId, groupAggSpec);
        b.ResolveLabel(hashSkipLabel);

        b.AddOp2(Opcode.Next, cursorMap[0].cursor, hashLoopTop);
        b.ResolveLabel(cursorMap[0].endLabel);

        var hashHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var hashHavingExprMap = new Dictionary<Expr, int>();
        BuildGroupedHavingResultMaps(sel, resultExprs, aggInfoList, groupKeyResultColumns,
            resultBase, hashHavingMap, hashHavingExprMap);

        EmitGroupAggResults(sel, resultBase, nCols, groupAggStateId, ctx, b, groupAggSpec,
            hashHavingMap, aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy,
            aggLimitReg, aggOffsetReg, hashHavingExprMap);
    }

    private static bool TryEmitFastRowidJoinGroupedAggregate(
        Select sel,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        QueryPlan? outerRowidPlan,
        int outerRowidKeyReg,
        int outerRowidUpperReg,
        bool noMatchedJoinRegs,
        Expr?[] rowidProbeExpr,
        IndexJoinProbe?[] indexProbe,
        bool hasAggOrderBy,
        TableInfo? outerTableInfo,
        TableInfo?[] innerTableInfo,
        Expr? lateWhere,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int nonAggInfoCount,
        ref int cursorCount)
    {
        if (cursorMap.Count != 2 ||
            outerRowidPlan == null ||
            !noMatchedJoinRegs ||
            rowidProbeExpr[1] == null ||
            indexProbe[1] != null ||
            hasAggOrderBy ||
            sel.OrderBy != null ||
            !TryGetFastRowidJoinGroupLabelCountSumColumns(
                resultExprs,
                sel.GroupBy,
                rowidProbeExpr[1],
                cursorMap[0].cursor,
                outerTableInfo,
                cursorMap[1].cursor,
                innerTableInfo[1],
                lateWhere,
                sel.Having,
                aggInfoList,
                nonAggInfoCount,
                ctx,
                out int fastGroupJoinColumn,
                out int fastGroupSumColumn,
                out int fastGroupLabelColumn))
        {
            return false;
        }

        int lowerReg = -1;
        int lowerStrict = 0;
        int upperReg = -1;
        int upperMode = 0;

        if (outerRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
        {
            ExprCompiler.Compile(outerRowidPlan.EqualityTerm!.Value.ValueExpr, outerRowidKeyReg, ctx);
            lowerReg = outerRowidKeyReg;
            upperReg = outerRowidKeyReg;
            upperMode = 2;
        }
        else
        {
            if (outerRowidPlan.LowerBound != null)
            {
                ExprCompiler.Compile(outerRowidPlan.LowerBound.Value.ValueExpr, outerRowidKeyReg, ctx);
                lowerReg = outerRowidKeyReg;
                lowerStrict = outerRowidPlan.LowerOp == ">" ? 1 : 0;
            }

            if (outerRowidPlan.UpperBound != null)
            {
                ExprCompiler.Compile(outerRowidPlan.UpperBound.Value.ValueExpr, outerRowidUpperReg, ctx);
                upperReg = outerRowidUpperReg;
                upperMode = outerRowidPlan.UpperOp == "<=" ? 2 : 1;
            }
        }

        int fastGroupStateId = cursorCount++;
        int useSmallInnerRowidSet = ShouldUseRowidPayloadCache(innerTableInfo[1]) ? 1 : 0;
        b.AddOp4(Opcode.RowidJoinGroupLabelCountSum, cursorMap[0].cursor, cursorMap[1].cursor, fastGroupStateId,
            new P4Union
            {
                Ai = new[]
                {
                    -1,
                    fastGroupLabelColumn,
                    fastGroupJoinColumn,
                    fastGroupSumColumn,
                    lowerReg,
                    lowerStrict,
                    upperReg,
                    upperMode,
                    useSmallInnerRowidSet
                }
            },
            P4Type.IntArray);

        int fastEndLabel = b.MakeLabel();
        b.AddOp2(Opcode.RowidJoinGroupRewind, fastGroupStateId, fastEndLabel);
        int fastLoopTop = b.Vdbe.NOp;
        b.AddOp2(Opcode.RowidJoinGroupLoad, fastGroupStateId, resultBase);
        b.AddOp2(Opcode.ResultRow, resultBase, nCols);
        b.AddOp2(Opcode.RowidJoinGroupNext, fastGroupStateId, fastLoopTop);
        b.ResolveLabel(fastEndLabel);
        EmitLegacyResultMetadata(resultExprs, nCols, -1, 0, b);
        return true;
    }

    private static Dictionary<(int Cursor, int Column), int>? EmitGroupedAggregateRowQualification(
        GroupedAggregateRowQualificationContext qualification)
    {
        var sel = qualification.Sel;
        var b = qualification.Builder;
        var ctx = qualification.CompileCtx;
        var resultExprs = qualification.ResultExprs;
        var cursorMap = qualification.CursorMap;
        var columnRegs = qualification.ColumnRegs;

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (qualification.JoinOnConds[i] == null)
            {
                if (qualification.MatchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, qualification.MatchedRegs[i]);
                continue;
            }

            if (qualification.RowidProbeExpr[i] != null)
            {
                int rowidReg = ctx.AllocTemp();
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(qualification.RowidProbeExpr[i]!, rowidReg, ctx, columnRegs);
                else
                    ExprCompiler.Compile(qualification.RowidProbeExpr[i]!, rowidReg, ctx);

                b.AddOp2(Opcode.MustBeInt, rowidReg, qualification.SkipLabel);
                int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, qualification.SkipLabel, rowidReg);
                if (InnerCursorUnusedAfterPlanning(qualification.LateWhere, sel.GroupBy, sel.Having, sel.OrderBy,
                        resultExprs, qualification.AggInfoList, qualification.NonAggInfoList, cursorMap[i].cursor, ctx))
                    b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
                else
                    b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(qualification.InnerTableInfo[i]);
                continue;
            }

            if (qualification.IndexProbe[i] != null)
            {
                b.AddOp4Int(Opcode.IdxGT, qualification.IdxProbeCursor[i], cursorMap[i].endLabel,
                    qualification.IdxProbeKeyReg[i], qualification.IdxProbeKeyCols[i]);

                if (qualification.InnerIndexCoversJoinBody[i] &&
                    qualification.InnerIndexInfo[i] != null &&
                    qualification.InnerTableInfo[i] != null)
                {
                    var requiredInnerColumns = CollectReferencedTableColumnsForCache(
                        qualification.InnerTableInfo[i]!,
                        cursorMap[i].cursor,
                        ctx,
                        IndexProbeCacheExpressions(resultExprs, sel.OrderBy, qualification.LateWhere,
                            qualification.IndexProbe[i]!.Value.Residual, sel.Having, qualification.JoinOnConds, i,
                            sel.GroupBy));

                    int rowidReg = -1;
                    if (CoveredCacheNeedsRowid(qualification.InnerTableInfo[i]!, requiredInnerColumns))
                    {
                        rowidReg = ctx.AllocTemp();
                        b.AddOp2(Opcode.IdxRowid, qualification.IdxProbeCursor[i], rowidReg);
                    }

                    var innerCoveredRegs = EmitCoveredIndexColumnCache(
                        qualification.InnerIndexInfo[i]!,
                        qualification.InnerTableInfo[i]!,
                        cursorMap[i].cursor,
                        qualification.IdxProbeCursor[i],
                        rowidReg,
                        ctx,
                        b,
                        requiredInnerColumns);

                    if (columnRegs == null)
                        columnRegs = innerCoveredRegs;
                    else
                        foreach (var kv in innerCoveredRegs)
                            columnRegs[kv.Key] = kv.Value;
                }
                else if (!qualification.IndexProbeRowidOnly[i])
                {
                    int rowidReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.IdxRowid, qualification.IdxProbeCursor[i], rowidReg);
                    int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, qualification.SkipLabel, rowidReg);
                    b.Vdbe.AOp[notExistsOp].P5 =
                        RowidPayloadCacheMode(qualification.InnerTableInfo[i], qualification.InnerIndexInfo[i]);

                    if (qualification.InnerIndexInfo[i] != null && qualification.InnerTableInfo[i] != null)
                    {
                        var requiredInnerColumns = CollectReferencedTableColumnsForCache(
                            qualification.InnerTableInfo[i]!,
                            cursorMap[i].cursor,
                            ctx,
                            IndexProbeCacheExpressions(resultExprs, sel.OrderBy, qualification.LateWhere,
                                qualification.IndexProbe[i]!.Value.Residual, sel.Having, qualification.JoinOnConds, i,
                                sel.GroupBy));

                        var partialInnerRegs = EmitCoveredIndexColumnCache(
                            qualification.InnerIndexInfo[i]!,
                            qualification.InnerTableInfo[i]!,
                            cursorMap[i].cursor,
                            qualification.IdxProbeCursor[i],
                            rowidReg,
                            ctx,
                            b,
                            requiredInnerColumns);

                        if (partialInnerRegs.Count > 0)
                        {
                            if (columnRegs == null)
                                columnRegs = partialInnerRegs;
                            else
                                foreach (var kv in partialInnerRegs)
                                    columnRegs[kv.Key] = kv.Value;
                        }
                    }
                }

                if (qualification.IndexProbe[i]!.Value.Residual != null)
                {
                    int residualReg = ctx.AllocTemp();
                    if (columnRegs != null)
                        ExprCompiler.CompileWithColumnCache(qualification.IndexProbe[i]!.Value.Residual!, residualReg,
                            ctx, columnRegs);
                    else
                        ExprCompiler.Compile(qualification.IndexProbe[i]!.Value.Residual!, residualReg, ctx);
                    b.AddOp2(Opcode.IfNot, residualReg, qualification.SkipLabel);
                }

                if (qualification.MatchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, qualification.MatchedRegs[i]);
                continue;
            }

            if (qualification.HashJoinKey[i] != null)
            {
                qualification.HashJoinMatchTop[i] = b.Vdbe.NOp;
                int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, qualification.SkipLabel,
                    qualification.HashJoinMatchReg[i]);
                b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(qualification.InnerTableInfo[i]);

                if (qualification.JoinOnConds[i] != null)
                {
                    int condReg = ctx.AllocTemp();
                    if (columnRegs != null)
                        ExprCompiler.CompileWithColumnCache(qualification.JoinOnConds[i]!, condReg, ctx, columnRegs);
                    else
                        ExprCompiler.Compile(qualification.JoinOnConds[i]!, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, qualification.SkipLabel);
                }

                if (qualification.MatchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, qualification.MatchedRegs[i]);
                continue;
            }

            int joinCondReg = ctx.AllocTemp();
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(qualification.JoinOnConds[i]!, joinCondReg, ctx, columnRegs);
            else
                ExprCompiler.Compile(qualification.JoinOnConds[i]!, joinCondReg, ctx);
            b.AddOp2(Opcode.IfNot, joinCondReg, qualification.SkipLabel);
            if (qualification.MatchedRegs[i] >= 0)
                b.AddOp2(Opcode.Integer, 1, qualification.MatchedRegs[i]);
        }

        if (qualification.LateWhere != null)
        {
            int whereReg = ctx.AllocTemp();
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(qualification.LateWhere, whereReg, ctx, columnRegs);
            else
                ExprCompiler.Compile(qualification.LateWhere, whereReg, ctx);
            b.AddOp2(Opcode.IfNot, whereReg, qualification.SkipLabel);
        }

        return columnRegs;
    }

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

    private static GroupAggSpec BuildGroupAggSpec(
        int stateId,
        int nGroupBy,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns)
    {
        var argSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int nextArgSlot = 0;
        var funcs = new GroupAggFuncSpec[aggInfoList.Count];

        for (int i = 0; i < aggInfoList.Count; i++)
        {
            var ai = aggInfoList[i];
            int actualNA = ai.star ? 0 : ai.na;
            int argOffset = 0;
            if (actualNA == 1)
            {
                string argKey = StatementSerializer.ExprToSql(resultExprs[ai.ci].Expression!.Args![0]);
                if (!argSlots.TryGetValue(argKey, out argOffset))
                {
                    argOffset = nextArgSlot++;
                    argSlots[argKey] = argOffset;
                }
            }
            else if (actualNA > 1)
            {
                argOffset = nextArgSlot;
                nextArgSlot += actualNA;
            }

            funcs[i] = new GroupAggFuncSpec
            {
                FunctionName = ai.fn,
                ArgCount = actualNA,
                ArgOffset = argOffset,
                ResultColumnIndex = ai.ci
            };
        }

        return new GroupAggSpec
        {
            StateId = stateId,
            KeyCount = nGroupBy,
            ArgSlotCount = nextArgSlot,
            Functions = funcs,
            GroupKeyResultColumns = groupKeyResultColumns
        };
    }

}
