using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class AggregateShapes
{
    public static void Simplify(Select select, DatabaseSchema schema)
    {
        RemoveRepeatedGroupKeys(select);
        CompileContext? scope = null;
        foreach (ResultColumn column in select.Columns)
        {
            if (column.Expression != null && !SqlCompilerUtilities.IsAggCall(column.Expression))
                FoldFilters(column.Expression, select, schema, ref scope);
        }

        FoldFilters(select.Having, select, schema, ref scope);
        foreach (OrderByItem item in select.OrderBy ?? [])
            FoldFilters(item.Expr, select, schema, ref scope);
    }

    public static void CheckGroupOrdinals(Select select)
    {
        if (select.GroupBy == null || PhysicalSelectCompiler.HasStarColumn(select.Columns))
            return;
        for (int i = 0; i < select.GroupBy.Count; i++)
        {
            if (select.GroupBy[i] is { Kind: ExprKind.Lit_Int, IntVal: var ordinal } && (ordinal < 1 || ordinal > select.Columns.Count))
                throw new SatsaviException(
                    $"{CompoundOrdering.Ordinal(i + 1)} GROUP BY term out of range - should be between 1 and {select.Columns.Count}", ResultCode.Error);
        }
    }

    private static void RemoveRepeatedGroupKeys(Select select)
    {
        if (select.GroupBy is not { Count: > 1 } keys)
            return;
        var distinct = new List<Expr>(keys.Count);
        var texts = new HashSet<string>(ExpressionText.Comparer);
        foreach (Expr key in keys)
        {
            if (texts.Add(StatementSerializer.ExprToSql(key)))
                distinct.Add(key);
        }
        if (distinct.Count < keys.Count)
            select.GroupBy = distinct;
    }

    private static void FoldFilters(Expr? expr, Select select, DatabaseSchema schema, ref CompileContext? scope)
    {
        if (expr == null)
            return;
        if (expr is { Filter: not null, Over: null, Args.Count: > 0 } && SqlCompilerUtilities.IsAggCall(expr) && IgnoresNull(expr.Name))
        {
            FoldFilter(expr, select, schema, ref scope);
            return;
        }

        foreach (Expr arg in expr.Args ?? [])
            FoldFilters(arg, select, schema, ref scope);
        FoldFilters(expr.LeftExpr, select, schema, ref scope);
    }

    private static bool IgnoresNull(string? name)
        => SqlIdentifier.ToLowerAscii(name ?? "") is "count" or "sum" or "total" or "avg" or "min" or "max" or "group_concat" or "string_agg";

    private static void FoldFilter(Expr aggregate, Select select, DatabaseSchema schema, ref CompileContext? scope)
    {
        Expr argument = aggregate.Args![0];
        bool countsRows = argument.Kind == ExprKind.Star;
        string? collation = null;
        if (!countsRows)
        {
            scope ??= ExprCompiler.BuildSelectScope(select, new CompileContext { Schema = schema });
            collation = ExprCompiler.GetOrderByCollation(argument, scope);
        }

        Expr value = countsRows ? new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 } : argument;
        aggregate.Args = new List<Expr>(aggregate.Args)
        {
            [0] = new Expr
            {
                Kind = ExprKind.Case,
                Args = new List<Expr> { aggregate.Filter!, value },
                Collation = IndexInfo.IsBinaryCollation(collation) ? null : collation,
            },
        };
        aggregate.Filter = null;
    }
}
