using System.Collections.Generic;
using System.Linq;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static bool EmitPhysicalGroupedAggregateSelect(
        Select sel,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> tvfJoinInfo,
        List<ResultColumn> resultExprs,
        int nCols,
        int resultBase,
        int nGroupBy,
        PhysicalAggregateShape aggregateShape,
        PhysicalAggregateJoinState joinState,
        PhysicalAggregateStreamingPlan streamingPlan,
        PhysicalAggregateExecutionModes executionModes,
        PhysicalAggregateOutputState aggregateOutput,
        ref int cursorCount)
    {
        var groupedExecution = SetupGroupedAggregateExecutionState(
            executionModes.CanUseHashGroupByJoinFastPath,
            streamingPlan.IsOuterKeyStreamingGroupBy,
            nGroupBy,
            aggregateShape.TotalSorterCols,
            resultExprs,
            aggregateShape.AggInfoList,
            aggregateShape.GroupKeyResultColumns,
            ctx,
            b,
            ref cursorCount);

        var grpLoopTops = new List<int>();
        Expr? earlyWhere = null;
        Expr? lateWhere = sel.Where;
        if (sel.Where != null && cursorMap.Count > 1)
            SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out earlyWhere, out lateWhere);

        var outerAccess = PlanGroupedAggregateOuterAccess(
            sel,
            schema,
            ctx,
            b,
            caseSensitiveLike,
            cursorMap,
            joinState.MatchedRegs.All(r => r < 0),
            earlyWhere,
            lateWhere,
            joinState.JoinOnConds,
            resultExprs,
            ref cursorCount);
        earlyWhere = outerAccess.EarlyWhere;
        lateWhere = outerAccess.LateWhere;
        Dictionary<(int Cursor, int Column), int>? outerCoveredColumnRegs = null;

        if (TryEmitFastRowidJoinGroupedAggregate(
                sel,
                ctx,
                b,
                cursorMap,
                resultExprs,
                resultBase,
                nCols,
                outerAccess.RowidPlan,
                outerAccess.RowidKeyReg,
                outerAccess.RowidUpperReg,
                joinState.MatchedRegs.All(r => r < 0),
                joinState.RowidProbeExpr,
                joinState.IndexProbe,
                aggregateOutput.HasOrderBy,
                outerAccess.TableInfo,
                joinState.InnerTableInfo,
                lateWhere,
                aggregateShape.AggInfoList,
                aggregateShape.NonAggInfoList.Count,
                ref cursorCount))
        {
            return true;
        }

        MarkGroupedAggregateInnerIndexCoverage(
            sel,
            ctx,
            cursorMap,
            lateWhere,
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
            outerCoveredColumnRegs = EmitGroupedAggregateJoinStartup(
                new GroupedAggregateJoinStartupContext
                {
                    Sel = sel,
                    Builder = b,
                    CompileCtx = ctx,
                    CursorMap = cursorMap,
                    OuterAccess = outerAccess,
                    LoopTops = grpLoopTops,
                    SkipLabel = grpSkipLabel,
                    EarlyWhere = earlyWhere,
                    IsOuterKeyStreamingGroupBy = streamingPlan.IsOuterKeyStreamingGroupBy,
                    ResultBase = resultBase,
                    AggInfoList = aggregateShape.AggInfoList,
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
                    LateWhere = lateWhere,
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
                    AggInfoList = aggregateShape.AggInfoList,
                    NonAggInfoList = aggregateShape.NonAggInfoList,
                    ColumnRegs = outerCoveredColumnRegs
                });

        EmitGroupedAggregateRow(
            new GroupedAggregateRowEmissionContext
            {
                Sel = sel,
                Builder = b,
                CompileCtx = ctx,
                ResultExprs = resultExprs,
                CursorMap = cursorMap,
                IsOuterKeyStreamingGroupBy = streamingPlan.IsOuterKeyStreamingGroupBy,
                UseJoinHashAgg = groupedExecution.UseJoinHashAgg,
                ResultBase = resultBase,
                NGroupBy = nGroupBy,
                GroupKeyBase = groupedExecution.GroupKeyBase,
                GroupArgBase = groupedExecution.GroupArgBase,
                GroupAggStateId = groupedExecution.GroupAggStateId,
                GroupAggSpec = groupedExecution.GroupAggSpec,
                GroupSortBase = groupedExecution.GroupSortBase,
                GroupSorterCursor = groupedExecution.GroupSorterCursor,
                TotalSorterCols = aggregateShape.TotalSorterCols,
                TotalAggSlots = aggregateShape.TotalAggSlots,
                TotalStoredNonAggSlots = aggregateShape.TotalStoredNonAggSlots,
                HiddenWrappedArgSlots = aggregateShape.HiddenWrappedArgSlots,
                AggInfoList = aggregateShape.AggInfoList,
                GroupedStoredNonAggInfoList = aggregateShape.GroupedStoredNonAggInfoList,
                HiddenWrappedAggs = aggregateShape.HiddenWrappedAggs,
                FilterSlotMap = aggregateShape.FilterSlotMap,
                IndexProbeRowidOnly = joinState.IndexProbeRowidOnly,
                IdxProbeCursor = joinState.IdxProbeCursor,
                ColumnRegs = aggregateJoinColumnRegs
            });
        b.ResolveLabel(grpSkipLabel);

        var aggregateJoinTail = new PhysicalAggregateJoinTailContext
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
            HasOuterIndexPlan = outerAccess.IndexPlan != null,
            OuterIndexCursor = outerAccess.IndexCursor,
            OuterInValueCursor = outerAccess.InValueCursor,
            OuterInValueAdvanceLabel = outerAccess.InValueAdvanceLabel,
            OuterInValueLoopTop = outerAccess.InValueLoopTop,
            IsOuterKeyStreamingGroupBy = streamingPlan.IsOuterKeyStreamingGroupBy,
            LateWhere = lateWhere,
            AggregateJoinColumnRegs = aggregateJoinColumnRegs,
            UseJoinHashAgg = groupedExecution.UseJoinHashAgg,
            NGroupBy = nGroupBy,
            GroupKeyBase = groupedExecution.GroupKeyBase,
            GroupArgBase = groupedExecution.GroupArgBase,
            GroupAggStateId = groupedExecution.GroupAggStateId,
            GroupAggSpec = groupedExecution.GroupAggSpec,
            GroupSortBase = groupedExecution.GroupSortBase,
            GroupSorterCursor = groupedExecution.GroupSorterCursor,
            TotalSorterCols = aggregateShape.TotalSorterCols,
            TotalDataCols = aggregateShape.TotalDataCols,
            TotalAggSlots = aggregateShape.TotalAggSlots,
            TotalStoredNonAggSlots = aggregateShape.TotalStoredNonAggSlots,
            HiddenWrappedArgSlots = aggregateShape.HiddenWrappedArgSlots,
            AggInfoList = aggregateShape.AggInfoList,
            NonAggInfoList = aggregateShape.NonAggInfoList,
            GroupedStoredNonAggInfoList = aggregateShape.GroupedStoredNonAggInfoList,
            GroupKeyResultColumns = aggregateShape.GroupKeyResultColumns,
            GroupedNonAggGroupKeyMap = aggregateShape.GroupedNonAggGroupKeyMap,
            HiddenWrappedAggKeyMap = aggregateShape.HiddenWrappedAggKeyMap,
            WrappedAggColSet = aggregateShape.WrappedAggColSet,
            HiddenWrappedAggs = aggregateShape.HiddenWrappedAggs,
            FilterSlotMap = aggregateShape.FilterSlotMap,
            ResultBase = resultBase,
            NCols = nCols,
            AggOutSorterCur = aggregateOutput.SorterCursor,
            NAggOrderBy = aggregateOutput.OrderByCount,
            AggOutSortBase = aggregateOutput.SortBase,
            AggLimitReg = aggregateOutput.LimitReg,
            AggOffsetReg = aggregateOutput.OffsetReg
        };

        EmitPhysicalAggregateJoinLoopTail(aggregateJoinTail);
        EmitGroupedAggregateResults(aggregateJoinTail);
        return false;
    }
}
