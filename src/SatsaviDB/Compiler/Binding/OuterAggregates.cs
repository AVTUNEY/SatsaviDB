using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class OuterAggregates
{
    private const string SourceAlias = "__outer_aggregates";
    private const string SlotPrefix = "__value_";

    private readonly HashSet<string> _tables;
    private readonly Select _source = new();
    private readonly Dictionary<string, string> _slots = new(StringComparer.Ordinal);

    private OuterAggregates(HashSet<string> tables)
    {
        _tables = tables;
    }

    internal static void Separate(Select select, DatabaseSchema schema)
    {
        if (select.From.Count == 0 || !ContainsSubquery(select))
            return;
        var tables = new HashSet<string>(SqlIdentifier.Comparer);
        foreach (FromItem item in select.From)
        {
            if ((item.Alias ?? item.TableName ?? item.FuncName) is { } name)
                tables.Add(name);
        }

        var separation = new OuterAggregates(tables);
        RejectIn(separation.FirstIn(select.Where));
        select.GroupBy?.ForEach(key => RejectIn(separation.FirstIn(key)));
        bool inResult = select.Columns.Exists(column => separation.FirstIn(column.Expression) != null) ||
                        separation.FirstIn(select.Having) != null;
        Expr? inOrder = select.OrderBy?.Select(item => separation.FirstIn(item.Expr)).FirstOrDefault(static found => found != null);
        if (!inResult && inOrder == null)
            return;
        if (!inResult && select.GroupBy is not { Count: > 0 } && select.Having == null &&
            !select.Columns.Exists(static column => SqlCompilerUtilities.ContainsAggCall(column.Expression)))
            RejectIn(inOrder);

        List<ResultColumn>? columns = PhysicalSelectCompiler.HasStarColumn(select.Columns)
            ? PhysicalSelectCompiler.ExpandStarColumns(select, schema, select.Ctes)
            : select.Columns;
        if (columns != null)
            separation.Rewrite(select, columns);
    }

    internal static void Reject(Expr? expression, IEnumerable<string?> tables)
    {
        if (DerivedTableMerge.ContainsSubquery(expression))
            RejectIn(new OuterAggregates(new HashSet<string>(tables.OfType<string>(), SqlIdentifier.Comparer)).FirstIn(expression));
    }

    private static bool ContainsSubquery(Select select)
        => select.Columns.Exists(static column => DerivedTableMerge.ContainsSubquery(column.Expression)) ||
           DerivedTableMerge.ContainsSubquery(select.Where) || DerivedTableMerge.ContainsSubquery(select.Having) ||
           select.GroupBy?.Exists(DerivedTableMerge.ContainsSubquery) == true ||
           select.OrderBy?.Exists(static item => DerivedTableMerge.ContainsSubquery(item.Expr)) == true;

    private static void RejectIn(Expr? aggregate)
    {
        if (aggregate != null)
            throw new SatsaviException($"misuse of aggregate: {aggregate.Name!.ToLowerInvariant()}()");
    }

    private Expr? FirstIn(Expr? expression)
    {
        Expr? found = null;
        Visit(expression, _tables, inSubquery: false, (value, inSubquery) =>
        {
            if (inSubquery && SqlCompilerUtilities.IsAggCall(value))
                found ??= value;
            return null;
        });
        return found;
    }

    private void Rewrite(Select select, List<ResultColumn> columns)
    {
        _source.From = select.From;
        _source.Where = select.Where;
        _source.GroupBy = select.GroupBy?.ConvertAll(term =>
            term.Kind == ExprKind.Lit_Int && term.IntVal >= 1 && term.IntVal <= columns.Count
                ? AstCloner.Clone(columns[(int)term.IntVal - 1].Expression!)
                : term);

        var aliases = new HashSet<string>(SqlIdentifier.Comparer);
        var rewritten = new List<ResultColumn>(columns.Count);
        foreach (ResultColumn column in columns)
        {
            if (column.Alias != null)
                aliases.Add(column.Alias);
            ResultColumn copy = column.ShallowCopy();
            copy.Alias ??= column.Expression!.Kind == ExprKind.Column ? column.Expression.Name : null;
            copy.Expression = Lift(column.Expression!);
            rewritten.Add(copy);
        }

        if (select.OrderBy != null)
        {
            foreach (OrderByItem item in select.OrderBy)
            {
                bool namesResult = item.Expr.Kind == ExprKind.Lit_Int ||
                    (item.Expr is { Kind: ExprKind.Column, TableName: null, Name: { } name } && aliases.Contains(name));
                if (!namesResult)
                    item.Expr = Lift(item.Expr);
            }
        }

        select.Where = select.Having == null ? null : Lift(select.Having);
        if (_source.Columns.Count == 0)
            _source.Columns.Add(new ResultColumn { Expression = new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 }, Alias = SlotPrefix });
        select.Columns = rewritten;
        select.From = new List<FromItem> { new() { SubSelect = _source, Alias = SourceAlias } };
        select.GroupBy = null;
        select.Having = null;
    }

    private Expr Lift(Expr expression)
    {
        Expr copy = AstCloner.Clone(expression);
        return Visit(copy, _tables, inSubquery: false, (value, _) => Slot(value)) ?? copy;
    }

    private Expr Slot(Expr value)
    {
        string key = StatementSerializer.ExprToSql(value);
        if (!_slots.TryGetValue(key, out string? name))
        {
            name = SlotPrefix + _slots.Count;
            _slots.Add(key, name);
            _source.Columns.Add(new ResultColumn { Expression = AstCloner.Clone(value), Alias = name });
        }
        return new Expr { Kind = ExprKind.Column, TableName = SourceAlias, Name = name, Collation = value.Collation };
    }

    private static Expr? Visit(Expr? expression, HashSet<string> visible, bool inSubquery, Func<Expr, bool, Expr?> replace)
    {
        if (expression == null)
            return null;
        if (ReadsOuterRow(expression, visible, inSubquery))
        {
            Expr? replacement = replace(expression, inSubquery);
            if (replacement != null || SqlCompilerUtilities.IsAggCall(expression))
                return replacement;
        }

        VisitAll(expression.Args, visible, inSubquery, replace);
        expression.LeftExpr = Visit(expression.LeftExpr, visible, inSubquery, replace) ?? expression.LeftExpr;
        expression.Filter = Visit(expression.Filter, visible, inSubquery, replace) ?? expression.Filter;
        VisitAll(expression.Over?.PartitionBy, visible, inSubquery, replace);
        VisitOrder(expression.Over?.OrderBy, visible, inSubquery, replace);
        if (expression.SubSelect != null)
            VisitSubquery(expression.SubSelect, visible, replace);
        return null;
    }

    private static bool ReadsOuterRow(Expr expression, HashSet<string> visible, bool inSubquery)
    {
        if (expression.Kind is ExprKind.Column or ExprKind.Rowid)
            return expression.TableName == null ? !inSubquery : visible.Contains(expression.TableName);
        if (!SqlCompilerUtilities.IsAggCall(expression))
            return false;
        if (!inSubquery)
            return true;

        bool readsOuter = false;
        bool readsInner = false;
        ClassifyColumns(expression, visible, ref readsOuter, ref readsInner);
        return readsOuter && !readsInner;
    }

    private static void ClassifyColumns(Expr? expression, HashSet<string> visible, ref bool readsOuter, ref bool readsInner)
    {
        if (expression == null)
            return;
        if (expression.Kind is ExprKind.Column or ExprKind.Rowid)
        {
            if (expression.TableName != null && visible.Contains(expression.TableName))
                readsOuter = true;
            else
                readsInner = true;
            return;
        }

        readsInner |= expression.SubSelect != null;
        ClassifyColumns(expression.LeftExpr, visible, ref readsOuter, ref readsInner);
        ClassifyColumns(expression.Filter, visible, ref readsOuter, ref readsInner);
        if (expression.Args == null)
            return;
        foreach (Expr argument in expression.Args)
            ClassifyColumns(argument, visible, ref readsOuter, ref readsInner);
    }

    private static void VisitAll(List<Expr>? expressions, HashSet<string> visible, bool inSubquery, Func<Expr, bool, Expr?> replace)
    {
        for (int i = 0; i < (expressions?.Count ?? 0); i++)
            expressions![i] = Visit(expressions[i], visible, inSubquery, replace) ?? expressions[i];
    }

    private static void VisitOrder(List<OrderByItem>? order, HashSet<string> visible, bool inSubquery, Func<Expr, bool, Expr?> replace)
    {
        if (order == null)
            return;
        foreach (OrderByItem item in order)
            item.Expr = Visit(item.Expr, visible, inSubquery, replace) ?? item.Expr;
    }

    private static void VisitSubquery(Select root, HashSet<string> outer, Func<Expr, bool, Expr?> replace)
    {
        for (Select? select = root; select != null; select = select.Prior)
        {
            var visible = new HashSet<string>(outer, SqlIdentifier.Comparer);
            foreach (FromItem item in select.From)
            {
                if ((item.Alias ?? item.TableName ?? item.FuncName) is { } name)
                    visible.Remove(name);
            }
            if (visible.Count == 0)
                continue;

            select.Ctes?.ForEach(cte => VisitSubquery(cte.Body, outer, replace));
            foreach (FromItem item in select.From)
            {
                if (item.SubSelect != null)
                    VisitSubquery(item.SubSelect, outer, replace);
                item.ValuesList?.ForEach(row => VisitAll(row, outer, inSubquery: true, replace));
                VisitAll(item.FuncArgs, visible, inSubquery: true, replace);
                item.JoinOn = Visit(item.JoinOn, visible, inSubquery: true, replace) ?? item.JoinOn;
            }

            foreach (ResultColumn column in select.Columns)
                column.Expression = Visit(column.Expression, visible, inSubquery: true, replace) ?? column.Expression;
            select.Where = Visit(select.Where, visible, inSubquery: true, replace) ?? select.Where;
            VisitAll(select.GroupBy, visible, inSubquery: true, replace);
            select.Having = Visit(select.Having, visible, inSubquery: true, replace) ?? select.Having;
            VisitOrder(select.OrderBy, visible, inSubquery: true, replace);
            select.Limit = Visit(select.Limit, visible, inSubquery: true, replace) ?? select.Limit;
            select.Offset = Visit(select.Offset, visible, inSubquery: true, replace) ?? select.Offset;
        }
    }
}
