using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class SelectNormalizer
{
    public static Select NormalizeForCompilation(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike)
    {
        AggregateShapes.CheckGroupOrdinals(select);
        ResolveOrdinalsOverStar(select, schema);
        WindowSourceIsolation.Apply(select, schema);
        AggregateSourceIsolation.Apply(select, schema);
        PhysicalSelectCompiler.SplitWindowSpecs(select, schema);
        select = QueryOptimizer.Optimize(select, caseSensitiveLike, schema);
        AggregateShapes.Simplify(select, schema);
        PhysicalJoinReorderRules.Apply(select, schema);
        ComparisonLiteralAffinity.Apply(select, schema);
        return select;
    }

    public static void ResolveOrdinalsOverStar(Select select, DatabaseSchema schema)
    {
        if (select.OrderBy == null || select.Prior != null || !HasOrdinal(select.OrderBy))
            return;
        if (!PhysicalSelectCompiler.HasStarColumn(select.Columns))
        {
            CheckOrdinals(select.OrderBy, select.Columns.Count);
            return;
        }

        var outputs = new List<Expr>();
        foreach (var column in select.Columns)
        {
            bool isStar = column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star;
            if (!isStar)
            {
                if (column.Expression == null)
                    return;
                outputs.Add(column.Expression);
                continue;
            }

            string? qualifier = column.TableStar ?? column.Expression?.TableName;
            bool matched = false;
            foreach (var item in select.From)
            {
                string? sourceName = item.Alias ?? item.TableName ?? item.FuncName;
                if (qualifier != null && !SqlIdentifier.Equals(sourceName, qualifier))
                    continue;
                var names = DerivedTableColumns.SourceColumns(item, schema, select.Ctes);
                if (names == null || sourceName == null)
                    return;
                foreach (var name in names)
                    outputs.Add(new Expr { Kind = ExprKind.Column, TableName = sourceName, Name = name });
                matched = true;
            }
            if (!matched)
                return;
        }

        CheckOrdinals(select.OrderBy, outputs.Count);
        foreach (var item in select.OrderBy)
        {
            if (item.Expr.Kind == ExprKind.Lit_Int)
                item.Expr = outputs[(int)item.Expr.IntVal - 1];
        }

        NullsOrdering.Expand(select);
    }

    private static void CheckOrdinals(List<OrderByItem> orderBy, int columnCount)
    {
        for (int i = 0; i < orderBy.Count; i++)
        {
            if (orderBy[i].Expr.Kind == ExprKind.Lit_Int && (orderBy[i].Expr.IntVal < 1 || orderBy[i].Expr.IntVal > columnCount))
                throw new SatsaviException(
                    $"{CompoundOrdering.Ordinal(i + 1)} ORDER BY term out of range - should be between 1 and {columnCount}");
        }
    }

    private static bool HasOrdinal(List<OrderByItem> orderBy)
    {
        foreach (var item in orderBy)
            if (item.Expr.Kind == ExprKind.Lit_Int)
                return true;
        return false;
    }

}
