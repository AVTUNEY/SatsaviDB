namespace SatsaviDB.Compiler;

internal sealed class SchemaQualifier
{
    private readonly Func<string, string?> _schemaOf;
    private readonly bool _bindQualifiedColumns;
    private DatabaseSchema? _ensureTemp;
    private readonly List<string> _ctes = new();
    private readonly List<List<FromItem>> _scopes = new();

    private SchemaQualifier(Func<string, string?> schemaOf, bool bindQualifiedColumns)
    {
        _schemaOf = schemaOf;
        _bindQualifiedColumns = bindQualifiedColumns;
    }

    internal static void Qualify(Statement statement, string schema)
        => new SchemaQualifier(_ => schema, bindQualifiedColumns: false).Visit(statement);

    internal static void QualifyExpression(Expr? expression, string schema)
        => new SchemaQualifier(_ => schema, bindQualifiedColumns: false).VisitExpr(expression);

    internal static void QualifyBySearchOrder(Select select, DatabaseSchema schema)
        => new SchemaQualifier(name => NonMain(schema.SearchSchemaOf(name)), bindQualifiedColumns: false)
            .VisitSelect(select);

    internal static void ResolveSearchOrder(Statement statement, DatabaseSchema schema)
    {
        bool mentionsTemp = statement.OriginalSql?.Contains(DatabaseSchema.TempSchemaName,
            StringComparison.OrdinalIgnoreCase) == true;
        if (schema.AttachedSchemaNames.Count == 0 && !statement.HasSchemaQualifiedColumns && !mentionsTemp)
            return;
        var qualifier = new SchemaQualifier(name => schema.SearchSchemaOf(name), bindQualifiedColumns: true)
        {
            _ensureTemp = mentionsTemp && !schema.HasSchema(DatabaseSchema.TempSchemaName) ? schema : null,
        };
        if (qualifier._ensureTemp != null)
            EnsureTempWhenReferenced(statement, schema);
        switch (statement)
        {
            case CreateTableStmt { IsView: false, AsSelect: { } select }:
                qualifier.VisitSelect(select);
                break;
            case CreateTableStmt:
            case CreateTriggerStmt:
            case CreateIndexStmt:
                break;
            case ExplainStmt explain:
                ResolveSearchOrder(explain.Inner, schema);
                break;
            case DropTableStmt drop:
                drop.Schema ??= NonMain(schema.SearchSchemaOf(drop.Table));
                break;
            case DropIndexStmt drop:
                drop.Schema ??= NonMain(schema.SearchSchemaOfIndex(drop.Index));
                break;
            case DropTriggerStmt drop:
                drop.Schema ??= NonMain(schema.SearchSchemaOfTrigger(drop.Name));
                break;
            case AlterTableStmt alter:
                alter.Schema ??= NonMain(schema.SearchSchemaOf(alter.Table));
                break;
            case ReindexStmt reindex when reindex.Target != null:
                reindex.Schema ??= NonMain(schema.SearchSchemaOf(reindex.Target) ??
                    schema.SearchSchemaOfIndex(reindex.Target));
                break;
            case PragmaStmt pragma:
                ResolvePragmaTarget(pragma, schema);
                break;
            default:
                qualifier.Visit(statement);
                break;
        }
    }

    private static string? NonMain(string? schemaName)
        => DatabaseSchema.IsMainSchema(schemaName) ? null : schemaName;

    private static void EnsureTempWhenReferenced(Statement statement, DatabaseSchema schema)
    {
        string? target = statement switch
        {
            DropTableStmt drop => drop.Schema,
            DropIndexStmt drop => drop.Schema,
            DropTriggerStmt drop => drop.Schema,
            AlterTableStmt alter => alter.Schema,
            ReindexStmt reindex => reindex.Schema,
            PragmaStmt pragma => pragma.Schema,
            CreateIndexStmt index => index.Schema,
            _ => null,
        };
        if (DdlCompiler.IsTempSchema(target))
            schema.EnsureTempSchema();
    }

    private void EnsureTempFor(string? schemaName, string tableName)
    {
        if (_ensureTemp == null)
            return;
        if (DdlCompiler.IsTempSchema(schemaName) ||
            (schemaName == null && string.Equals(tableName, SchemaTableNames.TempMaster, StringComparison.OrdinalIgnoreCase)))
        {
            _ensureTemp.EnsureTempSchema();
            _ensureTemp = null;
        }
    }

    private static void ResolvePragmaTarget(PragmaStmt pragma, DatabaseSchema schema)
    {
        if (pragma.Schema != null || pragma.Value is not { Kind: ExprKind.Lit_String or ExprKind.Column } value)
            return;
        string? target = value.Kind == ExprKind.Lit_String ? value.StrVal : value.Name;
        if (target == null)
            return;
        pragma.Schema = pragma.Name.ToLowerInvariant() switch
        {
            "table_info" or "table_xinfo" or "index_list" or "foreign_key_list" => NonMain(schema.SearchSchemaOf(target)),
            "index_info" or "index_xinfo" => NonMain(schema.SearchSchemaOfIndex(target)),
            _ => null,
        };
    }

    private void Visit(Statement statement)
    {
        switch (statement)
        {
            case Select select:
                VisitSelect(select);
                break;
            case InsertStmt insert:
                VisitInsert(insert);
                break;
            case UpdateStmt update:
                VisitUpdate(update);
                break;
            case DeleteStmt delete:
                VisitDelete(delete);
                break;
        }
    }

    private string? TargetSchema(string? current, string table)
    {
        EnsureTempFor(current, table);
        if (current != null)
            return current;
        string? resolved = _schemaOf(table);
        return _bindQualifiedColumns && DatabaseSchema.IsMainSchema(resolved) ? null : resolved;
    }

    private void VisitInsert(InsertStmt insert)
    {
        int mark = AddCtes(insert.Ctes);
        insert.Schema = TargetSchema(insert.Schema, insert.Table);
        VisitSelect(insert.SelectSource);
        PushScope(TargetItem(insert.Table, insert.Schema, null), null);
        if (insert.Values != null)
        {
            foreach (var row in insert.Values)
                VisitExprs(row);
        }
        VisitExpr(insert.UpsertConflictWhere);
        VisitExpr(insert.UpsertDoUpdateWhere);
        if (insert.UpsertSetClauses != null)
        {
            foreach (var (_, value) in insert.UpsertSetClauses)
                VisitExpr(value);
        }
        VisitResultColumns(insert.Returning);
        PopScope();
        _ctes.RemoveRange(mark, _ctes.Count - mark);
    }

    private void VisitUpdate(UpdateStmt update)
    {
        int mark = AddCtes(update.Ctes);
        update.Schema = TargetSchema(update.Schema, update.Table);
        QualifyFromItems(update.From);
        PushScope(TargetItem(update.Table, update.Schema, update.Alias), update.From);
        VisitFromExpressions(update.From);
        foreach (var (_, value) in update.Sets)
            VisitExpr(value);
        VisitExpr(update.Where);
        VisitOrderBy(update.OrderBy);
        VisitExpr(update.Limit);
        VisitExpr(update.Offset);
        VisitResultColumns(update.Returning);
        PopScope();
        _ctes.RemoveRange(mark, _ctes.Count - mark);
    }

    private void VisitDelete(DeleteStmt delete)
    {
        int mark = AddCtes(delete.Ctes);
        delete.Schema = TargetSchema(delete.Schema, delete.Table);
        PushScope(TargetItem(delete.Table, delete.Schema, null), null);
        VisitExpr(delete.Where);
        VisitOrderBy(delete.OrderBy);
        VisitExpr(delete.Limit);
        VisitExpr(delete.Offset);
        VisitResultColumns(delete.Returning);
        PopScope();
        _ctes.RemoveRange(mark, _ctes.Count - mark);
    }

    private static FromItem TargetItem(string table, string? schema, string? alias)
        => new() { TableName = table, SchemaName = schema, Alias = alias };

    private void VisitSelect(Select? select)
    {
        if (select == null)
            return;
        int mark = _ctes.Count;
        for (var current = select; current != null; current = current.Prior)
        {
            if (current.Ctes != null)
            {
                foreach (var cte in current.Ctes)
                    _ctes.Add(cte.Name);
            }
        }
        for (var current = select; current != null; current = current.Prior)
        {
            if (current.Ctes != null)
            {
                foreach (var cte in current.Ctes)
                    VisitSelect(cte.Body);
            }
            QualifyFromItems(current.From);
            DisambiguateSameNamedTables(current.From);
            PushScope(null, current.From);
            VisitFromExpressions(current.From);
            VisitResultColumns(current.Columns);
            VisitExpr(current.Where);
            VisitExprs(current.GroupBy);
            VisitExpr(current.Having);
            VisitOrderBy(current.OrderBy);
            VisitExpr(current.Limit);
            VisitExpr(current.Offset);
            if (current.WindowDefs != null)
            {
                foreach (var (_, spec) in current.WindowDefs)
                    VisitWindow(spec);
            }
            PopScope();
        }
        _ctes.RemoveRange(mark, _ctes.Count - mark);
    }

    private int AddCtes(List<CteDefinition>? definitions)
    {
        int mark = _ctes.Count;
        if (definitions == null)
            return mark;
        foreach (var cte in definitions)
            _ctes.Add(cte.Name);
        foreach (var cte in definitions)
            VisitSelect(cte.Body);
        return mark;
    }

    private void QualifyFromItems(List<FromItem>? items)
    {
        if (items == null)
            return;
        foreach (var item in items)
        {
            if (item.TableName != null && item.SubSelect == null && item.FuncName == null &&
                item.ValuesList == null && !IsCte(item.TableName))
                item.SchemaName = TargetSchema(item.SchemaName, item.TableName);
            VisitSelect(item.SubSelect);
        }
    }

    private void VisitFromExpressions(List<FromItem>? items)
    {
        if (items == null)
            return;
        foreach (var item in items)
        {
            VisitExpr(item.JoinOn);
            VisitExprs(item.FuncArgs);
            if (item.ValuesList != null)
            {
                foreach (var row in item.ValuesList)
                    VisitExprs(row);
            }
        }
    }

    private void DisambiguateSameNamedTables(List<FromItem>? items)
    {
        if (!_bindQualifiedColumns || items == null || items.Count < 2)
            return;
        for (int i = 0; i < items.Count; i++)
        {
            FromItem item = items[i];
            if (!IsPlainTable(item))
                continue;
            for (int j = i + 1; j < items.Count; j++)
            {
                FromItem other = items[j];
                if (!IsPlainTable(other) ||
                    !string.Equals(item.TableName, other.TableName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(EffectiveSchema(item), EffectiveSchema(other), StringComparison.OrdinalIgnoreCase))
                    continue;
                item.Alias ??= SyntheticAlias(item);
                other.Alias ??= SyntheticAlias(other);
            }
        }
    }

    private static bool IsPlainTable(FromItem item)
        => item.TableName != null && item.SubSelect == null && item.FuncName == null && item.ValuesList == null &&
           (item.Alias == null || IsSyntheticAlias(item));

    private static string EffectiveSchema(FromItem item) => item.SchemaName ?? "main";

    private static string SyntheticAlias(FromItem item) => EffectiveSchema(item) + "." + item.TableName;

    private static bool IsSyntheticAlias(FromItem item)
        => string.Equals(item.Alias, SyntheticAlias(item), StringComparison.Ordinal);

    private bool IsCte(string name)
    {
        foreach (string cte in _ctes)
        {
            if (string.Equals(cte, name, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void PushScope(FromItem? target, List<FromItem>? items)
    {
        if (!_bindQualifiedColumns)
            return;
        var scope = new List<FromItem>();
        if (target != null)
            scope.Add(target);
        if (items != null)
            scope.AddRange(items);
        _scopes.Add(scope);
    }

    private void PopScope()
    {
        if (_bindQualifiedColumns)
            _scopes.RemoveAt(_scopes.Count - 1);
    }

    private void BindQualifiedColumn(Expr expression)
    {
        string schemaName = expression.SchemaName!;
        string table = expression.TableName!;
        for (int s = _scopes.Count - 1; s >= 0; s--)
        {
            foreach (FromItem item in _scopes[s])
            {
                if (item.TableName == null || item.SubSelect != null ||
                    !string.Equals(item.TableName, table, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(EffectiveSchema(item), DatabaseSchema.IsMainSchema(schemaName) ? "main" : schemaName,
                        StringComparison.OrdinalIgnoreCase) ||
                    (item.Alias != null && !IsSyntheticAlias(item) &&
                     !string.Equals(item.Alias, item.TableName, StringComparison.OrdinalIgnoreCase)))
                    continue;
                expression.TableName = item.Alias ?? item.TableName;
                expression.SchemaName = null;
                return;
            }
        }
        throw new SatsaviException($"no such column: {schemaName}.{table}.{expression.Name}", ResultCode.Error);
    }

    private void VisitResultColumns(List<ResultColumn>? columns)
    {
        if (columns == null)
            return;
        foreach (var column in columns)
            VisitExpr(column.Expression);
    }

    private void VisitOrderBy(List<OrderByItem>? items)
    {
        if (items == null)
            return;
        foreach (var item in items)
            VisitExpr(item.Expr);
    }

    private void VisitWindow(WindowSpec? spec)
    {
        if (spec == null)
            return;
        VisitExprs(spec.PartitionBy);
        VisitOrderBy(spec.OrderBy);
        VisitExpr(spec.FrameStartOffset);
        VisitExpr(spec.FrameEndOffset);
    }

    private void VisitExprs(List<Expr>? expressions)
    {
        if (expressions == null)
            return;
        foreach (var expression in expressions)
            VisitExpr(expression);
    }

    private void VisitExpr(Expr? expression)
    {
        if (expression == null)
            return;
        if (_bindQualifiedColumns && expression.SchemaName != null && expression.TableName != null &&
            expression.Kind == ExprKind.Column)
            BindQualifiedColumn(expression);
        VisitSelect(expression.SubSelect);
        VisitExprs(expression.Args);
        VisitExpr(expression.LeftExpr);
        VisitExpr(expression.Filter);
        VisitWindow(expression.Over);
    }
}
