using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal sealed class NameResolver
{
    private readonly DatabaseSchema _schema;

    private NameResolver(DatabaseSchema schema)
    {
        _schema = schema;
    }

    public static void Resolve(Statement statement, DatabaseSchema schema)
        => new NameResolver(schema).ResolveStatement(statement);

    private void ResolveStatement(Statement statement)
    {
        Scope? root = TriggerScope();
        switch (statement)
        {
            case Select select:
                ResolveSelect(select, root);
                break;
            case InsertStmt insert:
                ResolveInsert(insert, root);
                break;
            case UpdateStmt update:
                ResolveUpdate(update, root);
                break;
            case DeleteStmt delete:
                ResolveDelete(delete, root);
                break;
            case CreateTableStmt { AsSelect: not null, IsView: false } create:
                ResolveSelect(create.AsSelect, root);
                break;
            case ExplainStmt explain when explain.Inner != null:
                ResolveStatement(explain.Inner);
                break;
        }
    }

    private Scope? TriggerScope()
    {
        if (_schema.TriggerTableInfo == null)
            return null;
        Source table = TableSource("new", _schema.TriggerTableInfo);
        var scope = new Scope(null);
        scope.Sources.Add(new Source("new", table.Columns, table.HasRowid, qualifiedOnly: true));
        scope.Sources.Add(new Source("old", table.Columns, table.HasRowid, qualifiedOnly: true));
        return scope;
    }

    private void ResolveSelect(Select root, Scope? parent)
    {
        Scope cteScope = WithCtes(root.Ctes, parent);
        if (root.Prior == null)
        {
            ResolveSimpleSelect(root, cteScope, resolveOrderBy: true);
            return;
        }

        for (Select? branch = root; branch != null; branch = branch.Prior)
        {
            Scope branchScope = branch.Ctes != null && branch != root ? WithCtes(branch.Ctes, cteScope) : cteScope;
            ResolveSimpleSelect(branch, branchScope, resolveOrderBy: false);
        }
    }

    private Scope WithCtes(List<CteDefinition>? ctes, Scope? parent)
    {
        var scope = new Scope(parent);
        if (ctes == null)
            return scope;

        foreach (CteDefinition cte in ctes)
        {
            scope.Ctes[cte.Name] = cte;
            ResolveSelect(cte.Body, scope);
        }
        return scope;
    }

    private void ResolveSimpleSelect(Select select, Scope parent, bool resolveOrderBy)
    {
        var scope = new Scope(parent);
        foreach (FromItem item in select.From)
            scope.Sources.Add(BuildFromSource(item, scope, parent));

        ApplyJoinCoalescing(select.From, scope.Sources);

        foreach (FromItem item in select.From)
        {
            if (item.JoinOn != null)
                ResolveExpr(item.JoinOn, scope, allowAliases: false);
        }

        foreach (ResultColumn column in select.Columns)
        {
            if (column.Expression != null && !column.IsStar)
                ResolveExpr(column.Expression, scope, allowAliases: false);
            if (column.Alias != null)
                scope.Aliases.Add(column.Alias);
        }

        ResolveExpr(select.Where, scope, allowAliases: true);
        ResolveExprs(select.GroupBy, scope, allowAliases: true);
        ResolveExpr(select.Having, scope, allowAliases: true);
        if (resolveOrderBy && select.OrderBy != null)
        {
            foreach (OrderByItem item in select.OrderBy)
            {
                if (IsBareAliasReference(item.Expr, scope))
                    continue;
                ResolveExpr(item.Expr, scope, allowAliases: true);
            }
        }

        if (select.WindowDefs != null)
        {
            foreach ((string _, WindowSpec spec) in select.WindowDefs)
                ResolveWindow(spec, scope);
        }
    }

    private Source BuildFromSource(FromItem item, Scope scope, Scope parent)
    {
        if (item.FuncArgs != null)
            ResolveExprs(item.FuncArgs, scope, allowAliases: false);
        if (item.ValuesList != null)
        {
            foreach (List<Expr> row in item.ValuesList)
                ResolveExprs(row, parent, allowAliases: false);
        }

        if (item.SubSelect != null)
        {
            ResolveSelect(item.SubSelect, parent);
            return new Source(item.Alias, OutputColumns(item.SubSelect, parent), hasRowid: true);
        }

        if (item.TableName == null)
            return Source.Open(item.Alias ?? item.FuncName);

        string bindingName = item.Alias ?? item.TableName;
        if (item.SchemaName == null && parent.FindCte(item.TableName) is { } cte)
            return new Source(bindingName, CteColumns(cte, parent), hasRowid: true);

        TableInfo? table = _schema.FindTable(item.TableName, item.SchemaName ?? "main");
        return TableSource(bindingName, table);
    }

    private static Source TableSource(string bindingName, TableInfo? table)
    {
        if (table == null || table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab || table.Columns.Count == 0)
            return Source.Open(bindingName);

        var columns = new List<string>(table.Columns.Count);
        foreach (ColumnInfo column in table.Columns)
            columns.Add(column.Name);
        return new Source(bindingName, columns, hasRowid: !table.WithoutRowid);
    }

    private static void ApplyJoinCoalescing(List<FromItem> from, List<Source> sources)
    {
        for (int i = 1; i < from.Count; i++)
        {
            Source right = sources[i];
            if (from[i].JoinUsing != null)
            {
                foreach (string name in from[i].JoinUsing!)
                    right.Coalesced.Add(name);
            }
            else if ((from[i].Join & JoinType.Natural) != 0 && right.Columns != null)
            {
                foreach (string name in right.Columns)
                {
                    for (int left = 0; left < i; left++)
                    {
                        if (sources[left].HasColumn(name))
                        {
                            right.Coalesced.Add(name);
                            break;
                        }
                    }
                }
            }
        }
    }

    private List<string>? CteColumns(CteDefinition cte, Scope scope)
    {
        if (cte.ColumnNames is { Count: > 0 })
            return cte.ColumnNames;
        Select first = cte.Body;
        while (first.Prior != null)
            first = first.Prior;
        return OutputColumns(first, scope, cte);
    }

    private List<string>? OutputColumns(Select select, Scope scope, CteDefinition? self = null)
    {
        Select first = select;
        while (first.Prior != null)
            first = first.Prior;

        var names = new List<string>(first.Columns.Count);
        foreach (ResultColumn column in first.Columns)
        {
            if (column.Alias != null)
            {
                names.Add(column.Alias);
                continue;
            }

            if (column.IsStar || column.Expression?.Kind == ExprKind.Star)
            {
                string? qualifier = column.TableStar ?? column.Expression?.TableName;
                if (!TryExpandStar(first, qualifier, scope, self, names))
                    return null;
                continue;
            }

            if (column.Expression?.Kind == ExprKind.Column && column.Expression.Name != null)
            {
                names.Add(column.Expression.Name);
                continue;
            }

            return null;
        }
        return names;
    }

    private bool TryExpandStar(Select select, string? qualifier, Scope scope, CteDefinition? self, List<string> names)
    {
        foreach (FromItem item in select.From)
        {
            string? bindingName = item.Alias ?? item.TableName;
            if (qualifier != null && !string.Equals(bindingName, qualifier, StringComparison.OrdinalIgnoreCase))
                continue;
            if (item.TableName == null || item.SchemaName != null)
                return false;

            List<string>? columns;
            if (scope.FindCte(item.TableName) is { } cte)
            {
                if (ReferenceEquals(cte, self))
                    return false;
                columns = CteColumns(cte, scope);
            }
            else
            {
                columns = TableSource(bindingName!, _schema.FindTable(item.TableName)).Columns;
            }

            if (columns == null)
                return false;
            names.AddRange(columns);
        }
        return true;
    }

    private void ResolveInsert(InsertStmt insert, Scope? root)
    {
        Scope scope = WithCtes(insert.Ctes, root);
        TableInfo? table = _schema.FindTable(insert.Table, insert.Schema ?? "main");
        Source target = TableSource(insert.Table, table);

        if (insert.Columns != null && target.Columns != null)
        {
            foreach (string column in insert.Columns)
            {
                if (!target.HasColumn(column) && !(target.HasRowid && IsRowidAlias(column)))
                    throw new SatsaviException($"table {insert.Table} has no column named {column}");
            }
        }

        if (insert.Values != null)
        {
            foreach (List<Expr> row in insert.Values)
                ResolveExprs(row, scope, allowAliases: false);
        }

        if (insert.SelectSource != null)
            ResolveSelect(insert.SelectSource, scope);

        var targetScope = new Scope(scope);
        targetScope.Sources.Add(target);
        if (insert.UpsertSetClauses != null)
        {
            var upsertScope = new Scope(scope);
            upsertScope.Sources.Add(target);
            upsertScope.Sources.Add(new Source("excluded", target.Columns, target.HasRowid, qualifiedOnly: true));
            foreach ((string column, Expr value) in insert.UpsertSetClauses)
            {
                EnsureSetColumn(target, column);
                ResolveExpr(value, upsertScope, allowAliases: false);
            }
            ResolveExpr(insert.UpsertDoUpdateWhere, upsertScope, allowAliases: false);
        }

        ResolveExpr(insert.UpsertConflictWhere, targetScope, allowAliases: false);
        ResolveReturning(insert.Returning, targetScope);
    }

    private void ResolveUpdate(UpdateStmt update, Scope? root)
    {
        Scope parent = WithCtes(update.Ctes, root);
        var scope = new Scope(parent);
        Source target = TableSource(update.Alias ?? update.Table, _schema.FindTable(update.Table, update.Schema ?? "main"));
        scope.Sources.Add(target);
        if (update.From != null)
        {
            foreach (FromItem item in update.From)
                scope.Sources.Add(BuildFromSource(item, scope, parent));
            foreach (FromItem item in update.From)
                ResolveExpr(item.JoinOn, scope, allowAliases: false);
        }

        foreach ((string column, Expr value) in update.Sets)
        {
            EnsureSetColumn(target, column);
            ResolveExpr(value, scope, allowAliases: false);
        }

        ResolveExpr(update.Where, scope, allowAliases: false);
        if (update.OrderBy != null)
        {
            foreach (OrderByItem item in update.OrderBy)
                ResolveExpr(item.Expr, scope, allowAliases: false);
        }
        ResolveReturning(update.Returning, scope);
    }

    private void ResolveDelete(DeleteStmt delete, Scope? root)
    {
        Scope parent = WithCtes(delete.Ctes, root);
        var scope = new Scope(parent);
        scope.Sources.Add(TableSource(delete.Table, _schema.FindTable(delete.Table, delete.Schema ?? "main")));
        ResolveExpr(delete.Where, scope, allowAliases: false);
        if (delete.OrderBy != null)
        {
            foreach (OrderByItem item in delete.OrderBy)
                ResolveExpr(item.Expr, scope, allowAliases: false);
        }
        ResolveReturning(delete.Returning, scope);
    }

    private static void EnsureSetColumn(Source target, string column)
    {
        if (target.Columns != null && !target.HasColumn(column) && !(target.HasRowid && IsRowidAlias(column)))
            throw NoSuchColumn(column);
    }

    private void ResolveReturning(List<ResultColumn>? returning, Scope scope)
    {
        if (returning == null)
            return;
        foreach (ResultColumn column in returning)
        {
            if (column.Expression != null && !column.IsStar)
                ResolveExpr(column.Expression, scope, allowAliases: false);
        }
    }

    private void ResolveWindow(WindowSpec? spec, Scope scope)
    {
        if (spec == null)
            return;
        ResolveExprs(spec.PartitionBy, scope, allowAliases: true);
        if (spec.OrderBy != null)
        {
            foreach (OrderByItem item in spec.OrderBy)
                ResolveExpr(item.Expr, scope, allowAliases: true);
        }
    }

    private void ResolveExprs(List<Expr>? exprs, Scope scope, bool allowAliases)
    {
        if (exprs == null)
            return;
        foreach (Expr expr in exprs)
            ResolveExpr(expr, scope, allowAliases);
    }

    private void ResolveExpr(Expr? expr, Scope scope, bool allowAliases)
    {
        if (expr == null)
            return;

        switch (expr.Kind)
        {
            case ExprKind.Column:
                ResolveColumn(expr, scope, allowAliases);
                return;
            case ExprKind.Subquery:
            case ExprKind.Exists:
                ResolveSelect(expr.SubSelect!, scope);
                return;
            case ExprKind.In_Select:
                ResolveExprs(expr.Args, scope, allowAliases);
                ResolveSelect(expr.SubSelect!, scope);
                return;
            case ExprKind.Function:
                ResolveExprs(expr.Args, scope, allowAliases);
                ResolveExpr(expr.Filter, scope, allowAliases);
                ResolveWindow(expr.Over, scope);
                return;
            case ExprKind.Case:
                ResolveExpr(expr.LeftExpr, scope, allowAliases);
                ResolveExprs(expr.Args, scope, allowAliases);
                return;
            default:
                ResolveExprs(expr.Args, scope, allowAliases);
                return;
        }
    }

    private static void ResolveColumn(Expr expr, Scope scope, bool allowAliases)
    {
        string name = expr.Name ?? string.Empty;
        if (expr.TableName != null)
        {
            ResolveQualifiedColumn(expr.TableName, name, scope);
            return;
        }

        for (Scope? current = scope; current != null; current = current.Parent)
        {
            int matches = 0;
            bool open = false;
            bool rowidSource = false;
            foreach (Source source in current.Sources)
            {
                if (source.QualifiedOnly)
                    continue;
                if (source.Columns == null)
                {
                    open = true;
                    continue;
                }
                if (source.HasColumn(name) && !source.Coalesced.Contains(name))
                    matches++;
                rowidSource |= source.HasRowid;
            }

            if (matches > 1)
                throw new SatsaviException($"ambiguous column name: {name}");
            if (matches == 1 || open || (rowidSource && IsRowidAlias(name)))
                return;
            if (allowAliases && current == scope && current.Aliases.Contains(name))
                return;
        }

        if (expr.DoubleQuoted)
        {
            expr.Kind = ExprKind.Lit_String;
            expr.StrVal = name;
            expr.Name = null;
            return;
        }

        throw NoSuchColumn(name);
    }

    private static void ResolveQualifiedColumn(string qualifier, string name, Scope scope)
    {
        for (Scope? current = scope; current != null; current = current.Parent)
        {
            foreach (Source source in current.Sources)
            {
                if (!string.Equals(source.Name, qualifier, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (source.Columns == null || source.HasColumn(name) || (source.HasRowid && IsRowidAlias(name)))
                    return;
                throw NoSuchColumn($"{qualifier}.{name}");
            }
        }

        throw NoSuchColumn($"{qualifier}.{name}");
    }

    private static bool IsBareAliasReference(Expr expr, Scope scope)
        => expr.Kind == ExprKind.Column && expr.TableName == null && expr.Name != null && scope.Aliases.Contains(expr.Name);

    private static bool IsRowidAlias(string name)
        => string.Equals(name, "rowid", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "oid", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "_rowid_", StringComparison.OrdinalIgnoreCase);

    private static SatsaviException NoSuchColumn(string name) => new($"no such column: {name}");

    private sealed class Scope
    {
        public Scope(Scope? parent)
        {
            Parent = parent;
        }

        public Scope? Parent { get; }

        public List<Source> Sources { get; } = new();

        public HashSet<string> Aliases { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Dictionary<string, CteDefinition> Ctes { get; } = new(StringComparer.OrdinalIgnoreCase);

        public CteDefinition? FindCte(string name)
        {
            for (Scope? current = this; current != null; current = current.Parent)
            {
                if (current.Ctes.TryGetValue(name, out CteDefinition? cte))
                    return cte;
            }
            return null;
        }
    }

    private sealed class Source
    {
        public Source(string? name, List<string>? columns, bool hasRowid, bool qualifiedOnly = false)
        {
            Name = name;
            Columns = columns;
            HasRowid = hasRowid;
            QualifiedOnly = qualifiedOnly;
        }

        public bool QualifiedOnly { get; }

        public string? Name { get; }

        public List<string>? Columns { get; }

        public bool HasRowid { get; }

        public HashSet<string> Coalesced { get; } = new(StringComparer.OrdinalIgnoreCase);

        public static Source Open(string? name) => new(name, null, hasRowid: true);

        public bool HasColumn(string name)
        {
            if (Columns == null)
                return false;
            foreach (string column in Columns)
            {
                if (string.Equals(column, name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}
