using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class WindowSourceIsolation
{
    private const string SlotPrefix = "__window_v";
    private const string SourceAlias = "__window_source";

    private readonly Select _source = new();
    private readonly Dictionary<string, string> _slots = new(System.StringComparer.Ordinal);

    private WindowSourceIsolation()
    {
    }

    public static void Apply(Select select, DatabaseSchema schema)
    {
        if (select.Prior != null || !HasWindowFunction(select) || !NeedsIsolation(select))
            return;

        List<ResultColumn>? columns = PhysicalSelectCompiler.HasStarColumn(select.Columns)
            ? PhysicalSelectCompiler.ExpandStarColumns(select, schema, select.Ctes)
            : select.Columns;
        if (columns == null)
            return;

        new WindowSourceIsolation().Isolate(select, columns);
    }

    private static bool HasWindowFunction(Select select)
        => select.Columns.Exists(static column => PhysicalSelectCompiler.HasWindowFunc(column.Expression)) ||
           select.OrderBy?.Exists(static item => PhysicalSelectCompiler.HasWindowFunc(item.Expr)) == true;

    private static bool NeedsIsolation(Select select)
    {
        if (select.GroupBy is { Count: > 0 } || select.Having != null ||
            select.From.Exists(static item => (item.Join & (JoinType.Left | JoinType.Right | JoinType.Full)) != 0))
            return true;
        return select.Columns.Exists(static column => ReadsAggregateOrSubquery(column.Expression)) ||
               select.OrderBy?.Exists(static item => ReadsAggregateOrSubquery(item.Expr)) == true;
    }

    private static bool ReadsAggregateOrSubquery(Expr? expr)
    {
        if (expr == null)
            return false;
        if (expr.SubSelect != null || SqlCompilerUtilities.IsAggCall(expr))
            return true;
        if (expr.Args?.Exists(ReadsAggregateOrSubquery) == true || ReadsAggregateOrSubquery(expr.LeftExpr) ||
            ReadsAggregateOrSubquery(expr.Filter))
            return true;
        return expr.Over != null &&
               (expr.Over.PartitionBy?.Exists(ReadsAggregateOrSubquery) == true ||
                expr.Over.OrderBy?.Exists(static item => ReadsAggregateOrSubquery(item.Expr)) == true);
    }

    private void Isolate(Select select, List<ResultColumn> columns)
    {
        _source.From = select.From;
        _source.Where = select.Where;
        _source.GroupBy = ResolveOrdinals(select.GroupBy, columns);
        _source.Having = select.Having;
        _source.Ctes = select.Ctes;

        var rewritten = new List<ResultColumn>(columns.Count);
        foreach (ResultColumn column in columns)
        {
            ResultColumn copy = column.ShallowCopy();
            copy.Expression = Lift(column.Expression!);
            copy.Alias ??= column.Expression!.Kind == ExprKind.Column ? column.Expression.Name : null;
            rewritten.Add(copy);
        }

        if (select.OrderBy != null)
        {
            foreach (OrderByItem item in select.OrderBy)
            {
                if (!IsResultReference(item.Expr, columns))
                    item.Expr = Lift(item.Expr);
            }
        }

        if (_source.Columns.Count == 0)
            _source.Columns.Add(new ResultColumn { Expression = new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 }, Alias = SlotPrefix });

        select.Columns = rewritten;
        select.From = new List<FromItem> { new() { SubSelect = _source, Alias = SourceAlias } };
        select.Where = null;
        select.GroupBy = null;
        select.Having = null;
        select.Ctes = null;
    }

    private static List<Expr>? ResolveOrdinals(List<Expr>? groupBy, List<ResultColumn> columns)
        => groupBy?.ConvertAll(term =>
            term.Kind == ExprKind.Lit_Int && term.IntVal >= 1 && term.IntVal <= columns.Count
                ? AstCloner.Clone(columns[(int)term.IntVal - 1].Expression!)
                : term);

    private static bool IsResultReference(Expr expr, List<ResultColumn> columns)
        => expr.Kind == ExprKind.Lit_Int ||
           (expr is { Kind: ExprKind.Column, TableName: null } &&
            columns.Exists(column => SqlIdentifier.Equals(column.Alias, expr.Name)));

    private Expr Lift(Expr expr)
    {
        if (!PhysicalSelectCompiler.HasWindowFunc(expr))
            return ReadsRow(expr) ? Slot(expr) : expr;

        Expr copy = expr.ShallowCopy();
        copy.Args = LiftAll(expr.Args);
        copy.LeftExpr = expr.LeftExpr == null ? null : Lift(expr.LeftExpr);
        copy.Filter = expr.Filter == null ? null : Lift(expr.Filter);
        if (expr.Over != null)
        {
            copy.Over = expr.Over.ShallowCopy();
            copy.Over.PartitionBy = LiftAll(expr.Over.PartitionBy);
            copy.Over.OrderBy = expr.Over.OrderBy?.ConvertAll(item =>
            {
                OrderByItem lifted = item.ShallowCopy();
                lifted.Expr = Lift(item.Expr);
                return lifted;
            });
        }

        return copy;
    }

    private List<Expr>? LiftAll(List<Expr>? expressions) => expressions?.ConvertAll(Lift);

    private Expr Slot(Expr expr)
    {
        string key = StatementSerializer.ExprToSql(expr);
        if (!_slots.TryGetValue(key, out string? name))
        {
            name = SlotPrefix + _slots.Count;
            _slots.Add(key, name);
            _source.Columns.Add(new ResultColumn { Expression = expr, Alias = name });
        }

        return new Expr { Kind = ExprKind.Column, TableName = SourceAlias, Name = name, Collation = expr.Collation };
    }

    private static bool ReadsRow(Expr expr)
    {
        if (expr.Kind is ExprKind.Column or ExprKind.Rowid || expr.SubSelect != null || SqlCompilerUtilities.IsAggCall(expr))
            return true;
        return expr.Args?.Exists(ReadsRow) == true || (expr.LeftExpr != null && ReadsRow(expr.LeftExpr));
    }
}
