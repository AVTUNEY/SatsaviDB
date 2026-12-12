namespace SatsaviDB.Compiler;

internal readonly record struct IndexScanBounds(WhereTerm? First, bool IncludesFirst, WhereTerm? Last, bool IncludesLast)
{
    internal static bool StartsWithNulls(QueryPlan plan, IndexInfo? index)
        => plan.IndexPrefixTerms is not { Count: > 0 } && !RangeColumnDescends(plan, index);

    private static bool RangeColumnDescends(QueryPlan plan, IndexInfo? index)
    {
        int rangeColumn = plan.IndexPrefixTerms?.Count ?? 0;
        return index != null && rangeColumn < index.Descending.Count && index.Descending[rangeColumn];
    }

    internal static IndexScanBounds Of(QueryPlan plan, IndexInfo? index)
    {
        return RangeColumnDescends(plan, index)
            ? new IndexScanBounds(plan.UpperBound, plan.UpperOp == "<=", plan.LowerBound, plan.LowerOp == ">=")
            : new IndexScanBounds(plan.LowerBound, plan.LowerOp == ">=", plan.UpperBound, plan.UpperOp == "<=");
    }
}
