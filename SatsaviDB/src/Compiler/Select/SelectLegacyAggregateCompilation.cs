using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static void CompileLegacyAggregateSelect(
        Select sel,
        SelectPlan selectPlan,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        Dictionary<int, (TableInfo ti, string? alias)> rTreeCursors,
        Dictionary<int, (string funcName, List<Expr> args, int argReg)> tvfJoinInfo,
        List<ResultColumn> resultExprs,
        int nCols,
        ref int cursorCount)
    {

            int resultBase = ctx.AllocTemp(nCols);
            for (int i = 0; i < nCols; i++)
                b.AddOp2(Opcode.Null, 0, resultBase + i);

            int aggLimitReg = -1;
            int aggOffsetReg = -1;
            if (sel.Limit != null)
            {
                aggLimitReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Limit, aggLimitReg, ctx);
            }
            if (sel.Offset != null)
            {
                aggOffsetReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Offset, aggOffsetReg, ctx);
            }


            bool requestedAggOrderBy = sel.OrderBy != null && sel.OrderBy.Count > 0;
            bool orderByMatchesGroupBy = !sel.WithTies && AggregateOrderByMatchesGroupBy(sel.GroupBy, sel.OrderBy);
            bool hasAggOrderBy = requestedAggOrderBy;
            int nAggOrderBy = requestedAggOrderBy ? sel.OrderBy!.Count : 0;
            int aggOutSorterCur = -1;
            int aggOutSortBase = -1;

            bool hasGroupBy = sel.GroupBy != null && sel.GroupBy.Count > 0;
            int nGroupBy = hasGroupBy ? sel.GroupBy!.Count : 0;

            var aggregateShape = AnalyzeLegacyAggregateShape(sel, resultExprs, nCols, hasGroupBy, nGroupBy);
            var aggInfoList = aggregateShape.AggInfoList;
            var nonAggInfoList = aggregateShape.NonAggInfoList;
            int totalAggSlots = aggregateShape.TotalAggSlots;
            var hiddenWrappedAggs = aggregateShape.HiddenWrappedAggs;
            var hiddenWrappedAggKeyMap = aggregateShape.HiddenWrappedAggKeyMap;
            var wrappedAggColSet = aggregateShape.WrappedAggColSet;
            int hiddenWrappedArgSlots = aggregateShape.HiddenWrappedArgSlots;
            var groupedStoredNonAggInfoList = aggregateShape.GroupedStoredNonAggInfoList;
            var groupedNonAggGroupKeyMap = aggregateShape.GroupedNonAggGroupKeyMap;
            int totalStoredNonAggSlots = aggregateShape.TotalStoredNonAggSlots;
            var groupKeyResultColumns = aggregateShape.GroupKeyResultColumns;
            var filterSlotMap = aggregateShape.FilterSlotMap;
            int totalDataCols = aggregateShape.TotalDataCols;
            int totalSorterCols = aggregateShape.TotalSorterCols;

            var joinState = AnalyzeLegacyAggregateJoinState(
                sel,
                selectPlan,
                schema,
                ctx,
                cursorMap,
                rTreeCursors,
                tvfJoinInfo,
                resultExprs,
                aggInfoList,
                nonAggInfoList);
            var joinOnCondsA = joinState.JoinOnConds;
            var matchedRegsA = joinState.MatchedRegs;
            var rowidProbeExprA = joinState.RowidProbeExpr;
            var indexProbeA = joinState.IndexProbe;
            var indexProbeRowidOnlyA = joinState.IndexProbeRowidOnly;
            var idxProbeCursorA = joinState.IdxProbeCursor;
            var idxProbeKeyRegA = joinState.IdxProbeKeyReg;
            var idxProbeKeyColsA = joinState.IdxProbeKeyCols;
            var innerIndexInfoA = joinState.InnerIndexInfo;
            var innerTableInfoA = joinState.InnerTableInfo;
            var innerIndexCoversJoinBodyA = joinState.InnerIndexCoversJoinBody;
            var hashJoinKeyA = joinState.HashJoinKey;
            var hashJoinHtIdA = joinState.HashJoinHtId;
            var hashJoinMatchTopA = joinState.HashJoinMatchTop;
            var hashJoinMatchRegA = joinState.HashJoinMatchReg;
            var hashJoinNoMatchLabelA = joinState.HashJoinNoMatchLabel;

            var streamingPlan = AnalyzeLegacyAggregateStreamingPlan(
                sel,
                schema,
                ctx,
                cursorMap,
                resultExprs,
                aggInfoList,
                nonAggInfoList,
                wrappedAggColSet,
                filterSlotMap,
                nGroupBy,
                hasGroupBy,
                requestedAggOrderBy,
                orderByMatchesGroupBy,
                hiddenWrappedAggs.Count);
            IndexInfo? streamingGroupByIndex = streamingPlan.StreamingGroupByIndex;
            QueryPlan? streamingGroupByIndexPlan = streamingPlan.StreamingGroupByIndexPlan;
            int streamingGroupByKeyOffset = streamingPlan.StreamingGroupByKeyOffset;
            bool isStreamingGroupBy = streamingPlan.IsStreamingGroupBy;
            bool isEqualityPrefixStreamingGroupBy = streamingPlan.IsEqualityPrefixStreamingGroupBy;
            bool isRowidStreamingGroupBy = streamingPlan.IsRowidStreamingGroupBy;
            bool isOuterKeyStreamingGroupBy = streamingPlan.IsOuterKeyStreamingGroupBy;
            bool isCoveringGroupBy = streamingPlan.IsCoveringGroupBy;

            var executionModes = AnalyzeLegacyAggregateExecutionModes(
                sel,
                cursorMap,
                aggregateShape,
                hasGroupBy,
                isStreamingGroupBy,
                isOuterKeyStreamingGroupBy);

            if (isStreamingGroupBy && orderByMatchesGroupBy)
            {
                hasAggOrderBy = false;
                nAggOrderBy = 0;
            }

            if (hasAggOrderBy)
            {
                var aggregateOrderOutput = SetupLegacyAggregateOrderOutput(
                    sel,
                    nCols,
                    nAggOrderBy,
                    ctx,
                    b,
                    ref cursorCount);
                aggOutSorterCur = aggregateOrderOutput.SorterCursor;
                aggOutSortBase = aggregateOrderOutput.SortBase;
            }

            if (isStreamingGroupBy)
            {
                EmitStreamingGroupByAggregate(
                    sel,
                    ctx,
                    b,
                    cursorMap,
                    resultExprs,
                    nCols,
                    ref cursorCount,
                    resultBase,
                    aggInfoList,
                    nonAggInfoList,
                    nGroupBy,
                    streamingGroupByIndex,
                    streamingGroupByIndexPlan,
                    streamingGroupByKeyOffset,
                    isRowidStreamingGroupBy,
                    isCoveringGroupBy,
                    aggLimitReg,
                    aggOffsetReg);
            }
            else if (executionModes.CanUseHashGroupByFastPath)
            {
                EmitHashGroupByFastPath(
                    sel,
                    ctx,
                    b,
                    cursorMap,
                    resultExprs,
                    resultBase,
                    nCols,
                    nGroupBy,
                    aggInfoList,
                    groupKeyResultColumns,
                    aggOutSorterCur,
                    nAggOrderBy,
                    aggOutSortBase,
                    aggLimitReg,
                    aggOffsetReg,
                    ref cursorCount);
            }
            else if (hasGroupBy)
            {
                bool useJoinHashAgg = executionModes.CanUseHashGroupByJoinFastPath;
                int groupAggStateId = -1;
                GroupAggSpec? groupAggSpec = null;
                int groupKeyBase = -1;
                int groupArgBase = -1;
                if (useJoinHashAgg)
                {
                    groupAggStateId = cursorCount++;
                    groupAggSpec = BuildGroupAggSpec(groupAggStateId, nGroupBy, resultExprs,
                        aggInfoList, groupKeyResultColumns);
                    groupKeyBase = ctx.AllocTemp(nGroupBy);
                    groupArgBase = groupAggSpec.ArgSlotCount > 0 ? ctx.AllocTemp(groupAggSpec.ArgSlotCount) : 0;
                }

                int groupSorterCur = -1;
                int grpSortBase = -1;
                if (!isOuterKeyStreamingGroupBy && !useJoinHashAgg)
                {
                    groupSorterCur = cursorCount++;
                    b.AllocCursor(groupSorterCur + 1);
                    b.AddOp4(Opcode.SorterOpen, groupSorterCur, nGroupBy, 0,
                             new P4Union { Ai = new int[nGroupBy] }, P4Type.IntArray);
                    grpSortBase = ctx.AllocTemp(Math.Max(totalSorterCols, 1));
                }

                var grpLoopTops = new List<int>();
                Expr? earlyWhereA = null;
                Expr? lateWhereA = sel.Where;
                if (sel.Where != null && cursorMap.Count > 1)
                    SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out earlyWhereA, out lateWhereA);

                var outerAccessA = PlanGroupedAggregateOuterAccess(
                    sel,
                    schema,
                    ctx,
                    b,
                    caseSensitiveLike,
                    cursorMap,
                    matchedRegsA.All(r => r < 0),
                    earlyWhereA,
                    lateWhereA,
                    joinOnCondsA,
                    resultExprs,
                    ref cursorCount);
                earlyWhereA = outerAccessA.EarlyWhere;
                lateWhereA = outerAccessA.LateWhere;
                QueryPlan? outerIndexPlanA = outerAccessA.IndexPlan;
                int outerIndexCursorA = outerAccessA.IndexCursor;
                int outerInValueCursorA = outerAccessA.InValueCursor;
                int outerInValueAdvanceLabelA = outerAccessA.InValueAdvanceLabel;
                int outerInValueLoopTopA = outerAccessA.InValueLoopTop;
                TableInfo? outerTableInfoA = outerAccessA.TableInfo;
                Dictionary<(int Cursor, int Column), int>? outerCoveredColumnRegsA = null;
                QueryPlan? outerRowidPlanA = outerAccessA.RowidPlan;
                int outerRowidKeyRegA = outerAccessA.RowidKeyReg;
                int outerRowidUpperRegA = outerAccessA.RowidUpperReg;

                if (TryEmitFastRowidJoinGroupedAggregate(
                        sel,
                        ctx,
                        b,
                        cursorMap,
                        resultExprs,
                        resultBase,
                        nCols,
                        outerRowidPlanA,
                        outerRowidKeyRegA,
                        outerRowidUpperRegA,
                        matchedRegsA.All(r => r < 0),
                        rowidProbeExprA,
                        indexProbeA,
                        hasAggOrderBy,
                        outerTableInfoA,
                        innerTableInfoA,
                        lateWhereA,
                        aggInfoList,
                        nonAggInfoList.Count,
                        ref cursorCount))
                {
                    return;
                }

                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (indexProbeA[i] == null || innerIndexInfoA[i] == null || innerTableInfoA[i] == null)
                        continue;
                    if (matchedRegsA[i] >= 0)
                        continue;

                    innerIndexCoversJoinBodyA[i] = CanUseCoveredAggregateJoinScan(
                        innerIndexInfoA[i]!,
                        innerTableInfoA[i]!,
                        cursorMap[i].cursor,
                        lateWhereA,
                        lateWhereA,
                        joinOnCondsA,
                        sel.OrderBy,
                        resultExprs,
                        sel,
                        ctx);
                }

                int grpSkipLabel = b.MakeLabel();
                if (useJoinHashAgg)
                {
                    b.AddOp4(Opcode.GroupAggOpen, groupAggStateId, 0, 0,
                        new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
                }

                if (cursorMap.Count > 0)
                {
                    outerCoveredColumnRegsA = EmitGroupedAggregateJoinStartup(
                        new GroupedAggregateJoinStartupContext
                        {
                            Sel = sel,
                            Builder = b,
                            CompileCtx = ctx,
                            CursorMap = cursorMap,
                            OuterAccess = outerAccessA,
                            LoopTops = grpLoopTops,
                            SkipLabel = grpSkipLabel,
                            EarlyWhere = earlyWhereA,
                            IsOuterKeyStreamingGroupBy = isOuterKeyStreamingGroupBy,
                            ResultBase = resultBase,
                            AggInfoList = aggInfoList,
                            RowidProbeExpr = rowidProbeExprA,
                            IndexProbe = indexProbeA,
                            MatchedRegs = matchedRegsA,
                            IdxProbeCursor = idxProbeCursorA,
                            IdxProbeKeyReg = idxProbeKeyRegA,
                            IdxProbeKeyCols = idxProbeKeyColsA,
                            HashJoinKey = hashJoinKeyA,
                            HashJoinHtId = hashJoinHtIdA,
                            HashJoinMatchReg = hashJoinMatchRegA,
                            HashJoinNoMatchLabel = hashJoinNoMatchLabelA,
                            TvfJoinInfo = tvfJoinInfo
                        },
                        ref cursorCount);
                    outerInValueAdvanceLabelA = outerAccessA.InValueAdvanceLabel;
                    outerInValueLoopTopA = outerAccessA.InValueLoopTop;
                }

                Dictionary<(int Cursor, int Column), int>? aggregateJoinColumnRegs =
                    EmitGroupedAggregateRowQualification(
                        new GroupedAggregateRowQualificationContext
                        {
                            Sel = sel,
                            Builder = b,
                            CompileCtx = ctx,
                            ResultExprs = resultExprs,
                            CursorMap = cursorMap,
                            SkipLabel = grpSkipLabel,
                            LateWhere = lateWhereA,
                            JoinOnConds = joinOnCondsA,
                            RowidProbeExpr = rowidProbeExprA,
                            IndexProbe = indexProbeA,
                            MatchedRegs = matchedRegsA,
                            IdxProbeCursor = idxProbeCursorA,
                            IdxProbeKeyReg = idxProbeKeyRegA,
                            IdxProbeKeyCols = idxProbeKeyColsA,
                            IndexProbeRowidOnly = indexProbeRowidOnlyA,
                            InnerIndexInfo = innerIndexInfoA,
                            InnerTableInfo = innerTableInfoA,
                            InnerIndexCoversJoinBody = innerIndexCoversJoinBodyA,
                            HashJoinKey = hashJoinKeyA,
                            HashJoinMatchReg = hashJoinMatchRegA,
                            HashJoinMatchTop = hashJoinMatchTopA,
                            AggInfoList = aggInfoList,
                            NonAggInfoList = nonAggInfoList,
                            ColumnRegs = outerCoveredColumnRegsA
                        });

                EmitGroupedAggregateRow(
                    new GroupedAggregateRowEmissionContext
                    {
                        Sel = sel,
                        Builder = b,
                        CompileCtx = ctx,
                        ResultExprs = resultExprs,
                        CursorMap = cursorMap,
                        IsOuterKeyStreamingGroupBy = isOuterKeyStreamingGroupBy,
                        UseJoinHashAgg = useJoinHashAgg,
                        ResultBase = resultBase,
                        NGroupBy = nGroupBy,
                        GroupKeyBase = groupKeyBase,
                        GroupArgBase = groupArgBase,
                        GroupAggStateId = groupAggStateId,
                        GroupAggSpec = groupAggSpec,
                        GroupSortBase = grpSortBase,
                        GroupSorterCursor = groupSorterCur,
                        TotalSorterCols = totalSorterCols,
                        TotalAggSlots = totalAggSlots,
                        TotalStoredNonAggSlots = totalStoredNonAggSlots,
                        HiddenWrappedArgSlots = hiddenWrappedArgSlots,
                        AggInfoList = aggInfoList,
                        GroupedStoredNonAggInfoList = groupedStoredNonAggInfoList,
                        HiddenWrappedAggs = hiddenWrappedAggs,
                        FilterSlotMap = filterSlotMap,
                        IndexProbeRowidOnly = indexProbeRowidOnlyA,
                        IdxProbeCursor = idxProbeCursorA,
                        ColumnRegs = aggregateJoinColumnRegs
                    });
                b.ResolveLabel(grpSkipLabel);

                var aggregateJoinTail = new LegacyAggregateJoinTailContext
                {
                    Sel = sel,
                    Builder = b,
                    CompileCtx = ctx,
                    ResultExprs = resultExprs,
                    CursorMap = cursorMap,
                    LoopTops = grpLoopTops,
                    MatchedRegs = matchedRegsA,
                    HashJoinHtId = hashJoinHtIdA,
                    HashJoinMatchReg = hashJoinMatchRegA,
                    HashJoinMatchTop = hashJoinMatchTopA,
                    HashJoinNoMatchLabel = hashJoinNoMatchLabelA,
                    IndexProbe = indexProbeA,
                    IdxProbeCursor = idxProbeCursorA,
                    HasOuterIndexPlan = outerIndexPlanA != null,
                    OuterIndexCursor = outerIndexCursorA,
                    OuterInValueCursor = outerInValueCursorA,
                    OuterInValueAdvanceLabel = outerInValueAdvanceLabelA,
                    OuterInValueLoopTop = outerInValueLoopTopA,
                    IsOuterKeyStreamingGroupBy = isOuterKeyStreamingGroupBy,
                    LateWhere = lateWhereA,
                    AggregateJoinColumnRegs = aggregateJoinColumnRegs,
                    UseJoinHashAgg = useJoinHashAgg,
                    NGroupBy = nGroupBy,
                    GroupKeyBase = groupKeyBase,
                    GroupArgBase = groupArgBase,
                    GroupAggStateId = groupAggStateId,
                    GroupAggSpec = groupAggSpec,
                    GroupSortBase = grpSortBase,
                    GroupSorterCursor = groupSorterCur,
                    TotalSorterCols = totalSorterCols,
                    TotalDataCols = totalDataCols,
                    TotalAggSlots = totalAggSlots,
                    TotalStoredNonAggSlots = totalStoredNonAggSlots,
                    HiddenWrappedArgSlots = hiddenWrappedArgSlots,
                    AggInfoList = aggInfoList,
                    NonAggInfoList = nonAggInfoList,
                    GroupedStoredNonAggInfoList = groupedStoredNonAggInfoList,
                    GroupKeyResultColumns = groupKeyResultColumns,
                    GroupedNonAggGroupKeyMap = groupedNonAggGroupKeyMap,
                    HiddenWrappedAggKeyMap = hiddenWrappedAggKeyMap,
                    WrappedAggColSet = wrappedAggColSet,
                    HiddenWrappedAggs = hiddenWrappedAggs,
                    FilterSlotMap = filterSlotMap,
                    ResultBase = resultBase,
                    NCols = nCols,
                    AggOutSorterCur = aggOutSorterCur,
                    NAggOrderBy = nAggOrderBy,
                    AggOutSortBase = aggOutSortBase,
                    AggLimitReg = aggLimitReg,
                    AggOffsetReg = aggOffsetReg
                };

                EmitLegacyAggregateJoinLoopTail(aggregateJoinTail);
                EmitGroupedAggregateResults(aggregateJoinTail);
            }
            else
            {

                var noGrpHidRegs = new int[hiddenWrappedAggs.Count];
                for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
                {
                    noGrpHidRegs[wh] = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, noGrpHidRegs[wh]);
                }

                var noGroupScan = CreateNoGroupAggregateScanContext(
                    sel,
                    schema,
                    ctx,
                    caseSensitiveLike,
                    cursorMap,
                    matchedRegsA);

                if (TryEmitFastNoGroupRowidJoinAggregate(
                        new FastNoGroupRowidJoinAggregateContext
                        {
                            Sel = sel,
                            Scan = noGroupScan,
                            ResultExprs = resultExprs,
                            ResultBase = resultBase,
                            NCols = nCols,
                            CursorMap = cursorMap,
                            MatchedRegs = matchedRegsA,
                            RowidProbeExpr = rowidProbeExprA,
                            IndexProbe = indexProbeA,
                            InnerTableInfo = innerTableInfoA,
                            AggInfoList = aggInfoList,
                            NonAggInfoList = nonAggInfoList,
                            HasAggregateOrderBy = hasAggOrderBy,
                            HiddenWrappedAggregateCount = hiddenWrappedAggs.Count
                        },
                        ctx,
                        b))
                {
                    return;
                }

                EmitNoGroupAggregateExecution(
                    new NoGroupAggregateExecutionContext
                    {
                        Sel = sel,
                        Scan = noGroupScan,
                        ResultExprs = resultExprs,
                        ResultBase = resultBase,
                        NCols = nCols,
                        AggInfoList = aggInfoList,
                        NonAggInfoList = nonAggInfoList,
                        HiddenWrappedAggs = hiddenWrappedAggs,
                        HiddenAggRegs = noGrpHidRegs,
                        WrappedAggColSet = wrappedAggColSet,
                        CursorMap = cursorMap,
                        JoinOnConds = joinOnCondsA,
                        RowidProbeExpr = rowidProbeExprA,
                        IndexProbe = indexProbeA,
                        MatchedRegs = matchedRegsA,
                        IdxProbeCursor = idxProbeCursorA,
                        IdxProbeKeyReg = idxProbeKeyRegA,
                        IdxProbeKeyCols = idxProbeKeyColsA,
                        InnerTableInfo = innerTableInfoA,
                        InnerIndexInfo = innerIndexInfoA,
                        TvfJoinInfo = tvfJoinInfo,
                        AggOutSorterCur = hasAggOrderBy ? aggOutSorterCur : -1,
                        NAggOrderBy = nAggOrderBy,
                        AggOutSortBase = aggOutSortBase
                    },
                    ctx,
                    b,
                    ref cursorCount);
            }


            if (hasAggOrderBy)
            {
                EmitLegacyAggregateOrderedResultDrain(
                    aggOutSorterCur,
                    nCols,
                    aggLimitReg,
                    aggOffsetReg,
                    ctx,
                    b);
            }

            EmitLegacyResultMetadata(resultExprs, nCols, -1, 0, b);
    }
}
