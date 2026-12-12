using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class Binder
{
    private readonly DatabaseSchema _schema;

    public Binder(DatabaseSchema schema)
    {
        _schema = schema;
    }

    public BoundSelect BindSelect(Select select)
    {
        if (select == null)
            throw new SatsaviException("binder failure: select is null");

        var scope = new BindingScope();
        var bound = new BoundSelect
        {
            Distinct = select.Distinct,
        };

        BindFrom(select, scope, bound);
        BindProjection(select, scope, bound);

        if (select.Where != null)
            bound.Where = BindExpression(select.Where, scope);
        BindGroupBy(select, scope, bound);
        if (select.Having != null)
            bound.Having = BindExpression(select.Having, scope);
        BindOrderBy(select, scope, bound);
        if (select.Limit != null)
            bound.Limit = BindExpression(select.Limit, scope);
        if (select.Offset != null)
            bound.Offset = BindExpression(select.Offset, scope);
        CollectAggregates(bound);

        BoundQueryValidator.Validate(bound);
        return bound;
    }

    private void BindFrom(Select select, BindingScope scope, BoundSelect bound)
    {
        if (select.From.Count == 0)
            throw new SatsaviException("binder failure: SELECT without FROM is not supported by binder v1");

        for (int i = 0; i < select.From.Count; i++)
        {
            var item = select.From[i];
            if (item.TableName == null || item.SubSelect != null || item.ValuesList != null || item.FuncName != null)
                throw new SatsaviException("binder failure: only base table FROM items are supported by binder v1");

            var schemaName = item.SchemaName ?? "main";
            var table = _schema.FindTable(item.TableName, schemaName);
            if (table == null)
                throw new SatsaviException($"binder failure: unknown table '{item.TableName}'");

            var boundTable = new BoundTable
            {
                Table = table,
                TableName = item.TableName,
                SchemaName = schemaName,
                Alias = item.Alias,
                SourceIndex = i,
                JoinType = item.Join,
            };

            scope.AddTable(boundTable);
            bound.From.Add(boundTable);
        }

        for (int i = 0; i < select.From.Count; i++)
        {
            if (select.From[i].JoinOn != null)
                bound.From[i].JoinPredicate = BindExpression(select.From[i].JoinOn!, scope);
        }
    }

    private void BindProjection(Select select, BindingScope scope, BoundSelect bound)
    {
        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.Expression?.Kind == ExprKind.Star)
            {
                var tableName = column.TableStar ?? column.Expression?.TableName;
                ExpandStar(scope, bound, tableName);
                continue;
            }

            if (column.Expression == null)
                throw new SatsaviException("binder failure: result column has no expression");

            var expression = BindExpression(column.Expression, scope);
            bound.Projections.Add(new BoundProjection
            {
                Expression = expression,
                Alias = column.Alias,
                OutputName = column.Alias ?? InferOutputName(expression),
            });
        }
    }

    private void BindGroupBy(Select select, BindingScope scope, BoundSelect bound)
    {
        if (select.GroupBy == null)
            return;

        foreach (var expression in select.GroupBy)
            bound.GroupBy.Add(BindExpression(expression, scope));
    }

    private void BindOrderBy(Select select, BindingScope scope, BoundSelect bound)
    {
        if (select.OrderBy == null)
            return;

        foreach (var item in select.OrderBy)
        {
            bound.OrderBy.Add(new BoundOrderBy
            {
                Expression = BindExpression(item.Expr, scope),
                Descending = item.Desc,
                NullsLast = item.NullsLast,
            });
        }
    }

    private static void ExpandStar(BindingScope scope, BoundSelect bound, string? tableName)
    {
        IEnumerable<BoundTable> tables = string.IsNullOrWhiteSpace(tableName)
            ? scope.Tables
            : new[] { scope.ResolveTable(tableName) };

        foreach (var table in tables)
        {
            for (int i = 0; i < table.Table.Columns.Count; i++)
            {
                var column = table.Table.Columns[i];
                var source = new Expr { Kind = ExprKind.Column, TableName = table.BindingName, Name = column.Name };
                var expression = new BoundExpression
                {
                    Kind = BoundExpressionKind.Column,
                    SourceKind = ExprKind.Column,
                    Source = source,
                    Name = column.Name,
                    Column = new BoundColumn
                    {
                        Table = table,
                        Column = column,
                        ColumnName = column.Name,
                        ColumnIndex = i,
                        TypeName = column.TypeName,
                        Nullable = !column.NotNull && !column.PrimaryKey,
                    }
                };

                bound.Projections.Add(new BoundProjection
                {
                    Expression = expression,
                    OutputName = column.Name,
                });
            }
        }
    }

    private BoundExpression BindExpression(Expr expr, BindingScope scope)
    {
        var bound = expr.Kind switch
        {
            ExprKind.Lit_Int => new BoundExpression
            {
                Kind = BoundExpressionKind.Literal,
                SourceKind = expr.Kind,
                Source = expr,
                LiteralValue = expr.IntVal,
            },
            ExprKind.Lit_Float => new BoundExpression
            {
                Kind = BoundExpressionKind.Literal,
                SourceKind = expr.Kind,
                Source = expr,
                LiteralValue = expr.FloatVal,
            },
            ExprKind.Lit_String or ExprKind.Lit_Blob => new BoundExpression
            {
                Kind = BoundExpressionKind.Literal,
                SourceKind = expr.Kind,
                Source = expr,
                LiteralValue = expr.StrVal,
            },
            ExprKind.Lit_Null => new BoundExpression
            {
                Kind = BoundExpressionKind.Literal,
                SourceKind = expr.Kind,
                Source = expr,
                LiteralValue = null,
            },
            ExprKind.Variable => new BoundExpression
            {
                Kind = BoundExpressionKind.Literal,
                SourceKind = expr.Kind,
                Source = expr,
                Name = expr.VarName ?? $"?{expr.VarNumber}",
            },
            ExprKind.Column => BindColumnExpression(expr, scope),
            ExprKind.Rowid => BindColumnExpression(new Expr
            {
                Kind = ExprKind.Column,
                Name = "rowid",
                TableName = expr.TableName,
            }, scope),
            ExprKind.Star => new BoundExpression
            {
                Kind = BoundExpressionKind.Star,
                SourceKind = expr.Kind,
                Source = expr,
                Name = "*",
            },
            ExprKind.Unary or ExprKind.IsNull or ExprKind.IsNotNull => BindCallLikeExpression(BoundExpressionKind.Unary, expr, scope),
            ExprKind.Binary or ExprKind.Between => BindCallLikeExpression(BoundExpressionKind.Binary, expr, scope),
            ExprKind.In_List => BindCallLikeExpression(BoundExpressionKind.Binary, expr, scope),
            ExprKind.Function or ExprKind.Like or ExprKind.Glob or ExprKind.Regexp => BindCallLikeExpression(BoundExpressionKind.Function, expr, scope),
            ExprKind.Case => BindCallLikeExpression(BoundExpressionKind.Function, expr, scope),
            _ => throw new SatsaviException($"binder failure: unsupported expression kind '{expr.Kind}'"),
        };

        return bound;
    }

    private static void CollectAggregates(BoundSelect bound)
    {
        foreach (var projection in bound.Projections)
            CollectAggregates(projection.Expression, bound.Aggregates);
        if (bound.Having != null)
            CollectAggregates(bound.Having, bound.Aggregates);
        foreach (var orderBy in bound.OrderBy)
            CollectAggregates(orderBy.Expression, bound.Aggregates);
    }

    private static void CollectAggregates(BoundExpression expression, List<BoundExpression> result)
    {
        if (IsAggregateCall(expression))
        {
            if (!ContainsSameSource(result, expression))
                result.Add(expression);
            return;
        }

        foreach (var arg in expression.Args)
            CollectAggregates(arg, result);
    }

    private static bool IsAggregateCall(BoundExpression expression)
        => expression.Kind == BoundExpressionKind.Function &&
           expression.Source.Over == null &&
           !string.IsNullOrWhiteSpace(expression.Name) &&
           SqlCompilerUtilities.AggNames.Contains(expression.Name);

    private static bool ContainsSameSource(IEnumerable<BoundExpression> expressions, BoundExpression candidate)
    {
        var sql = StatementSerializer.ExprToSql(candidate.Source);
        foreach (var expression in expressions)
        {
            if (SqlIdentifier.Equals(StatementSerializer.ExprToSql(expression.Source), sql))
                return true;
        }

        return false;
    }

    private static BoundExpression BindColumnExpression(Expr expr, BindingScope scope)
    {
        if (string.IsNullOrWhiteSpace(expr.Name))
            throw new SatsaviException("binder failure: column expression has no name");

        var column = scope.ResolveColumn(expr.TableName, expr.Name);
        return new BoundExpression
        {
            Kind = BoundExpressionKind.Column,
            SourceKind = ExprKind.Column,
            Source = expr,
            Name = column.ColumnName,
            Column = column,
        };
    }

    private BoundExpression BindCallLikeExpression(BoundExpressionKind kind, Expr expr, BindingScope scope)
    {
        var bound = new BoundExpression
        {
            Kind = kind,
            SourceKind = expr.Kind,
            Source = expr,
            Name = expr.Name,
        };

        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
                bound.Args.Add(BindExpression(arg, scope));
        }

        if (expr.LeftExpr != null)
            bound.Args.Add(BindExpression(expr.LeftExpr, scope));

        if (expr.Filter != null)
            bound.Args.Add(BindExpression(expr.Filter, scope));

        return bound;
    }

    private static string InferOutputName(BoundExpression expression)
    {
        if (expression.Kind == BoundExpressionKind.Column && expression.Column != null)
            return expression.Column.ColumnName;
        if (!string.IsNullOrWhiteSpace(expression.Name))
            return expression.Name;
        return "expr";
    }
}
