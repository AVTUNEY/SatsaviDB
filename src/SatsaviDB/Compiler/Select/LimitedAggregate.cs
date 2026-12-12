namespace SatsaviDB.Compiler;

internal static class LimitedAggregate
{
    public static Select Separate(Select select)
    {
        if (select.Limit == null || select.WithTies || select.Prior != null || select.GroupBy is { Count: > 0 } ||
            !ReturnsOneAggregateRow(select))
            return select;

        var limited = new Select
        {
            OriginalSql = select.OriginalSql,
            VariableCount = select.VariableCount,
            HasSchemaQualifiedColumns = select.HasSchemaQualifiedColumns,
            HasCtes = select.HasCtes,
            Limit = select.Limit,
            Offset = select.Offset,
        };
        Select aggregate = select.ShallowCopy();
        aggregate.Limit = null;
        aggregate.Offset = null;
        if (KeepsTheRow(limited))
            return aggregate;

        limited.Ctes = aggregate.Ctes;
        aggregate.Ctes = null;
        limited.Columns.Add(new ResultColumn { IsStar = true });
        limited.From.Add(new FromItem { SubSelect = aggregate });
        return limited;
    }

    private static bool KeepsTheRow(Select limited)
        => limited.Limit is { Kind: ExprKind.Lit_Int, IntVal: not 0 } &&
           limited.Offset is null or { Kind: ExprKind.Lit_Int, IntVal: <= 0 };

    private static bool ReturnsOneAggregateRow(Select select)
        => SqlCompilerUtilities.ContainsAggCall(select.Having) ||
           select.Columns.Exists(static column => SqlCompilerUtilities.ContainsAggCall(column.Expression));
}
