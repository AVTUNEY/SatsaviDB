using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool CanCompileSimpleTableProjection(Select select)
    {
        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Ctes is { Count: > 0 } ||
            select.Distinct ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.WindowDefs is { Count: > 0 })
        {
            return false;
        }

        if (select.From.Count != 1 || select.Columns.Count == 0)
            return false;
        if (!CanCompileSimpleLimit(select))
            return false;

        var from = select.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            from.Join != JoinType.None ||
            from.JoinOn != null ||
            from.JoinUsing != null)
        {
            return false;
        }

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star)
                continue;
            if (column.Expression == null)
                return false;
        }

        return true;
    }

    private static Select ResolveOrderByOutputReferences(Select select)
    {
        if (select.OrderBy == null || select.OrderBy.Count == 0)
            return select;

        List<OrderByItem>? rewrittenOrderBy = null;

        for (int i = 0; i < select.OrderBy.Count; i++)
        {
            var item = select.OrderBy[i];
            var expression = ResolveOrderByOutputReference(item.Expr, select.Columns);
            if (!ReferenceEquals(expression, item.Expr))
            {
                rewrittenOrderBy ??= CopyOrderByPrefix(select.OrderBy, i);
                rewrittenOrderBy.Add(CopyOrderByItem(item, expression));
            }
            else if (rewrittenOrderBy != null)
            {
                rewrittenOrderBy.Add(CopyOrderByItem(item, item.Expr));
            }
        }

        return rewrittenOrderBy == null ? select : CopySelectWithOrderBy(select, rewrittenOrderBy);
    }

    private static Expr ResolveOrderByOutputReference(Expr expression, IReadOnlyList<ResultColumn> columns)
    {
        if (expression.Kind == ExprKind.Lit_Int)
        {
            long ordinal = expression.IntVal;
            if (ordinal >= 1 && ordinal <= columns.Count && columns[(int)ordinal - 1].Expression != null)
                return columns[(int)ordinal - 1].Expression!;
            return expression;
        }

        if (expression.Kind != ExprKind.Column || expression.TableName != null || string.IsNullOrEmpty(expression.Name))
            return expression;

        foreach (var column in columns)
        {
            if (column.Alias != null &&
                string.Equals(column.Alias, expression.Name, StringComparison.OrdinalIgnoreCase) &&
                column.Expression != null)
            {
                return column.Expression;
            }
        }

        return expression;
    }

    private static List<OrderByItem> CopyOrderByPrefix(IReadOnlyList<OrderByItem> orderBy, int count)
    {
        var copy = new List<OrderByItem>(orderBy.Count);
        for (int i = 0; i < count; i++)
            copy.Add(CopyOrderByItem(orderBy[i], orderBy[i].Expr));
        return copy;
    }

    private static OrderByItem CopyOrderByItem(OrderByItem item, Expr expression)
        => new()
        {
            Expr = expression,
            Desc = item.Desc,
            NullsLast = item.NullsLast,
        };

    private static bool CanCompileSingleTableExpression(Expr? expression, FromItem from, TableInfo table)
    {
        if (expression == null)
            return true;

        if (expression.Kind is ExprKind.Subquery or ExprKind.In_Select or ExprKind.Exists)
            return false;

        if (expression.Kind == ExprKind.Function &&
            (expression.Over != null || expression.Filter != null || SqlCompilerUtilities.AggNames.Contains(expression.Name ?? "")))
        {
            return false;
        }

        if (expression.Kind == ExprKind.Column)
        {
            if (expression.Name == null || table.FindColumn(expression.Name) == null)
                return false;

            if (expression.TableName != null &&
                !string.Equals(expression.TableName, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(expression.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!CanCompileSingleTableExpression(expression.LeftExpr, from, table))
            return false;
        if (!CanCompileSingleTableExpression(expression.Filter, from, table))
            return false;

        if (expression.Args != null)
            foreach (var arg in expression.Args)
                if (!CanCompileSingleTableExpression(arg, from, table))
                    return false;

        return true;
    }

    private static bool TryBuildProjectionColumns(
        Select select,
        FromItem from,
        TableInfo table,
        out Select executionSelect,
        out List<ColumnInfo> projectedColumns)
    {
        executionSelect = select;
        projectedColumns = new List<ColumnInfo>(select.Columns.Count);
        var expandedColumns = new List<ResultColumn>();
        bool expandedStar = false;

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.Expression?.Kind == ExprKind.Star || column.TableStar != null)
            {
                expandedStar = true;
                var tableStar = column.TableStar ?? column.Expression?.TableName;
                if (!string.IsNullOrEmpty(tableStar) &&
                    !string.Equals(tableStar, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(tableStar, table.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                foreach (var expandedColumn in table.Columns)
                {
                    expandedColumns.Add(new ResultColumn
                    {
                        Expression = new Expr
                        {
                            Kind = ExprKind.Column,
                            TableName = from.Alias ?? from.TableName,
                            Name = expandedColumn.Name,
                        },
                        Alias = expandedColumn.Name,
                    });
                    projectedColumns.Add(expandedColumn);
                }
                continue;
            }

            if (column.Expression?.Kind != ExprKind.Column || column.Expression.Name == null)
            {
                if (column.Expression == null ||
                    !CanCompileSingleTableExpression(column.Expression, from, table))
                {
                    return false;
                }

                expandedColumns.Add(column);
                projectedColumns.Add(new ColumnInfo
                {
                    Name = column.Alias ?? StatementSerializer.ExprToSql(column.Expression),
                    Index = -1,
                    DefaultExpr = column.Expression,
                });
                continue;
            }

            if (column.Expression.TableName != null &&
                !string.Equals(column.Expression.TableName, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(column.Expression.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var tableColumn = table.FindColumn(column.Expression.Name);
            if (tableColumn == null)
            {
                return false;
            }

            expandedColumns.Add(column);
            projectedColumns.Add(tableColumn);
        }

        if (expandedStar)
            executionSelect = CopySelectWithColumns(select, expandedColumns);
        return true;
    }

    private static Select CopySelectWithColumns(Select select, List<ResultColumn> columns)
        => new()
        {
            OriginalSql = select.OriginalSql,
            Distinct = select.Distinct,
            All = select.All,
            Columns = columns,
            From = select.From,
            Where = select.Where,
            GroupBy = select.GroupBy,
            Having = select.Having,
            OrderBy = select.OrderBy,
            Limit = select.Limit,
            Offset = select.Offset,
            WithTies = select.WithTies,
            CompoundOp = select.CompoundOp,
            Prior = select.Prior,
            Ctes = select.Ctes,
            WindowDefs = select.WindowDefs,
        };

    private static Select CopySelectWithOrderBy(Select select, List<OrderByItem> orderBy)
        => new()
        {
            OriginalSql = select.OriginalSql,
            Distinct = select.Distinct,
            All = select.All,
            Columns = select.Columns,
            From = select.From,
            Where = select.Where,
            GroupBy = select.GroupBy,
            Having = select.Having,
            OrderBy = orderBy,
            Limit = select.Limit,
            Offset = select.Offset,
            WithTies = select.WithTies,
            CompoundOp = select.CompoundOp,
            Prior = select.Prior,
            Ctes = select.Ctes,
            WindowDefs = select.WindowDefs,
        };
}
