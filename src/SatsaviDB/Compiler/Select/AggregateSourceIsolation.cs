using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class AggregateSourceIsolation
{
    private const string SlotPrefix = "__aggregate_v";
    private const string SourceAlias = "__aggregate_source";

    private readonly Select _select;
    private readonly DatabaseSchema _schema;
    private readonly List<ResultColumn> _columns;
    private readonly HashSet<string> _groupKeys;
    private readonly HashSet<string> _results;
    private readonly Dictionary<string, string> _slots = new(ExpressionText.Comparer);
    private readonly List<ResultColumn> _sourceColumns = new();

    private AggregateSourceIsolation(Select select, DatabaseSchema schema, List<ResultColumn> columns)
    {
        _select = select;
        _schema = schema;
        _columns = columns;
        _groupKeys = new HashSet<string>(
            (GroupKeys() ?? []).Select(StatementSerializer.ExprToSql), ExpressionText.Comparer);
        _results = new HashSet<string>(
            columns.Select(column => StatementSerializer.ExprToSql(column.Expression)), ExpressionText.Comparer);
    }

    public static void Apply(Select select, DatabaseSchema schema)
    {
        if (Create(select, schema) is { } isolation && isolation.MixesRowsWithAggregates())
            isolation.Isolate();
    }

    public static bool IsNeeded(Select select, DatabaseSchema? schema)
        => Create(select, schema ?? new DatabaseSchema())?.MixesRowsWithAggregates() == true;

    private static AggregateSourceIsolation? Create(Select select, DatabaseSchema schema)
    {
        if (select.Prior != null || select.From.Count == 0 || !Aggregates(select) || HasWindowFunction(select) ||
            select.From.Exists(item => IsFullTextTable(item, schema)))
            return null;

        List<ResultColumn>? columns = PhysicalSelectCompiler.HasStarColumn(select.Columns)
            ? PhysicalSelectCompiler.ExpandStarColumns(select, schema, select.Ctes)
            : select.Columns;
        return columns == null ? null : new AggregateSourceIsolation(select, schema, columns);
    }

    private static bool Aggregates(Select select)
        => select.Columns.Exists(static column => ReadsAggregate(column.Expression)) || ReadsAggregate(select.Having) ||
           select.GroupBy is { Count: > 0 };

    private static bool HasWindowFunction(Select select)
        => select.Columns.Exists(static column => PhysicalSelectCompiler.HasWindowFunc(column.Expression)) ||
           select.OrderBy?.Exists(static item => PhysicalSelectCompiler.HasWindowFunc(item.Expr)) == true;

    private static bool IsFullTextTable(FromItem item, DatabaseSchema schema)
        => item.TableName != null && schema.FindTable(item.TableName, item.SchemaName ?? "main") is { IsFts5: true };

    private static bool ReadsAggregate(Expr? expr)
        => expr != null && (SqlCompilerUtilities.IsAggCall(expr) || ReadsAggregate(expr.LeftExpr) ||
                            expr.Args?.Exists(ReadsAggregate) == true);

    private bool MixesRowsWithAggregates()
        => RepeatsRows() || _columns.Exists(column => ReadsAggregate(column.Expression) && ReadsRow(column.Expression)) ||
           ReadsRow(_select.Having) ||
           _select.OrderBy?.Exists(item => !IsResultReference(item.Expr) && ReadsRow(item.Expr)) == true;

    private bool RepeatsRows() => _select.Distinct && _groupKeys.Count > 0 && !_groupKeys.IsSubsetOf(_results);

    private bool ReadsRow(Expr? expr)
    {
        if (expr == null || SqlCompilerUtilities.IsAggCall(expr) || IsGroupKey(expr))
            return false;
        if (expr.Kind is ExprKind.Column or ExprKind.Rowid)
            return true;
        return ReadsRow(expr.LeftExpr) || expr.Args?.Exists(ReadsRow) == true ||
               (expr.SubSelect != null &&
                CorrelatedReferences.Find(expr.SubSelect, _schema, _select.Ctes)?.Exists(ReadsRow) == true);
    }

    private bool IsGroupKey(Expr expr) => _groupKeys.Count > 0 && _groupKeys.Contains(StatementSerializer.ExprToSql(expr));

    private bool IsResultReference(Expr expr)
        => expr.Kind == ExprKind.Lit_Int || _results.Contains(StatementSerializer.ExprToSql(expr)) || IsResultName(expr);

    private bool IsResultName(Expr expr)
        => expr is { Kind: ExprKind.Column, TableName: null } &&
           _columns.Exists(column => SqlIdentifier.Equals(column.Alias, expr.Name));

    private List<Expr>? GroupKeys()
        => _select.GroupBy?.ConvertAll(term =>
            term.Kind == ExprKind.Lit_Int && term.IntVal >= 1 && term.IntVal <= _columns.Count
                ? AstCloner.Clone(_columns[(int)term.IntVal - 1].Expression!)
                : term);

    private void Isolate()
    {
        var source = new Select
        {
            From = _select.From,
            Where = _select.Where,
            GroupBy = GroupKeys(),
            Ctes = _select.Ctes,
            Columns = _sourceColumns,
        };
        _select.Columns = _columns.ConvertAll(column =>
        {
            ResultColumn copy = column.ShallowCopy();
            copy.Alias = StatementSerializer.ResultName(column);
            copy.Expression = Lift(column.Expression!);
            return copy;
        });
        _select.Where = _select.Having == null ? null : Lift(_select.Having);
        foreach (OrderByItem item in _select.OrderBy ?? [])
        {
            if (item.Expr.Kind != ExprKind.Lit_Int && !IsResultName(item.Expr))
                item.Expr = Lift(item.Expr);
        }

        _select.From = [new FromItem { SubSelect = source, Alias = SourceAlias }];
        _select.GroupBy = null;
        _select.Having = null;
    }

    private Expr Lift(Expr expr)
    {
        if (SqlCompilerUtilities.IsAggCall(expr) || IsGroupKey(expr) || expr.Kind is ExprKind.Column or ExprKind.Rowid)
            return Slot(expr);

        Expr copy = expr.ShallowCopy();
        copy.Args = expr.Args?.ConvertAll(Lift);
        copy.LeftExpr = expr.LeftExpr == null ? null : Lift(expr.LeftExpr);
        if (expr.SubSelect != null)
        {
            copy.SubSelect = AstCloner.Clone(expr.SubSelect);
            foreach (Expr reference in CorrelatedReferences.Find(copy.SubSelect, _schema, _select.Ctes) ?? [])
                reference.ReplaceWith(Slot(reference));
        }

        return copy;
    }

    private Expr Slot(Expr expr)
    {
        string key = StatementSerializer.ExprToSql(expr);
        if (!_slots.TryGetValue(key, out string? name))
        {
            name = SlotPrefix + _slots.Count;
            _slots.Add(key, name);
            _sourceColumns.Add(new ResultColumn { Expression = expr.ShallowCopy(), Alias = name });
        }

        return new Expr { Kind = ExprKind.Column, TableName = SourceAlias, Name = name, Collation = expr.Collation };
    }
}
