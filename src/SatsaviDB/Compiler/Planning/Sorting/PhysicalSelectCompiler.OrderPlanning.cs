using System.Collections.Generic;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalOrderPlanning
    {
        public IndexInfo? MatchingCompositeIndex { get; set; }
        public bool CanSkipSorter { get; set; }
        public bool ReverseIndexScan { get; set; }
        public List<WhereTerm>? SingleTableTerms { get; set; }
        public QueryPlan? SingleTablePlan { get; set; }
        public bool PlannedIndexProvidesOrder { get; set; }
    }

    private static PhysicalOrderPlanning PlanPhysicalOrderHandling(
        Select sel,
        SelectPlan selectPlan,
        QueryPlan? logicalExecutionAccessPath,
        DatabaseSchema schema,
        CompileContext ctx,
        bool hasOrderBy,
        bool hasWindowFuncs,
        bool caseSensitiveLike,
        List<(int cursor, int endLabel)> cursorMap)
    {
        var orderPlanning = new PhysicalOrderPlanning();

        TryFindSingleTableOrderIndex(sel, schema, ctx, hasOrderBy, hasWindowFuncs, cursorMap, orderPlanning);
        TrySkipSorterForRowidPreservingJoin(sel, schema, ctx, hasOrderBy, hasWindowFuncs, caseSensitiveLike, cursorMap, orderPlanning);
        TryUsePlannedSingleTableOrder(
            sel,
            selectPlan,
            logicalExecutionAccessPath,
            schema,
            ctx,
            hasOrderBy,
            caseSensitiveLike,
            cursorMap,
            orderPlanning);

        if (sel.WithTies && hasOrderBy)
        {
            orderPlanning.MatchingCompositeIndex = null;
            orderPlanning.CanSkipSorter = false;
            orderPlanning.PlannedIndexProvidesOrder = false;
        }

        return orderPlanning;
    }

    private static void TryFindSingleTableOrderIndex(
        Select sel,
        DatabaseSchema schema,
        CompileContext ctx,
        bool hasOrderBy,
        bool hasWindowFuncs,
        List<(int cursor, int endLabel)> cursorMap,
        PhysicalOrderPlanning orderPlanning)
    {
        if (!hasOrderBy || cursorMap.Count != 1 || ctx.Tables.Count < 1 ||
            (sel.GroupBy != null && sel.GroupBy.Count != 0))
        {
            return;
        }

        var (tAlias, tInfo, _) = ctx.Tables[0];

        List<string> orderByColumns = new();
        List<bool> orderByDesc = new();
        bool allColumnsSimple = true;

        foreach (var obItem in sel.OrderBy!)
        {
            if (obItem.Expr.Kind == ExprKind.Column && obItem.Expr.Name != null)
            {
                orderByColumns.Add(obItem.Expr.Name);
                orderByDesc.Add(obItem.Desc);
            }
            else
            {
                allColumnsSimple = false;
                break;
            }
        }

        if (allColumnsSimple && orderByColumns.Count == 1 &&
            IsForwardRowidOrderColumn(orderByColumns[0], tInfo) &&
            !orderByDesc[0] &&
            !sel.Distinct &&
            !hasWindowFuncs)
        {
            orderPlanning.CanSkipSorter = true;
        }

        if (!allColumnsSimple || orderByColumns.Count == 0 || orderPlanning.CanSkipSorter || sel.Where != null)
            return;

        foreach (var idx in schema.IndexesForTable(tInfo.Name))
        {
            if (idx.Columns.Count < orderByColumns.Count ||
                idx.Descending.Count < orderByColumns.Count ||
                !IsOrderIndexUsable(idx, sel.Where, tAlias ?? tInfo.Name))
            {
                continue;
            }

            bool matches = true;
            for (int i = 0; i < orderByColumns.Count; i++)
            {
                if (idx.Columns[i] != orderByColumns[i] ||
                    idx.Descending[i] != orderByDesc[i])
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                orderPlanning.MatchingCompositeIndex = idx;
                return;
            }
        }

        foreach (var idx in schema.IndexesForTable(tInfo.Name))
        {
            if (idx.Columns.Count < orderByColumns.Count ||
                idx.Descending.Count < orderByColumns.Count ||
                !IsOrderIndexUsable(idx, sel.Where, tAlias ?? tInfo.Name))
            {
                continue;
            }

            bool reverseMatches = true;
            for (int i = 0; i < orderByColumns.Count; i++)
            {
                if (idx.Columns[i] != orderByColumns[i] ||
                    idx.Descending[i] == orderByDesc[i])
                {
                    reverseMatches = false;
                    break;
                }
            }

            if (reverseMatches)
            {
                orderPlanning.MatchingCompositeIndex = idx;
                orderPlanning.ReverseIndexScan = true;
                return;
            }
        }
    }

    private static bool IsOrderIndexUsable(IndexInfo index, Expr? where, string alias)
        => !IndexUsability.HasExpressionColumns(index) &&
           IndexUsability.IsPartialPredicateImplied(index, where, alias);

    private static void TrySkipSorterForRowidPreservingJoin(
        Select sel,
        DatabaseSchema schema,
        CompileContext ctx,
        bool hasOrderBy,
        bool hasWindowFuncs,
        bool caseSensitiveLike,
        List<(int cursor, int endLabel)> cursorMap,
        PhysicalOrderPlanning orderPlanning)
    {
        if (!hasOrderBy ||
            orderPlanning.CanSkipSorter ||
            cursorMap.Count <= 1 ||
            ctx.Tables.Count < 1 ||
            (sel.GroupBy != null && sel.GroupBy.Count != 0) ||
            sel.Distinct ||
            hasWindowFuncs ||
            sel.OrderBy is not { Count: 1 } ||
            sel.OrderBy[0].Desc ||
            sel.OrderBy[0].Expr.Kind != ExprKind.Column ||
            sel.OrderBy[0].Expr.Name == null)
        {
            return;
        }

        var outerOrderExpr = sel.OrderBy[0].Expr;
        string outerOrderName = outerOrderExpr.Name!;
        var (outerOrderCursor, _, outerOrderColumn) = ctx.ResolveColumnFull(outerOrderExpr.TableName, outerOrderName);
        bool outerRowidOrder =
            outerOrderCursor == cursorMap[0].cursor &&
            outerOrderColumn != null &&
            IsIntegerPrimaryKey(outerOrderColumn);

        bool joinsEmitAtMostOneRow = outerRowidOrder;
        for (int i = 1; joinsEmitAtMostOneRow && i < cursorMap.Count && i < sel.From.Count; i++)
        {
            var fi = sel.From[i];
            if ((fi.Join & JoinType.Full) != 0)
            {
                joinsEmitAtMostOneRow = false;
                break;
            }

            TableInfo? innerTi = null;
            int innerCur = cursorMap[i].cursor;
            foreach (var (_, t, c) in ctx.Tables)
            {
                if (c == innerCur)
                {
                    innerTi = t;
                    break;
                }
            }

            var joinCond = BuildJoinCondExpr(fi);
            joinsEmitAtMostOneRow = TryGetRowidJoinProbe(joinCond, innerCur, innerTi, ctx) != null;
        }

        if (joinsEmitAtMostOneRow && OuterScanFollowsRowidOrder(sel, schema, ctx, caseSensitiveLike, cursorMap[0].cursor))
            orderPlanning.CanSkipSorter = true;
    }

    private static bool OuterScanFollowsRowidOrder(
        Select sel,
        DatabaseSchema schema,
        CompileContext ctx,
        bool caseSensitiveLike,
        int outerCursor)
    {
        var outerTable = FindTableForCursor(ctx, outerCursor);
        if (outerTable == null || outerTable.IsFts5 || outerTable.IsRTree || outerTable.IsFts5Vocab || outerTable.IsView)
            return false;

        if (sel.Where == null)
            return true;

        SplitWhereForCursor(sel.Where, outerCursor, ctx, out var outerWhere, out _);
        return !TryPlanOuterIndexScan(outerWhere, ctx, schema, caseSensitiveLike, outerCursor, out _);
    }

    private static void TryUsePlannedSingleTableOrder(
        Select sel,
        SelectPlan selectPlan,
        QueryPlan? logicalExecutionAccessPath,
        DatabaseSchema schema,
        CompileContext ctx,
        bool hasOrderBy,
        bool caseSensitiveLike,
        List<(int cursor, int endLabel)> cursorMap,
        PhysicalOrderPlanning orderPlanning)
    {
        if (!hasOrderBy || cursorMap.Count != 1 || ctx.Tables.Count < 1 ||
            (sel.GroupBy != null && sel.GroupBy.Count != 0))
        {
            return;
        }

        var (tAlias, tInfo, _) = ctx.Tables[0];
        orderPlanning.SingleTableTerms = CollectWhereTerms(sel.Where);
        if (orderPlanning.SingleTableTerms.Count == 0 && sel.Where != null)
        {
            var orInTerm = TryExtractOrAsInList(sel.Where);
            if (orInTerm != null)
                orderPlanning.SingleTableTerms.Add(orInTerm.Value);
        }

        orderPlanning.SingleTablePlan = logicalExecutionAccessPath
            ?? selectPlan.SingleTableAccessPath
            ?? SelectQueryPlan(orderPlanning.SingleTableTerms, tAlias ?? tInfo.Name, tInfo, schema, caseSensitiveLike);

        if (orderPlanning.CanSkipSorter &&
            orderPlanning.SingleTablePlan.Type != QueryPlan.PlanType.FullScan &&
            orderPlanning.SingleTablePlan.Type != QueryPlan.PlanType.RowidEquality &&
            orderPlanning.SingleTablePlan.Type != QueryPlan.PlanType.RowidRange)
        {
            orderPlanning.CanSkipSorter = false;
        }

        if (orderPlanning.SingleTablePlan.Type != QueryPlan.PlanType.IndexEquality &&
            orderPlanning.SingleTablePlan.Type != QueryPlan.PlanType.IndexRange &&
            orderPlanning.SingleTablePlan.Type != QueryPlan.PlanType.IndexIsNull &&
            orderPlanning.SingleTablePlan.Type != QueryPlan.PlanType.IndexMultiPoint)
        {
            return;
        }

        var plannedIndex = schema.FindIndex(orderPlanning.SingleTablePlan.IndexName!);
        if (plannedIndex == null)
            return;

        if (orderPlanning.SingleTablePlan.Type == QueryPlan.PlanType.IndexMultiPoint)
        {
            orderPlanning.PlannedIndexProvidesOrder = TryOrderLiteralInValuesForIndexOrder(
                plannedIndex,
                tInfo,
                sel.OrderBy,
                orderPlanning.SingleTablePlan.InValues,
                sel.WithTies,
                sel.Distinct,
                out _);
            return;
        }

        orderPlanning.PlannedIndexProvidesOrder = TryUseIndexForSingleColumnOrder(
            plannedIndex,
            sel.OrderBy,
            sel.WithTies,
            sel.Distinct,
            out _);

        if (!orderPlanning.PlannedIndexProvidesOrder)
        {
            orderPlanning.PlannedIndexProvidesOrder = TryUseIndexForEqualityPrefixOrder(
                plannedIndex,
                orderPlanning.SingleTablePlan,
                sel.OrderBy,
                sel.WithTies,
                sel.Distinct,
                out _);
        }
    }
}
