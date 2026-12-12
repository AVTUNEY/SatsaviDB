using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class NullsOrdering
{
    public static void Expand(Select select)
    {
        if (select.OrderBy == null || select.Prior != null)
            return;
        select.OrderBy = Expand(select.OrderBy, select.Columns);
    }

    public static List<OrderByItem> Expand(List<OrderByItem> orderBy, List<ResultColumn> columns)
    {
        if (!orderBy.Exists(static item => item.ReversesNulls))
            return orderBy;

        var expanded = new List<OrderByItem>(orderBy.Count + 1);
        foreach (OrderByItem item in orderBy)
        {
            if (item.ReversesNulls && SortedExpression(item.Expr, columns) is { } sorted)
            {
                expanded.Add(new OrderByItem { Expr = IsNull(sorted), Desc = item.Desc });
                expanded.Add(new OrderByItem { Expr = item.Expr, Desc = item.Desc });
                continue;
            }

            expanded.Add(item);
        }

        return expanded;
    }

    private static Expr? SortedExpression(Expr term, List<ResultColumn> columns)
    {
        if (term.Kind == ExprKind.Lit_Int)
        {
            if (PhysicalSelectCompiler.HasStarColumn(columns))
                return null;
            return term.IntVal >= 1 && term.IntVal <= columns.Count ? columns[(int)term.IntVal - 1].Expression : null;
        }

        if (term is { Kind: ExprKind.Column, TableName: null } &&
            columns.Find(column => SqlIdentifier.Equals(column.Alias, term.Name)) is { Expression: { } aliased })
            return aliased;
        return term;
    }

    private static Expr IsNull(Expr operand)
        => new() { Kind = ExprKind.IsNull, Args = new List<Expr> { AstCloner.Clone(operand) } };
}
