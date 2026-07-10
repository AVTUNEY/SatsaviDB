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
            bool allGroupKeysProjected = aggregateShape.AllGroupKeysProjected;
            bool hasHiddenHavingAggs = aggregateShape.HasHiddenHavingAggs;
            var filterSlotMap = aggregateShape.FilterSlotMap;
            int totalDataCols = aggregateShape.TotalDataCols;
            int totalSorterCols = aggregateShape.TotalSorterCols;

            var joinOnCondsA = new Expr?[cursorMap.Count];
            var matchedRegsA = new int[cursorMap.Count];
            for (int i = 0; i < cursorMap.Count; i++) matchedRegsA[i] = -1;
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                var fi = sel.From[i];
                joinOnCondsA[i] = BuildJoinCondExpr(fi);
                if ((fi.Join & (JoinType.Left | JoinType.Full)) != 0)
                    matchedRegsA[i] = ctx.AllocTemp();
            }

            var rowidProbeExprA = new Expr?[cursorMap.Count];
            var indexProbeA = new IndexJoinProbe?[cursorMap.Count];
            var physicalJoinStrategiesA = selectPlan.JoinStrategies;
            var indexProbeRowidOnlyA = new bool[cursorMap.Count];
            var idxProbeCursorA = new int[cursorMap.Count];
            var idxProbeKeyRegA = new int[cursorMap.Count];
            var idxProbeKeyColsA = new int[cursorMap.Count];
            var innerIndexInfoA = new IndexInfo?[cursorMap.Count];
            var innerTableInfoA = new TableInfo?[cursorMap.Count];
            var innerIndexCoversJoinBodyA = new bool[cursorMap.Count];
            for (int i = 0; i < cursorMap.Count; i++) { idxProbeCursorA[i] = -1; idxProbeKeyRegA[i] = -1; idxProbeKeyColsA[i] = 1; }
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
                if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;
                TableInfo? innerTiA = null;
                int innerCurA = cursorMap[i].cursor;
                foreach (var (_, t, c) in ctx.Tables) if (c == innerCurA) { innerTiA = t; break; }
                innerTableInfoA[i] = innerTiA;

                var plannedJoinKindA = i < physicalJoinStrategiesA.Count
                    ? physicalJoinStrategiesA[i]
                    : PhysicalPlanKind.NestedLoopJoin;

                if (matchedRegsA[i] < 0 && plannedJoinKindA == PhysicalPlanKind.RowidLookupJoin)
                    rowidProbeExprA[i] = TryGetRowidJoinProbe(joinOnCondsA[i], innerCurA, innerTiA, ctx);

                if (rowidProbeExprA[i] == null && plannedJoinKindA == PhysicalPlanKind.IndexedJoin)
                {
                    indexProbeA[i] = TryGetIndexJoinProbe(joinOnCondsA[i], innerCurA, innerTiA, ctx, schema);
                    if (indexProbeA[i] != null &&
                        IndexProbeRefsPriorIndexProbe(indexProbeA[i]!.Value, i, cursorMap, indexProbeA, ctx))
                    {
                        indexProbeA[i] = null;
                    }
                    if (indexProbeA[i] != null && innerTiA != null)
                    {
                        innerIndexInfoA[i] = schema.FindIndex(indexProbeA[i]!.Value.IndexName);
                        innerTableInfoA[i] = innerTiA;
                    }
                }
            }

            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (indexProbeA[i] == null || indexProbeA[i]!.Value.Residual != null)
                    continue;
                if (InnerCursorRefsRequireOnlyRowid(sel, resultExprs, aggInfoList, nonAggInfoList,
                        cursorMap[i].cursor, ctx))
                    indexProbeRowidOnlyA[i] = true;
            }

            var hashJoinKeyA = new (Expr InnerKey, Expr OuterKey)?[cursorMap.Count];
            var hashJoinHtIdA = new int[cursorMap.Count];
            var hashJoinMatchTopA = new int[cursorMap.Count];
            var hashJoinMatchRegA = new int[cursorMap.Count];
            var hashJoinNoMatchLabelA = new int[cursorMap.Count];
            int nextHtIdA = 100;
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (i >= physicalJoinStrategiesA.Count || physicalJoinStrategiesA[i] != PhysicalPlanKind.HashJoin) continue;
                if (rowidProbeExprA[i] != null || indexProbeA[i] != null) continue;
                if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
                if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;
                var hk = TryGetHashJoinKey(joinOnCondsA[i], cursorMap[i].cursor, ctx);
                if (hk != null && !ExprRefsPriorIndexProbe(hk.Value.OuterKey, i, cursorMap, indexProbeA, ctx))
                {
                    hashJoinKeyA[i] = hk;
                    hashJoinHtIdA[i] = nextHtIdA++;
                }
            }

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

            bool canUseHashGroupByFastPath =
                hasGroupBy &&
                cursorMap.Count == 1 &&
                !isStreamingGroupBy &&
                hiddenWrappedAggs.Count == 0 &&
                wrappedAggColSet.Count == 0 &&
                filterSlotMap.Count == 0 &&
                !sel.Distinct &&
                groupedStoredNonAggInfoList.Count == 0 &&
                allGroupKeysProjected &&
                !hasHiddenHavingAggs;

            bool canUseHashGroupByJoinFastPath =
                hasGroupBy &&
                cursorMap.Count > 1 &&
                !isStreamingGroupBy &&
                !isOuterKeyStreamingGroupBy &&
                hiddenWrappedAggs.Count == 0 &&
                wrappedAggColSet.Count == 0 &&
                filterSlotMap.Count == 0 &&
                !sel.Distinct &&
                groupedStoredNonAggInfoList.Count == 0 &&
                allGroupKeysProjected &&
                !hasHiddenHavingAggs &&
                !sel.From.Any(fi => (fi.Join & JoinType.Full) != 0);

            if (isStreamingGroupBy && orderByMatchesGroupBy)
            {
                hasAggOrderBy = false;
                nAggOrderBy = 0;
            }

            if (hasAggOrderBy)
            {
                aggOutSorterCur = cursorCount++;
                b.AllocCursor(aggOutSorterCur + 1);
                var descFlagsOut = new int[nAggOrderBy];
                for (int k = 0; k < nAggOrderBy; k++)
                    descFlagsOut[k] = sel.OrderBy![k].Desc ? 1 : 0;

                b.AddOp4(Opcode.SorterOpen, aggOutSorterCur, nAggOrderBy, 0,
                         new P4Union { Ai = descFlagsOut }, P4Type.IntArray);
                if (sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 } && sel.Offset == null && !sel.WithTies)
                {
                    var sortMeta = new SortMetadata
                    {
                        SorterCursor = aggOutSorterCur,
                        UseExternalSort = true,
                        Limit = (int)sel.Limit.IntVal,
                        SortColumnCount = nAggOrderBy,
                        SortDescending = descFlagsOut.Length > 0 && descFlagsOut[0] == 1
                    };
                    b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
                    b.Vdbe.SortMetadata[aggOutSorterCur] = sortMeta;
                }
                aggOutSortBase = ctx.AllocTemp(nAggOrderBy + nCols);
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
            else if (canUseHashGroupByFastPath)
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
                bool useJoinHashAgg = canUseHashGroupByJoinFastPath;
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

                if (cursorMap.Count == 2 &&
                    noGroupScan.OuterRowidPlan != null &&
                    matchedRegsA.All(r => r < 0) &&
                    rowidProbeExprA[1] != null &&
                    indexProbeA[1] == null &&
                    !hasAggOrderBy &&
                    hiddenWrappedAggs.Count == 0 &&
                    TryGetFastRowidJoinSumColumns(
                        resultExprs,
                        rowidProbeExprA[1],
                        cursorMap[0].cursor,
                        noGroupScan.OuterTableInfo,
                        cursorMap[1].cursor,
                        noGroupScan.LateWhere,
                        sel.Having,
                        aggInfoList,
                        nonAggInfoList.Count,
                        ctx,
                        out int fastJoinColumn,
                        out int fastSumColumn) &&
                    InnerCursorUnusedAfterPlanning(noGroupScan.LateWhere, sel.GroupBy, sel.Having, sel.OrderBy,
                        resultExprs, aggInfoList, nonAggInfoList, cursorMap[1].cursor, ctx))
                {
                    int lowerReg = -1;
                    int lowerStrict = 0;
                    int upperReg = -1;
                    int upperMode = 0;

                    if (noGroupScan.OuterRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
                    {
                        ExprCompiler.Compile(noGroupScan.OuterRowidPlan.EqualityTerm!.Value.ValueExpr, noGroupScan.OuterRowidKeyReg, ctx);
                        lowerReg = noGroupScan.OuterRowidKeyReg;
                        upperReg = noGroupScan.OuterRowidKeyReg;
                        upperMode = 2;
                    }
                    else
                    {
                        if (noGroupScan.OuterRowidPlan.LowerBound != null)
                        {
                            ExprCompiler.Compile(noGroupScan.OuterRowidPlan.LowerBound.Value.ValueExpr, noGroupScan.OuterRowidKeyReg, ctx);
                            lowerReg = noGroupScan.OuterRowidKeyReg;
                            lowerStrict = noGroupScan.OuterRowidPlan.LowerOp == ">" ? 1 : 0;
                        }

                        if (noGroupScan.OuterRowidPlan.UpperBound != null)
                        {
                            ExprCompiler.Compile(noGroupScan.OuterRowidPlan.UpperBound.Value.ValueExpr, noGroupScan.OuterRowidUpperReg, ctx);
                            upperReg = noGroupScan.OuterRowidUpperReg;
                            upperMode = noGroupScan.OuterRowidPlan.UpperOp == "<=" ? 2 : 1;
                        }
                    }

                    int useSmallInnerRowidSet = ShouldUseRowidPayloadCache(innerTableInfoA[1]) ? 1 : 0;
                    b.AddOp4(Opcode.RowidJoinSum, cursorMap[0].cursor, cursorMap[1].cursor, resultBase,
                        new P4Union { Ai = new[] { fastJoinColumn, fastSumColumn, lowerReg, lowerStrict, upperReg, upperMode, useSmallInnerRowidSet } },
                        P4Type.IntArray);
                    b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                    EmitLegacyResultMetadata(resultExprs, nCols, -1, 0, b);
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
