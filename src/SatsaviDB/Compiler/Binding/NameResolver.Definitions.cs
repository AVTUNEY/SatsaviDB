using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class NameResolver
{
    private HashSet<TableInfo>? _viewsBeingRead;

    internal static void CheckTableDefinition(TableInfo table, DatabaseSchema schema)
    {
        var resolver = new NameResolver(schema, reportErrors: true);
        foreach (Expr check in table.CheckExprs)
        {
            DefinitionRules.CheckExpression(check, "CHECK constraints");
            var scope = new Scope(null);
            scope.Sources.Add(TableSource(table.Name, table));
            resolver.ResolveExpr(AstCloner.Clone(check), scope, allowAliases: false);
        }

        foreach (ColumnInfo column in table.Columns)
        {
            CheckDefault(column);
            if (column.GeneratedExpr == null)
                continue;
            var scope = new Scope(null);
            scope.Sources.Add(TableSource(table.Name, table));
            resolver.ResolveExpr(AstCloner.Clone(column.GeneratedExpr), scope, allowAliases: false);
        }
    }

    internal static void CheckDefault(ColumnInfo column)
    {
        if (column.DefaultExpr is { } value && !IsConstant(value))
            throw new SatsaviException($"default value of column [{column.Name}] is not constant");
    }

    private void CheckViewDefinition(TableInfo view)
    {
        if (!_reportErrors)
            return;
        _viewsBeingRead ??= new HashSet<TableInfo>();
        if (!_viewsBeingRead.Add(view))
            throw new SatsaviException($"view {view.Name} is circularly defined");
        Select body = new Parser(view.ViewSql!).ParseSelect();
        if (body.Ctes is [{ ColumnNames: { } names } named] && SqlIdentifier.Equals(named.Name, view.Name + Parser.ViewColumnsSuffix) &&
            SuppliedColumns(named.Body, new Scope(null)) is { } supplied && supplied != names.Count)
            throw new SatsaviException($"expected {names.Count} columns for '{view.Name}' but got {supplied}");
        new NameResolver(_schema, reportErrors: true) { _viewsBeingRead = _viewsBeingRead }.ResolveSelect(body, null);
        _viewsBeingRead.Remove(view);
    }

    private void CheckCommonTableColumns(CteDefinition cte, Scope scope)
    {
        if (_reportErrors && cte.ColumnNames is { Count: > 0 } names &&
            SuppliedColumns(cte.Body, scope) is { } supplied && supplied != names.Count)
            throw new SatsaviException($"table {cte.Name} has {supplied} values for {names.Count} columns");
    }

    private int? SuppliedColumns(Select body, Scope scope)
    {
        Scope inner = WithCteNames(body.Ctes, scope);
        Select first = body;
        while (first.Prior != null)
            first = first.Prior;

        int count = 0;
        foreach (ResultColumn column in first.Columns)
        {
            if (!column.IsStar && column.TableStar == null && column.Expression?.Kind != ExprKind.Star)
            {
                count++;
                continue;
            }

            var expanded = new List<string>();
            if (!TryExpandStar(first, column.TableStar ?? column.Expression?.TableName, inner, null, expanded))
                return null;
            count += expanded.Count;
        }

        return count;
    }

    private static bool IsConstant(Expr? expr)
        => expr == null || (expr.Kind is not (ExprKind.Column or ExprKind.Rowid) && expr.SubSelect == null &&
                            IsConstant(expr.LeftExpr) && expr.Args?.TrueForAll(IsConstant) != false);
}
