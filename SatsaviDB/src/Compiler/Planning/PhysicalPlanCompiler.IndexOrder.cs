using System;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool CanUseReverseRowidRangeOrder(
        Select select,
        TableInfo table,
        QueryPlan accessPath)
    {
        if (accessPath.Type != QueryPlan.PlanType.RowidRange ||
            select.OrderBy is not { Count: 1 } ||
            !select.OrderBy[0].Desc ||
            select.WithTies)
        {
            return false;
        }

        var orderExpr = select.OrderBy[0].Expr;
        if (orderExpr.Kind != ExprKind.Column || orderExpr.Name == null)
            return false;

        var orderColumn = table.FindColumn(orderExpr.Name);
        return orderColumn != null && QueryPlanningHelpers.IsIntegerPrimaryKey(orderColumn);
    }

    private static bool CanUseReverseIndexRangeOrder(
        Select select,
        TableInfo table,
        IndexInfo index,
        QueryPlan accessPath)
    {
        if (accessPath.Type != QueryPlan.PlanType.IndexRange ||
            accessPath.IndexPrefixTerms is { Count: > 0 } ||
            select.OrderBy is not { Count: 1 } ||
            !select.OrderBy[0].Desc ||
            select.WithTies)
        {
            return false;
        }

        var orderExpr = select.OrderBy[0].Expr;
        if (orderExpr.Kind != ExprKind.Column || orderExpr.Name == null)
            return false;

        var orderColumn = table.FindColumn(orderExpr.Name);
        if (orderColumn == null)
            return false;

        if (accessPath.LowerBound != null &&
            !string.Equals(accessPath.LowerBound.Value.ColName, orderColumn.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (accessPath.UpperBound != null &&
            !string.Equals(accessPath.UpperBound.Value.ColName, orderColumn.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int indexColumn = CoveringIndexAnalyzer.FindIndexColumn(index, orderColumn.Name);
        if (indexColumn != 0)
            return false;

        return index.Descending.Count <= indexColumn || !index.Descending[indexColumn];
    }

    private static bool CanUseReverseIndexEqualityPrefixOrder(
        Select select,
        IndexInfo index,
        QueryPlan accessPath)
    {
        return PhysicalSelectCompiler.TryUseIndexForEqualityPrefixOrder(
                index,
                accessPath,
                select.OrderBy,
                select.WithTies,
                select.Distinct,
                out bool reverseScan) &&
            reverseScan;
    }

    private static bool CanStreamIndexMultiPointInOrder(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        DatabaseSchema schema)
    {
        return accessPath.IndexName != null &&
            schema.FindIndex(accessPath.IndexName) is { } index &&
            PhysicalSelectCompiler.TryOrderLiteralInValuesForIndexOrder(
                index,
                table,
                select.OrderBy,
                accessPath.InValues,
                select.WithTies,
                select.Distinct,
                out _);
    }
}
