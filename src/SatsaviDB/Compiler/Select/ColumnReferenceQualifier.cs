using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed class ColumnReferenceQualifier
{
    private readonly DatabaseSchema _schema;
    private readonly List<Scope> _scopes = new();
    private readonly List<CteDefinition> _ctes = new();

    private ColumnReferenceQualifier(DatabaseSchema schema)
    {
        _schema = schema;
    }

    public static bool TryQualify(Select select, DatabaseSchema schema)
        => new ColumnReferenceQualifier(schema).QualifySelect(select);

    private bool QualifySelect(Select select)
    {
        if (select.Prior != null)
            return false;
        if (select.Ctes != null)
        {
            foreach (var cte in select.Ctes)
            {
                _ctes.Add(cte);
            }
        }

        foreach (var item in select.From)
        {
            if (item.SubSelect != null || item.FuncArgs is { Count: > 0 } || item.JoinedItems != null || item.JoinUsing != null)
                return false;
        }

        if (!TryReadScope(select, out var scope))
            return false;
        _scopes.Add(scope);
        bool qualified = QualifyClauses(select);
        _scopes.RemoveAt(_scopes.Count - 1);
        return qualified;
    }

    private bool TryReadScope(Select select, out Scope scope)
    {
        scope = new Scope();
        foreach (var item in select.From)
        {
            string? name = item.Alias ?? item.TableName ?? item.FuncName;
            var columns = DerivedTableColumns.SourceColumns(item, _schema, _ctes);
            if (name == null || columns == null)
                return false;
            scope.Sources.Add((name, columns, HasRowid(item)));
        }
        return true;
    }

    private bool HasRowid(FromItem item)
    {
        if (item.TableName == null || _ctes.Exists(cte => SqlIdentifier.Equals(cte.Name, item.TableName)))
            return false;
        var table = _schema.FindTable(item.TableName, item.SchemaName ?? "main");
        return table is { IsView: false, WithoutRowid: false };
    }

    private bool QualifyClauses(Select select)
    {
        var aliases = new HashSet<string>(SqlIdentifier.Comparer);
        foreach (var item in select.From)
        {
            if (!Qualify(item.JoinOn))
                return false;
        }

        foreach (var column in select.Columns)
        {
            if (column.Alias != null)
                aliases.Add(column.Alias);
            if (column.Expression != null && !column.IsStar && !Qualify(column.Expression))
                return false;
        }

        return Qualify(select.Where) && QualifyAll(select.GroupBy) && Qualify(select.Having) &&
               QualifyOrder(select.OrderBy, aliases) && Qualify(select.Limit) && Qualify(select.Offset) &&
               select.WindowDefs is not { Count: > 0 };
    }

    private bool QualifyOrder(List<OrderByItem>? order, HashSet<string>? aliases)
    {
        if (order == null)
            return true;
        foreach (var item in order)
        {
            bool namesResult = aliases != null && item.Expr is { Kind: ExprKind.Column, TableName: null, Name: { } name } && aliases.Contains(name);
            if (!namesResult && !Qualify(item.Expr))
                return false;
        }
        return true;
    }

    private bool QualifyAll(List<Expr>? expressions)
    {
        if (expressions == null)
            return true;
        foreach (var expression in expressions)
        {
            if (!Qualify(expression))
                return false;
        }
        return true;
    }

    private bool Qualify(Expr? expr)
    {
        if (expr == null)
            return true;
        if (expr.Kind is ExprKind.Column or ExprKind.Rowid && string.IsNullOrEmpty(expr.TableName))
            return QualifyReference(expr);
        if (expr.SubSelect != null && !QualifySelect(expr.SubSelect))
            return false;
        return QualifyAll(expr.Args) && Qualify(expr.LeftExpr) && Qualify(expr.Filter) && QualifyWindow(expr.Over);
    }

    private bool QualifyWindow(WindowSpec? window)
        => window == null ||
           (QualifyAll(window.PartitionBy) && QualifyOrder(window.OrderBy, null) && Qualify(window.FrameStartOffset) && Qualify(window.FrameEndOffset));

    private bool QualifyReference(Expr expr)
    {
        for (int i = _scopes.Count - 1; i >= 0; i--)
        {
            string? owner = null;
            foreach (var source in _scopes[i].Sources)
            {
                bool matches = expr.Kind == ExprKind.Rowid
                    ? source.HasRowid
                    : source.Columns.Exists(column => SqlIdentifier.Equals(column, expr.Name));
                if (!matches)
                    continue;
                if (owner != null)
                    return false;
                owner = source.Name;
            }

            if (owner == null)
                continue;
            expr.TableName = owner;
            return true;
        }

        return false;
    }

    private sealed class Scope
    {
        public List<(string Name, List<string> Columns, bool HasRowid)> Sources { get; } = new();
    }
}
