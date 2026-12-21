using System;
using System.Collections.Generic;
using SatsaviDB.Functions;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal sealed partial class NameResolver
{
    private readonly DatabaseSchema _schema;
    private readonly bool _reportErrors;

    private NameResolver(DatabaseSchema schema, bool reportErrors)
    {
        _schema = schema;
        _reportErrors = reportErrors;
    }

    public static void Resolve(Statement statement, DatabaseSchema schema, bool reportErrors = true)
        => new NameResolver(schema, reportErrors).ResolveStatement(statement);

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
            case CreateTableStmt { AsSelect: not null } create when create.IsView:
                new NameResolver(_schema, reportErrors: false).ResolveSelect(create.AsSelect, root);
                break;
            case CreateTableStmt { AsSelect: not null } create:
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
        scope.Sources.Add(new Source("new", table.Columns, table.HasRowid, qualifiedOnly: true) { Table = table.Table });
        scope.Sources.Add(new Source("old", table.Columns, table.HasRowid, qualifiedOnly: true) { Table = table.Table });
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

        RecordCompoundOrderUses(root);
    }

    private Scope WithCtes(List<CteDefinition>? ctes, Scope? parent)
    {
        var scope = new Scope(parent);
        if (ctes == null)
            return scope;

        foreach (CteDefinition cte in ctes)
        {
            if (scope.Ctes.ContainsKey(cte.Name))
                Fail($"duplicate WITH table name: {cte.Name}");
            scope.Ctes[cte.Name] = cte;
            ResolveSelect(cte.Body, scope);
            CheckCommonTableColumns(cte, scope);
        }
        return scope;
    }

    private void ResolveSimpleSelect(Select select, Scope parent, bool resolveOrderBy)
    {
        FtsMatchTarget.RewriteTableFunctionCalls(select, _schema);
        FtsAuxiliaryFunctions.Bind(select, _schema);
        var scope = new Scope(parent);
        NameUnnamedSubqueries(select.From);
        foreach (FromItem item in select.From)
            scope.Sources.Add(BuildFromSource(item, scope, parent));

        RewriteJoinConstraints(select.From, scope.Sources);
        CheckStars(select);
        ExpandStarOverCoalescedJoins(select, scope.Sources);
        ExpandStarOverFtsTables(select, parent);

        foreach (ResultColumn column in select.Columns)
        {
            if (column.Expression != null && !column.IsStar)
                ResolveExpr(column.Expression, scope, allowAliases: false);
            if (column.Alias != null)
                scope.Aliases.TryAdd(column.Alias, column.Expression);
        }

        foreach (FromItem item in select.From)
            ResolveExpr(item.JoinOn, scope, allowAliases: true);
        if (_reportErrors)
            JoinConditionOrder.Check(select, _schema);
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

        WindowSpecResolver.Resolve(select);
        if (_reportErrors)
        {
            AggregatePlacement.Check(select);
            CheckOrderByAggregates(select, resolveOrderBy);
        }
        if (resolveOrderBy)
            OuterAggregates.Separate(select, _schema);
    }

    private static void CheckOrderByAggregates(Select select, bool resolveOrderBy)
    {
        if (!resolveOrderBy || select.OrderBy == null || select.GroupBy is { Count: > 0 } ||
            SqlCompilerUtilities.ContainsAggCall(select.Having))
            return;
        foreach (ResultColumn column in select.Columns)
        {
            if (SqlCompilerUtilities.ContainsAggCall(column.Expression))
                return;
        }

        var calls = new List<Expr>();
        foreach (OrderByItem item in select.OrderBy)
            SqlCompilerUtilities.CollectAggCalls(item.Expr, calls);
        if (calls.Count > 0)
            throw new SatsaviException($"misuse of aggregate: {SpellingOf(calls[0])}()");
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
            return new Source(item.Alias, OutputColumns(item.SubSelect, parent), hasRowid: false) { IsDerived = true };
        }

        ReadAsTableFunction(item, parent);
        if (item.TableName == null)
        {
            if (item.FuncName != null && !TableFunctions.IsKnown(item.FuncName))
                Fail(item.SchemaName == null
                    ? $"no such table: {item.FuncName}"
                    : $"no such table: {item.SchemaName}.{item.FuncName}");
            return Source.Open(item.Alias ?? item.FuncName);
        }

        string bindingName = item.Alias ?? item.TableName;
        if (item.SchemaName == null && parent.FindCte(item.TableName) is { } cte)
            return new Source(bindingName, CteColumns(cte, parent), hasRowid: false) { IsDerived = true };

        TableInfo? table = _schema.FindTable(item.TableName, item.SchemaName ?? "main");
        if (item.IndexedBy != null && table != null &&
            !_schema.IndexesForTable(table).Any(index => SqlIdentifier.Equals(index.Name, item.IndexedBy)))
            Fail($"no such index: {item.IndexedBy}");
        if (table is { IsView: true, ViewSql: not null })
            CheckViewDefinition(table);
        return table is { IsView: true }
            ? new Source(bindingName, DerivedTableColumns.SourceColumns(item, _schema, null), hasRowid: false) { IsDerived = true }
            : TableSource(bindingName, table);
    }

    private Source TargetSource(string bindingName, TableInfo? table)
        => table is { IsView: true }
            ? new Source(bindingName, DerivedTableColumns.SourceColumns(new FromItem { TableName = table.Name, SchemaName = table.Schema }, _schema, null), hasRowid: true)
            : TableSource(bindingName, table);

    private static Source TableSource(string bindingName, TableInfo? table)
    {
        if (table == null || table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab || table.Columns.Count == 0)
            return Source.Open(bindingName);

        var columns = new List<string>(table.Columns.Count);
        foreach (ColumnInfo column in table.Columns)
            columns.Add(column.Name);
        string? rowidColumn = table.WithoutRowid ? null : table.Columns.Find(QueryPlanningHelpers.IsIntegerPrimaryKey)?.Name;
        return new Source(bindingName, columns, hasRowid: !table.WithoutRowid) { RowidColumn = rowidColumn, Table = table };
    }

    private static void NameUnnamedSubqueries(List<FromItem> from)
    {
        for (int i = 0; i < from.Count; i++)
        {
            if (from[i].Alias == null && from[i].TableName == null && from[i].FuncName == null)
                from[i].Alias = $"(subquery-{i + 1})";
        }
    }

    private void RewriteJoinConstraints(List<FromItem> from, List<Source> sources)
    {
        for (int i = 1; i < from.Count; i++)
        {
            FromItem item = from[i];
            Source right = sources[i];
            List<string>? shared = item.JoinUsing;
            if (shared == null && (item.Join & JoinType.Natural) != 0)
                shared = NaturalJoinColumns(sources, i);
            if (shared == null)
                continue;

            Expr? condition = null;
            foreach (string name in shared)
            {
                Source? left = FindUsingPartner(sources, i, name);
                if (left == null || (right.Columns != null && !right.HasColumn(name)))
                {
                    Fail($"cannot join using column {name} - column not present in both tables");
                    return;
                }
                if (left.Name == null || right.Name == null)
                    return;

                right.CoalescedPartners[name] = left;
                condition = And(condition, Equal(ColumnRef(left.Name, name), ColumnRef(right.Name, name)));
            }

            right.CoalescesWithCoalesce = (item.Join & (JoinType.Right | JoinType.Full)) != 0;
            item.JoinOn = And(item.JoinOn, condition);
            item.JoinUsing = null;
            JoinType join = item.Join & ~JoinType.Natural;
            item.Join = join == JoinType.None ? JoinType.Inner : join;
        }
    }

    private static List<string>? NaturalJoinColumns(List<Source> sources, int rightIndex)
    {
        Source right = sources[rightIndex];
        if (right.Columns == null)
            return null;
        var shared = new List<string>();
        foreach (string name in right.Columns)
        {
            for (int left = 0; left < rightIndex; left++)
            {
                if (sources[left].Columns == null)
                    return null;
                if (sources[left].HasColumn(name))
                {
                    shared.Add(name);
                    break;
                }
            }
        }
        return shared;
    }

    private static Source? FindUsingPartner(List<Source> sources, int rightIndex, string name)
    {
        Source? open = null;
        for (int left = 0; left < rightIndex; left++)
        {
            Source source = sources[left];
            if (source.Columns == null)
                open ??= source;
            else if (source.HasColumn(name) && !source.CoalescedPartners.ContainsKey(name))
                return source;
        }
        return open;
    }

    private void CheckStars(Select select)
    {
        foreach (ResultColumn column in select.Columns)
        {
            if (IsStarColumn(column, out string? qualifier) && qualifier != null &&
                !select.From.Exists(item => SqlIdentifier.Equals(item.Alias ?? item.TableName ?? item.FuncName, qualifier)))
                Fail($"no such table: {qualifier}");
        }
    }

    private static void ExpandStarOverCoalescedJoins(Select select, List<Source> sources)
    {
        bool coalesced = false;
        foreach (Source source in sources)
        {
            if (source.Columns == null || source.Name == null)
                return;
            coalesced |= source.CoalescedPartners.Count > 0;
        }
        if (!coalesced)
            return;

        var expanded = new List<ResultColumn>(select.Columns.Count);
        foreach (ResultColumn column in select.Columns)
        {
            bool bareStar = column.IsStar ||
                (column.Expression?.Kind == ExprKind.Star && column.Expression.TableName == null && column.TableStar == null);
            if (!bareStar)
            {
                expanded.Add(column);
                continue;
            }

            foreach (Source source in sources)
            {
                foreach (string name in source.Columns!)
                {
                    if (source.CoalescedPartners.ContainsKey(name))
                        continue;
                    expanded.Add(new ResultColumn { Expression = ColumnRef(source.Name, name), Alias = name });
                }
            }
        }
        select.Columns = expanded;
    }

    private static Expr ColumnRef(string? table, string name)
        => new() { Kind = ExprKind.Column, TableName = table, Name = name };

    private static Expr Equal(Expr left, Expr right)
        => new() { Kind = ExprKind.Binary, Name = "=", Args = new List<Expr> { left, right } };

    private static Expr And(Expr? left, Expr? right)
    {
        if (left == null)
            return right!;
        if (right == null)
            return left;
        return new Expr { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { left, right } };
    }

    private List<string>? CteColumns(CteDefinition cte, Scope scope)
    {
        if (cte.ColumnNames is { Count: > 0 })
            return DerivedTableColumns.UniqueNames(cte.ColumnNames);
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
        return DerivedTableColumns.UniqueNames(names);
    }

    private bool TryExpandStar(Select select, string? qualifier, Scope scope, CteDefinition? self, List<string> names)
    {
        foreach (FromItem item in select.From)
        {
            string? bindingName = item.Alias ?? item.TableName;
            if (qualifier != null && !SqlIdentifier.Equals(bindingName, qualifier))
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
        Source target = TargetSource(insert.Alias ?? insert.Table, table);
        if (table is { IsFts5: true })
            BindFtsInsertColumns(insert, table);

        if (insert.Columns != null && target.Columns != null)
        {
            foreach (string column in insert.Columns)
            {
                if (!target.HasColumn(column) && !(target.HasRowid && IsRowidAlias(column)))
                    Fail($"table {insert.Table} has no column named {column}");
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
        foreach (UpsertClause clause in insert.Upserts)
        {
            ResolveExprs(clause.Target, targetScope, allowAliases: false);
            ResolveExpr(clause.TargetWhere, targetScope, allowAliases: false);
            if (clause.Sets == null)
                continue;
            var upsertScope = new Scope(scope);
            upsertScope.Sources.Add(target);
            upsertScope.Sources.Add(new Source("excluded", target.Columns, target.HasRowid, qualifiedOnly: true) { Table = target.Table });
            foreach ((string column, Expr value) in clause.Sets)
            {
                EnsureSetColumn(target, column);
                ResolveExpr(value, upsertScope, allowAliases: false);
            }
            ResolveExpr(clause.Where, upsertScope, allowAliases: false);
        }

        ResolveReturning(insert.Returning, ReturningScope(scope, insert.Table, insert.Schema));
    }

    private void ResolveUpdate(UpdateStmt update, Scope? root)
    {
        Scope parent = WithCtes(update.Ctes, root);
        var scope = new Scope(parent);
        Source target = TargetSource(update.Alias ?? update.Table, _schema.FindTable(update.Table, update.Schema ?? "main"));
        scope.Sources.Add(target);
        if (update.From != null)
        {
            NameUnnamedSubqueries(update.From);
            foreach (FromItem item in update.From)
                scope.Sources.Add(BuildFromSource(item, scope, parent));
            RewriteJoinConstraints(update.From, scope.Sources.GetRange(1, update.From.Count));
            foreach (FromItem item in update.From)
                ResolveExpr(item.JoinOn, scope, allowAliases: false);
        }

        foreach ((string column, Expr value) in update.Sets)
        {
            EnsureSetColumn(target, column);
            ResolveExpr(value, scope, allowAliases: false);
            OuterAggregates.Reject(value, scope.Sources.Select(static source => source.Name));
        }

        ResolveExpr(update.Where, scope, allowAliases: false);
        OuterAggregates.Reject(update.Where, scope.Sources.Select(static source => source.Name));
        if (update.OrderBy != null)
        {
            foreach (OrderByItem item in update.OrderBy)
                ResolveExpr(item.Expr, scope, allowAliases: false);
        }
        ResolveReturning(update.Returning, ReturningScope(parent, update.Table, update.Schema));
    }

    private void ResolveDelete(DeleteStmt delete, Scope? root)
    {
        Scope parent = WithCtes(delete.Ctes, root);
        var scope = new Scope(parent);
        scope.Sources.Add(TargetSource(delete.Alias ?? delete.Table, _schema.FindTable(delete.Table, delete.Schema ?? "main")));
        ResolveExpr(delete.Where, scope, allowAliases: false);
        OuterAggregates.Reject(delete.Where, scope.Sources.Select(static source => source.Name));
        if (delete.OrderBy != null)
        {
            foreach (OrderByItem item in delete.OrderBy)
                ResolveExpr(item.Expr, scope, allowAliases: false);
        }
        ResolveReturning(delete.Returning, ReturningScope(parent, delete.Table, delete.Schema));
    }

    private void EnsureSetColumn(Source target, string column)
    {
        if (target.Columns != null && !target.HasColumn(column) && !(target.HasRowid && IsRowidAlias(column)))
            Fail($"no such column: {column}");
    }

    private Scope ReturningScope(Scope parent, string table, string? schema)
    {
        var scope = new Scope(parent);
        scope.Sources.Add(TargetSource(table, _schema.FindTable(table, schema ?? "main")));
        return scope;
    }

    private void ResolveReturning(List<ResultColumn>? returning, Scope scope)
    {
        if (returning == null)
            return;
        foreach (ResultColumn column in returning)
        {
            if (column.Expression == null || column.IsStar)
                continue;
            ResolveExpr(column.Expression, scope, allowAliases: false);
            AggregatePlacement.RejectAggregates(column.Expression, static name => $"misuse of aggregate function {name}()");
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
        if (_reportErrors)
            KnownCollations.Require(expr.Collation);

        switch (expr.Kind)
        {
            case ExprKind.Column:
                ResolveColumn(expr, scope, allowAliases);
                return;
            case ExprKind.Rowid:
                if (expr.TableName == null && HasRealRowidColumn(scope))
                {
                    expr.Kind = ExprKind.Column;
                    expr.Name = "rowid";
                    ResolveColumn(expr, scope, allowAliases);
                }
                else if (expr.TableName == null)
                {
                    ResolveUnqualifiedRowid(expr, scope);
                }
                return;
            case ExprKind.Exists:
                ResolveSubquery(expr.SubSelect!, scope, allowAliases);
                return;
            case ExprKind.Subquery:
            case ExprKind.In_Select:
                ResolveExprs(expr.Args, scope, allowAliases);
                ResolveSubquery(expr.SubSelect!, scope, allowAliases);
                RequireSingleColumn(expr.SubSelect!, scope);
                return;
            case ExprKind.Function:
                CheckFunctionCall(expr);
                if (expr.Over == null && expr.Name != null &&
                    FunctionRegistry.ScalarOverloadOfAggregate(expr.Name, expr.Args?.Count ?? 0) is { } scalarName)
                    expr.Name = scalarName.ToUpperInvariant();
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

    private void ResolveSubquery(Select subquery, Scope scope, bool allowAliases)
    {
        bool aliasesVisible = scope.AliasesVisible;
        scope.AliasesVisible = allowAliases;
        ResolveSelect(subquery, scope);
        scope.AliasesVisible = aliasesVisible;
    }

    private void RequireSingleColumn(Select subquery, Scope scope)
    {
        int columnCount = SuppliedColumns(subquery, scope) ?? 1;
        if (columnCount != 1)
            Fail($"sub-select returns {columnCount} columns - expected 1");
    }

    private static Scope WithCteNames(List<CteDefinition>? ctes, Scope parent)
    {
        if (ctes == null)
            return parent;
        var scope = new Scope(parent);
        foreach (CteDefinition cte in ctes)
            scope.Ctes[cte.Name] = cte;
        return scope;
    }

    private void CheckFunctionCall(Expr call)
    {
        if (!_reportErrors || call.Name == null)
            return;

        string name = call.Name.ToLowerInvariant();
        string spelling = SpellingOf(call);
        switch (FunctionRegistry.CheckCall(name, call.Args?.Count ?? 0, call.Over != null))
        {
            case FunctionCallCheck.NoSuchFunction:
                throw new SatsaviException($"no such function: {spelling}");
            case FunctionCallCheck.WrongArgumentCount:
                throw new SatsaviException($"wrong number of arguments to function {spelling}()");
            case FunctionCallCheck.WindowFunctionWithoutOver:
                throw new SatsaviException($"misuse of window function {spelling}()");
            case FunctionCallCheck.NotAWindowFunction:
                throw new SatsaviException($"{spelling}() may not be used as a window function");
        }

        if (call.Over != null && call.Filter != null && FunctionRegistry.IsBuiltInWindowFunction(name))
            throw new SatsaviException("FILTER clause may only be used with aggregate window functions");

        if (call.Distinct && call.Over != null)
            throw new SatsaviException("DISTINCT is not supported for window functions");

        if (call.Distinct && call.Args?.Count != 1 && SqlCompilerUtilities.AggNames.Contains(name))
            throw new SatsaviException("DISTINCT aggregates must have exactly one argument");

        if (name == "likelihood" && call.Args is { Count: 2 } && !IsProbabilityLiteral(call.Args[1]))
            throw new SatsaviException($"second argument to {spelling}() must be a constant between 0.0 and 1.0");
    }

    private static string SpellingOf(Expr call) => (call as FunctionCallExpr)?.Spelling ?? call.Name!.ToLowerInvariant();

    private static bool IsProbabilityLiteral(Expr argument)
        => argument.Kind == ExprKind.Lit_Float && !double.IsNegative(argument.FloatVal) && argument.FloatVal <= 1.0;

    private static bool HasRealRowidColumn(Scope scope)
    {
        for (Scope? current = scope; current != null; current = current.Parent)
        {
            foreach (Source source in current.Sources)
            {
                if (!source.QualifiedOnly && source.Columns != null && source.HasColumn("rowid"))
                    return true;
            }
        }

        return false;
    }

    private void ResolveColumn(Expr expr, Scope scope, bool allowAliases)
    {
        string name = expr.Name ?? string.Empty;
        if (expr.TableName != null)
        {
            ResolveQualifiedColumn(expr, name, scope);
            return;
        }

        for (Scope? current = scope; current != null; current = current.Parent)
        {
            int matches = 0;
            bool open = false;
            Source? rowidSource = null;
            int rowidSources = 0;
            Source? coalescing = null;
            Source? owner = null;
            foreach (Source source in current.Sources)
            {
                if (source.QualifiedOnly)
                    continue;
                if (source.Columns == null)
                {
                    open = true;
                    continue;
                }
                if (source.CoalescedPartners.ContainsKey(name))
                    coalescing ??= source;
                else if (source.HasColumn(name))
                {
                    matches++;
                    owner = source;
                }
                if (source.HasRowid)
                {
                    rowidSource ??= source;
                    rowidSources++;
                }
            }

            if (matches > 1)
            {
                Fail($"ambiguous column name: {name}");
                return;
            }
            if (matches == 1 && coalescing != null)
            {
                QualifyCoalescedReference(expr, coalescing, name);
                return;
            }
            if (matches == 1 && !open)
            {
                RecordColumnUse(expr, owner!);
                QualifyReference(expr, owner!, current, scope);
            }
            if (matches == 1 || open)
                return;
            if (rowidSources > 0 && IsRowidAlias(name))
            {
                if (rowidSources > 1)
                {
                    Fail($"ambiguous column name: {name}");
                }
                else
                {
                    NameRowidColumn(expr, rowidSource!);
                    QualifyReference(expr, rowidSource!, current, scope);
                }
                return;
            }
            if ((current == scope ? allowAliases : current.AliasesVisible) &&
                current.Aliases.TryGetValue(name, out Expr? aliased) &&
                (current == scope || CanReadInside(aliased, scope, current)))
            {
                if (aliased != null)
                    ReplaceAlias(expr, aliased);
                return;
            }
        }

        if (!_reportErrors)
            return;

        if (expr.DoubleQuoted)
        {
            expr.Kind = ExprKind.Lit_String;
            expr.StrVal = name;
            expr.Name = null;
            return;
        }

        throw NoSuchColumn(name);
    }

    private void ResolveUnqualifiedRowid(Expr expr, Scope scope)
    {
        for (Scope? current = scope; current != null; current = current.Parent)
        {
            Source? owner = null;
            foreach (Source source in current.Sources)
            {
                if (!source.HasRowid || source.QualifiedOnly)
                    continue;
                if (owner != null)
                {
                    Fail($"ambiguous column name: {expr.Name ?? "rowid"}");
                    return;
                }
                owner = source;
            }

            if (owner == null)
                continue;
            NameRowidColumn(expr, owner);
            QualifyReference(expr, owner, current, scope);
            return;
        }

        Fail($"no such column: {expr.Name ?? "rowid"}");
    }

    private static void NameRowidColumn(Expr expr, Source source)
    {
        if (source.RowidColumn == null)
            return;
        expr.Kind = ExprKind.Column;
        expr.Name = source.RowidColumn;
    }

    private static void QualifyReference(Expr expr, Source owner, Scope owning, Scope reading)
    {
        if (owner.Name == null)
            return;
        for (Scope? current = reading; current != null; current = current.Parent)
        {
            foreach (Source source in current.Sources)
            {
                if (source != owner && SqlIdentifier.Equals(source.Name, owner.Name))
                    return;
            }
            if (current == owning)
                break;
        }

        expr.TableName = owner.Name;
    }

    private static bool CanReadInside(Expr? aliased, Scope reading, Scope owning)
    {
        if (aliased == null)
            return true;
        if (aliased.SubSelect != null || aliased.Over != null || aliased.Kind == ExprKind.Rowid ||
            SqlCompilerUtilities.ContainsAggCall(aliased))
            return false;
        if (aliased.Kind == ExprKind.Column)
        {
            if (aliased.TableName == null)
                return false;
            for (Scope? current = reading; current != null && current != owning; current = current.Parent)
            {
                if (current.Sources.Exists(source => SqlIdentifier.Equals(source.Name, aliased.TableName)))
                    return false;
            }
        }

        return CanReadInside(aliased.LeftExpr, reading, owning) &&
               (aliased.Args == null || aliased.Args.TrueForAll(part => CanReadInside(part, reading, owning)));
    }

    private static void ReplaceAlias(Expr reference, Expr aliased)
    {
        string? collation = reference.Collation;
        reference.ReplaceWith(AstCloner.Clone(aliased));
        reference.Collation = collation ?? reference.Collation;
    }

    private static void QualifyCoalescedReference(Expr expr, Source right, string name)
    {
        Source left = right.CoalescedPartners[name];
        if (!right.CoalescesWithCoalesce)
        {
            expr.TableName = left.Name;
            return;
        }

        expr.Kind = ExprKind.Function;
        expr.Name = "COALESCE";
        expr.TableName = null;
        expr.Args = new List<Expr> { ColumnRef(left.Name, name), ColumnRef(right.Name, name) };
    }

    private void ResolveQualifiedColumn(Expr expr, string name, Scope scope)
    {
        string qualifier = expr.TableName!;
        for (Scope? current = scope; current != null; current = current.Parent)
        {
            Source? owner = null;
            foreach (Source source in current.Sources)
            {
                if (!SqlIdentifier.Equals(source.Name, qualifier) ||
                    (source.Columns != null && !source.HasColumn(name) && !(source.HasRowid && IsRowidAlias(name))))
                    continue;
                if (owner != null && !source.CoalescedPartners.ContainsKey(name))
                {
                    Fail($"ambiguous column name: {qualifier}.{name}");
                    return;
                }
                owner ??= source;
            }

            if (owner == null)
                continue;
            if (owner.Columns != null && !owner.HasColumn(name))
                NameRowidColumn(expr, owner);
            else
                RecordColumnUse(expr, owner);
            return;
        }

        Fail($"no such column: {qualifier}.{name}");
    }

    private void Fail(string message)
    {
        if (_reportErrors)
            throw new SatsaviException(message);
    }

    private static bool IsBareAliasReference(Expr expr, Scope scope)
        => expr.Kind == ExprKind.Column && expr.TableName == null && expr.Name != null && scope.Aliases.ContainsKey(expr.Name);

    private static bool IsRowidAlias(string name)
        => SqlIdentifier.Equals(name, "rowid") ||
           SqlIdentifier.Equals(name, "oid") ||
           SqlIdentifier.Equals(name, "_rowid_");

    private static SatsaviException NoSuchColumn(string name) => new($"no such column: {name}");

    private sealed class Scope
    {
        public Scope(Scope? parent)
        {
            Parent = parent;
        }

        public Scope? Parent { get; }

        public List<Source> Sources { get; } = new();

        public Dictionary<string, Expr?> Aliases { get; } = new(SqlIdentifier.Comparer);

        public bool AliasesVisible { get; set; }

        public Dictionary<string, CteDefinition> Ctes { get; } = new(SqlIdentifier.Comparer);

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

        public string? RowidColumn { get; init; }

        public bool IsDerived { get; init; }

        public TableInfo? Table { get; init; }

        public Dictionary<string, Source> CoalescedPartners { get; } = new(SqlIdentifier.Comparer);

        public bool CoalescesWithCoalesce { get; set; }

        public static Source Open(string? name) => new(name, null, hasRowid: true);

        public bool HasColumn(string name)
        {
            if (Columns == null)
                return false;
            foreach (string column in Columns)
            {
                if (SqlIdentifier.Equals(column, name))
                    return true;
            }
            return false;
        }
    }
}
