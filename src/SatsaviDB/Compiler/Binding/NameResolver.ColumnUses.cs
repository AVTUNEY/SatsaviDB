using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class NameResolver
{
    private TableInfo? _tableOfInterest;
    private string? _columnOfInterest;
    private HashSet<int>? _positions;

    internal static HashSet<int> FindColumnUses(Statement definition, TableInfo table, string column, DatabaseSchema schema)
    {
        var resolver = new NameResolver(schema, reportErrors: false)
        {
            _tableOfInterest = table,
            _columnOfInterest = column,
            _positions = new HashSet<int>(),
        };
        resolver.ResolveDefinition(definition);
        return resolver._positions;
    }

    private void ResolveDefinition(Statement definition)
    {
        if (definition is CreateTableStmt { AsSelect: { } body })
        {
            ResolveSelect(body, null);
            return;
        }

        if (definition is not CreateTriggerStmt trigger)
            return;
        TableInfo? outerTable = _schema.TriggerTableInfo;
        _schema.TriggerTableInfo = _schema.FindTable(trigger.Table, trigger.TableSchema ?? trigger.Schema ?? "main");
        try
        {
            if (trigger.When != null && TriggerScope() is { } scope)
                ResolveExpr(trigger.When, scope, allowAliases: false);
            foreach (Statement statement in trigger.Body)
                ResolveStatement(statement);
        }
        finally
        {
            _schema.TriggerTableInfo = outerTable;
        }
    }

    private void RecordColumnUse(Expr reference, Source owner)
    {
        if (_positions != null && reference.Position > 0 && ReferenceEquals(owner.Table, _tableOfInterest) &&
            SqlIdentifier.Equals(reference.Name, _columnOfInterest))
            _positions.Add(reference.Position);
    }

    private void RecordCompoundOrderUses(Select root)
    {
        if (_positions == null || root.OrderBy == null)
            return;
        foreach (OrderByItem item in root.OrderBy)
        {
            if (item.Expr.Kind == ExprKind.Column && FindCompoundColumn(root, item.Expr) is { } column &&
                _positions.Contains(column.Position))
                _positions.Add(item.Expr.Position);
        }
    }

    private static Expr? FindCompoundColumn(Select? branch, Expr term)
    {
        if (branch == null)
            return null;
        if (FindCompoundColumn(branch.Prior, term) is { } earlier)
            return earlier;
        return branch.Columns.Find(column => SqlIdentifier.Equals(
            column.Alias ?? (column.Expression?.Kind == ExprKind.Column ? column.Expression.Name : null), term.Name))?.Expression;
    }
}
