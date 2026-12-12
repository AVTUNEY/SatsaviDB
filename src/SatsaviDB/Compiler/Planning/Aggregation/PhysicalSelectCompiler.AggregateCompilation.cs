using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static void CompilePhysicalAggregateSelect(
        Select sel,
        SelectPlan selectPlan,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        Dictionary<int, (TableInfo ti, string? alias)> rTreeCursors,
        Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> tvfJoinInfo,
        List<ResultColumn> resultExprs,
        int nCols,
        ref int cursorCount)
    {
            bool requestedAggOrderBy = sel.OrderBy != null && sel.OrderBy.Count > 0;
            bool orderByMatchesGroupBy = !sel.WithTies && AggregateOrderByMatchesGroupBy(sel.GroupBy, sel.OrderBy);

            bool hasGroupBy = sel.GroupBy != null && sel.GroupBy.Count > 0;
            int nGroupBy = hasGroupBy ? sel.GroupBy!.Count : 0;

            var aggregateShape = AnalyzePhysicalAggregateShape(sel, resultExprs, nCols, hasGroupBy, nGroupBy, ctx);
            var aggInfoList = aggregateShape.AggInfoList;
            var nonAggInfoList = aggregateShape.NonAggInfoList;
            var hiddenWrappedAggs = aggregateShape.HiddenWrappedAggs;
            var wrappedAggColSet = aggregateShape.WrappedAggColSet;
            var groupKeyResultColumns = aggregateShape.GroupKeyResultColumns;
            var filterSlotMap = aggregateShape.FilterSlotMap;

            var joinState = AnalyzePhysicalAggregateJoinState(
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
            var streamingPlan = AnalyzePhysicalAggregateStreamingPlan(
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
            var executionModes = AnalyzePhysicalAggregateExecutionModes(
                sel,
                cursorMap,
                aggregateShape,
                hasGroupBy,
                streamingPlan.IsStreamingGroupBy,
                streamingPlan.IsOuterKeyStreamingGroupBy);
            if (hasGroupBy && GroupKeyCollations(sel.GroupBy!, ctx) != null)
            {
                streamingPlan = new PhysicalAggregateStreamingPlan();
                executionModes = new PhysicalAggregateExecutionModes();
            }

            int resultWorkspaceColumns = nCols +
                (executionModes.CanUseHashGroupByFastPath ? hiddenWrappedAggs.Count : 0);
            int resultBase = ctx.AllocTemp(resultWorkspaceColumns);
            for (int i = 0; i < resultWorkspaceColumns; i++)
                b.AddOp2(Opcode.Null, 0, resultBase + i);

            var aggregateOutput = SetupPhysicalAggregateOutputState(
                sel,
                nCols,
                streamingPlan.IsStreamingGroupBy,
                orderByMatchesGroupBy,
                ctx,
                b,
                ref cursorCount);

            if (streamingPlan.IsStreamingGroupBy)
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
                    streamingPlan.StreamingGroupByIndex,
                    streamingPlan.StreamingGroupByIndexPlan,
                    streamingPlan.StreamingGroupByKeyOffset,
                    streamingPlan.IsRowidStreamingGroupBy,
                    streamingPlan.IsCoveringGroupBy,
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
                    hiddenWrappedAggs,
                    aggregateOutput.SorterCursor,
                    aggregateOutput.OrderByCount,
                    aggregateOutput.SortBase,
                    aggregateOutput.LimitReg,
                    aggregateOutput.OffsetReg,
                    ref cursorCount);
            }
            else if (hasGroupBy)
            {
                if (EmitPhysicalGroupedAggregateSelect(
                        sel,
                        schema,
                        caseSensitiveLike,
                        ctx,
                        b,
                        cursorMap,
                        tvfJoinInfo,
                        resultExprs,
                        nCols,
                        resultBase,
                        nGroupBy,
                        aggregateShape,
                        joinState,
                        streamingPlan,
                        executionModes,
                        aggregateOutput,
                        ref cursorCount))
                    return;
            }
            else
            {
                if (EmitPhysicalNoGroupAggregateSelect(
                        sel,
                        schema,
                        caseSensitiveLike,
                        ctx,
                        b,
                        cursorMap,
                        tvfJoinInfo,
                        resultExprs,
                        nCols,
                        resultBase,
                        aggregateShape,
                        joinState,
                        aggregateOutput,
                        ref cursorCount))
                    return;
            }


            if (aggregateOutput.HasOrderBy)
            {
                EmitPhysicalAggregateOrderedResultDrain(
                    aggregateOutput.SorterCursor,
                    nCols,
                    aggregateOutput.LimitReg,
                    aggregateOutput.OffsetReg,
                    ctx,
                    b);
            }

            EmitPhysicalResultMetadata(resultExprs, nCols, -1, 0, b);
    }
}
