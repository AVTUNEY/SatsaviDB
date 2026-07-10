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

            bool requestedAggOrderBy = sel.OrderBy != null && sel.OrderBy.Count > 0;
            bool orderByMatchesGroupBy = !sel.WithTies && AggregateOrderByMatchesGroupBy(sel.GroupBy, sel.OrderBy);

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

            var aggregateOutput = SetupLegacyAggregateOutputState(
                sel,
                nCols,
                isStreamingGroupBy,
                orderByMatchesGroupBy,
                ctx,
                b,
                ref cursorCount);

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
                    aggregateOutput.LimitReg,
                    aggregateOutput.OffsetReg);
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
                    aggregateOutput.SorterCursor,
                    aggregateOutput.OrderByCount,
                    aggregateOutput.SortBase,
                    aggregateOutput.LimitReg,
                    aggregateOutput.OffsetReg,
                    ref cursorCount);
            }
            else if (hasGroupBy)
            {
                var groupedExecution = SetupGroupedAggregateExecutionState(
                    executionModes.CanUseHashGroupByJoinFastPath,
                    isOuterKeyStreamingGroupBy,
                    nGroupBy,
                    totalSorterCols,
                    resultExprs,
                    aggInfoList,
                    groupKeyResultColumns,
                    ctx,
                    b,
                    ref cursorCount);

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
                    joinState.MatchedRegs.All(r => r < 0),
                    earlyWhereA,
                    lateWhereA,
                    joinState.JoinOnConds,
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
                        joinState.MatchedRegs.All(r => r < 0),
                        joinState.RowidProbeExpr,
                        joinState.IndexProbe,
                        aggregateOutput.HasOrderBy,
                        outerTableInfoA,
                        joinState.InnerTableInfo,
                        lateWhereA,
                        aggInfoList,
                        nonAggInfoList.Count,
                        ref cursorCount))
                {
                    return;
                }

                MarkGroupedAggregateInnerIndexCoverage(
                    sel,
                    ctx,
                    cursorMap,
                    lateWhereA,
                    joinState.JoinOnConds,
                    resultExprs,
                    joinState.MatchedRegs,
                    joinState.IndexProbe,
                    joinState.InnerIndexInfo,
                    joinState.InnerTableInfo,
                    joinState.InnerIndexCoversJoinBody);

                int grpSkipLabel = b.MakeLabel();
                if (groupedExecution.UseJoinHashAgg)
                {
                    b.AddOp4(Opcode.GroupAggOpen, groupedExecution.GroupAggStateId, 0, 0,
                        new P4Union { P = groupedExecution.GroupAggSpec }, P4Type.GroupAggSpec);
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
                            RowidProbeExpr = joinState.RowidProbeExpr,
                            IndexProbe = joinState.IndexProbe,
                            MatchedRegs = joinState.MatchedRegs,
                            IdxProbeCursor = joinState.IdxProbeCursor,
                            IdxProbeKeyReg = joinState.IdxProbeKeyReg,
                            IdxProbeKeyCols = joinState.IdxProbeKeyCols,
                            HashJoinKey = joinState.HashJoinKey,
                            HashJoinHtId = joinState.HashJoinHtId,
                            HashJoinMatchReg = joinState.HashJoinMatchReg,
                            HashJoinNoMatchLabel = joinState.HashJoinNoMatchLabel,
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
                            JoinOnConds = joinState.JoinOnConds,
                            RowidProbeExpr = joinState.RowidProbeExpr,
                            IndexProbe = joinState.IndexProbe,
                            MatchedRegs = joinState.MatchedRegs,
                            IdxProbeCursor = joinState.IdxProbeCursor,
                            IdxProbeKeyReg = joinState.IdxProbeKeyReg,
                            IdxProbeKeyCols = joinState.IdxProbeKeyCols,
                            IndexProbeRowidOnly = joinState.IndexProbeRowidOnly,
                            InnerIndexInfo = joinState.InnerIndexInfo,
                            InnerTableInfo = joinState.InnerTableInfo,
                            InnerIndexCoversJoinBody = joinState.InnerIndexCoversJoinBody,
                            HashJoinKey = joinState.HashJoinKey,
                            HashJoinMatchReg = joinState.HashJoinMatchReg,
                            HashJoinMatchTop = joinState.HashJoinMatchTop,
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
                        UseJoinHashAgg = groupedExecution.UseJoinHashAgg,
                        ResultBase = resultBase,
                        NGroupBy = nGroupBy,
                        GroupKeyBase = groupedExecution.GroupKeyBase,
                        GroupArgBase = groupedExecution.GroupArgBase,
                        GroupAggStateId = groupedExecution.GroupAggStateId,
                        GroupAggSpec = groupedExecution.GroupAggSpec,
                        GroupSortBase = groupedExecution.GroupSortBase,
                        GroupSorterCursor = groupedExecution.GroupSorterCursor,
                        TotalSorterCols = totalSorterCols,
                        TotalAggSlots = totalAggSlots,
                        TotalStoredNonAggSlots = totalStoredNonAggSlots,
                        HiddenWrappedArgSlots = hiddenWrappedArgSlots,
                        AggInfoList = aggInfoList,
                        GroupedStoredNonAggInfoList = groupedStoredNonAggInfoList,
                        HiddenWrappedAggs = hiddenWrappedAggs,
                        FilterSlotMap = filterSlotMap,
                        IndexProbeRowidOnly = joinState.IndexProbeRowidOnly,
                        IdxProbeCursor = joinState.IdxProbeCursor,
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
                    MatchedRegs = joinState.MatchedRegs,
                    HashJoinHtId = joinState.HashJoinHtId,
                    HashJoinMatchReg = joinState.HashJoinMatchReg,
                    HashJoinMatchTop = joinState.HashJoinMatchTop,
                    HashJoinNoMatchLabel = joinState.HashJoinNoMatchLabel,
                    IndexProbe = joinState.IndexProbe,
                    IdxProbeCursor = joinState.IdxProbeCursor,
                    HasOuterIndexPlan = outerIndexPlanA != null,
                    OuterIndexCursor = outerIndexCursorA,
                    OuterInValueCursor = outerInValueCursorA,
                    OuterInValueAdvanceLabel = outerInValueAdvanceLabelA,
                    OuterInValueLoopTop = outerInValueLoopTopA,
                    IsOuterKeyStreamingGroupBy = isOuterKeyStreamingGroupBy,
                    LateWhere = lateWhereA,
                    AggregateJoinColumnRegs = aggregateJoinColumnRegs,
                    UseJoinHashAgg = groupedExecution.UseJoinHashAgg,
                    NGroupBy = nGroupBy,
                    GroupKeyBase = groupedExecution.GroupKeyBase,
                    GroupArgBase = groupedExecution.GroupArgBase,
                    GroupAggStateId = groupedExecution.GroupAggStateId,
                    GroupAggSpec = groupedExecution.GroupAggSpec,
                    GroupSortBase = groupedExecution.GroupSortBase,
                    GroupSorterCursor = groupedExecution.GroupSorterCursor,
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
                    AggOutSorterCur = aggregateOutput.SorterCursor,
                    NAggOrderBy = aggregateOutput.OrderByCount,
                    AggOutSortBase = aggregateOutput.SortBase,
                    AggLimitReg = aggregateOutput.LimitReg,
                    AggOffsetReg = aggregateOutput.OffsetReg
                };

                EmitLegacyAggregateJoinLoopTail(aggregateJoinTail);
                EmitGroupedAggregateResults(aggregateJoinTail);
            }
            else
            {

                var noGrpHidRegs = InitializeNoGroupHiddenAggregateRegisters(hiddenWrappedAggs, ctx, b);

                var noGroupScan = CreateNoGroupAggregateScanContext(
                    sel,
                    schema,
                    ctx,
                    caseSensitiveLike,
                    cursorMap,
                    joinState.MatchedRegs);

                if (TryEmitFastNoGroupRowidJoinAggregate(
                        new FastNoGroupRowidJoinAggregateContext
                        {
                            Sel = sel,
                            Scan = noGroupScan,
                            ResultExprs = resultExprs,
                            ResultBase = resultBase,
                            NCols = nCols,
                            CursorMap = cursorMap,
                            MatchedRegs = joinState.MatchedRegs,
                            RowidProbeExpr = joinState.RowidProbeExpr,
                            IndexProbe = joinState.IndexProbe,
                            InnerTableInfo = joinState.InnerTableInfo,
                            AggInfoList = aggInfoList,
                            NonAggInfoList = nonAggInfoList,
                            HasAggregateOrderBy = aggregateOutput.HasOrderBy,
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
                        JoinOnConds = joinState.JoinOnConds,
                        RowidProbeExpr = joinState.RowidProbeExpr,
                        IndexProbe = joinState.IndexProbe,
                        MatchedRegs = joinState.MatchedRegs,
                        IdxProbeCursor = joinState.IdxProbeCursor,
                        IdxProbeKeyReg = joinState.IdxProbeKeyReg,
                        IdxProbeKeyCols = joinState.IdxProbeKeyCols,
                        InnerTableInfo = joinState.InnerTableInfo,
                        InnerIndexInfo = joinState.InnerIndexInfo,
                        TvfJoinInfo = tvfJoinInfo,
                        AggOutSorterCur = aggregateOutput.HasOrderBy ? aggregateOutput.SorterCursor : -1,
                        NAggOrderBy = aggregateOutput.OrderByCount,
                        AggOutSortBase = aggregateOutput.SortBase
                    },
                    ctx,
                    b,
                    ref cursorCount);
            }


            if (aggregateOutput.HasOrderBy)
            {
                EmitLegacyAggregateOrderedResultDrain(
                    aggregateOutput.SorterCursor,
                    nCols,
                    aggregateOutput.LimitReg,
                    aggregateOutput.OffsetReg,
                    ctx,
                    b);
            }

            EmitLegacyResultMetadata(resultExprs, nCols, -1, 0, b);
    }
}
