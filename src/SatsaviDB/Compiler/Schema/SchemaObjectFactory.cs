using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static class SchemaObjectFactory
{
    internal const string FtsContentSuffix = "_content";
    internal const string RTreeContentSuffix = "_rowid";

    private static List<ColumnDef>? SourceColumnDefinitions(CreateTableStmt ct, string? sql)
    {
        if (sql == null || !ct.Columns.Exists(static column => column.DefaultText != null))
            return null;
        try
        {
            return new Parser(sql).ParseOne() is CreateTableStmt parsed && parsed.Columns.Count == ct.Columns.Count
                ? parsed.Columns
                : null;
        }
        catch (SatsaviParseException)
        {
            return null;
        }
    }

    internal static TableInfo CreateTable(CreateTableStmt ct, DatabaseSchema schema, string? sql,
        RowidAliasRule rowidRule = RowidAliasRule.LegacyIntegerPrefix)
    {
        var table = new TableInfo
        {
            Name = ct.Table,
            Schema = DatabaseSchema.IsMainSchema(ct.Schema) ? "main" : ct.Schema!,
            IsView = ct.IsView,
            IsStrict = ct.Strict,
            WithoutRowid = ct.WithoutRowId,
            Sql = sql,
            RowidRule = rowidRule,
        };

        if (ct.IsView && ct.AsSelect != null)
        {
            if (!DdlCompiler.IsTempSchema(table.Schema))
                SchemaQualifier.Qualify(ct.AsSelect, table.Schema);
            else
                SchemaQualifier.QualifyBySearchOrder(ct.AsSelect, schema);
            table.ViewSql = StatementSerializer.SelectToSql(ct.AsSelect);
        }
        if (ct.AsSelect != null && ct.Columns.Count == 0)
            AddSelectColumns(table, ct.AsSelect, schema);

        List<ColumnDef>? sourceColumns = SourceColumnDefinitions(ct, sql);
        for (int i = 0; i < ct.Columns.Count; i++)
        {
            var definition = ct.Columns[i];
            string? defaultText = sourceColumns != null ? sourceColumns[i].DefaultText : definition.DefaultText;
            table.Columns.Add(new ColumnInfo
            {
                Name = definition.Name,
                TypeName = definition.TypeName,
                Index = table.Columns.Count,
                NotNull = definition.NotNull,
                NotNullConflict = definition.NotNullConflict,
                PrimaryKey = definition.PrimaryKey,
                Autoincrement = definition.Autoincrement,
                Collation = definition.Collation,
                GeneratedExpr = definition.GeneratedExpr,
                IsStored = definition.IsStored,
                IsGenerated = definition.IsGenerated,
                DefaultExpr = definition.DefaultExpr,
                DefaultValue = defaultText,
            });
        }

        if (ct.Strict)
            ValidateStrictColumnTypes(ct);

        AssignPrimaryKey(table, ct);
        if (table.WithoutRowid)
            table.PrimaryKeyColumns.ForEach(column => table.Columns[column].NotNull = true);
        int alias = RowidAliasColumn(ct, rowidRule);
        if (alias >= 0 && alias < table.Columns.Count)
            table.Columns[alias].IsRowidAlias = true;
        table.RowidConflict = alias >= 0 ? PrimaryKeyConflict(ct) : ConflictClause.None;
        table.Autoincrement = table.Columns.Exists(column => column.Autoincrement);
        AddCheckConstraints(table, ct);
        AddForeignKeys(table, ct);
        return table;
    }

    internal static List<IndexInfo> CreateAutoIndexes(
        CreateTableStmt ct, TableInfo table, bool requireColumns, IndexKeyOrder keyOrder)
    {
        var indexes = new List<IndexInfo>();
        List<string>? primaryKey = NeedsPrimaryKeyIndex(table) ? PrimaryKeyColumnNames(ct) : null;
        bool declaredByColumn = ct.Columns.Exists(static column => column.PrimaryKey);

        foreach (var definition in ct.Columns)
        {
            if (definition.PrimaryKey && primaryKey is { Count: > 0 })
                AddAutoIndex(indexes, ct.Table, table, primaryKey, requireColumns, isPrimaryKey: true, keyOrder,
                    PrimaryKeyConflict(ct));
            if (definition.Unique && !definition.PrimaryKey)
                AddAutoIndex(indexes, ct.Table, table, new[] { definition.Name }, requireColumns, isPrimaryKey: false, keyOrder,
                    definition.UniqueConflict);
        }

        foreach (var constraint in ct.Constraints)
        {
            if (constraint.Type == TableConstraint.Kind.PrimaryKey && !declaredByColumn && primaryKey is { Count: > 0 })
                AddAutoIndex(indexes, ct.Table, table, primaryKey, requireColumns, isPrimaryKey: true, keyOrder,
                    PrimaryKeyConflict(ct), constraint.Collations);
            if (constraint.Type == TableConstraint.Kind.Unique && constraint.Columns.Count > 0)
                AddAutoIndex(indexes, ct.Table, table, constraint.Columns, requireColumns, isPrimaryKey: false, keyOrder,
                    constraint.Conflict, constraint.Collations);
        }

        return indexes;
    }

    internal static int RowidAliasColumn(TableInfo table)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.Columns[i].IsRowidAlias)
                return i;
        }

        return -1;
    }

    internal static RowidAliasRule RowidRuleForNewTable(CreateTableStmt ct)
        => !ct.IsView && !ct.WithoutRowId &&
           RowidAliasColumn(ct, RowidAliasRule.LegacyIntegerPrefix) != RowidAliasColumn(ct, RowidAliasRule.IntegerPrimaryKey)
            ? RowidAliasRule.IntegerPrimaryKey
            : RowidAliasRule.LegacyIntegerPrefix;

    internal static void MarkLegacyRowidAlias(TableInfo table)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (!table.Columns[i].PrimaryKey)
                continue;
            table.Columns[i].IsRowidAlias = HasLegacyIntegerType(table.Columns[i].TypeName);
            return;
        }
    }

    private static int RowidAliasColumn(CreateTableStmt ct, RowidAliasRule rule)
    {
        if (ct.IsView)
            return -1;
        if (rule == RowidAliasRule.LegacyIntegerPrefix || ct.WithoutRowId)
            return LegacyRowidAliasColumn(ct);

        for (int i = 0; i < ct.Columns.Count; i++)
        {
            if (ct.Columns[i].PrimaryKey)
                return IsIntegerType(ct.Columns[i]) && !ct.Columns[i].PrimaryKeyDescending ? i : -1;
        }

        foreach (var constraint in ct.Constraints)
        {
            if (constraint.Type != TableConstraint.Kind.PrimaryKey)
                continue;
            if (constraint.Columns.Count != 1)
                return -1;
            int column = ct.Columns.FindIndex(definition =>
                SqlIdentifier.Equals(definition.Name, constraint.Columns[0]));
            return column >= 0 && IsIntegerType(ct.Columns[column]) ? column : -1;
        }

        return -1;
    }

    private static int LegacyRowidAliasColumn(CreateTableStmt ct)
    {
        for (int i = 0; i < ct.Columns.Count; i++)
        {
            if (ct.Columns[i].PrimaryKey)
                return HasLegacyIntegerType(ct.Columns[i].TypeName) ? i : -1;
        }

        return -1;
    }

    private static bool HasLegacyIntegerType(string? typeName)
        => (typeName ?? "").StartsWith("INT", StringComparison.OrdinalIgnoreCase);

    private static bool IsIntegerType(ColumnDef definition)
        => !definition.TypeHasArguments &&
           SqlIdentifier.Equals(definition.TypeName?.Trim(), "INTEGER");

    internal static bool NeedsPrimaryKeyIndex(TableInfo table)
        => (table.PkColumnIndex >= 0 || table.PrimaryKeyColumns.Count > 0) && RowidAliasColumn(table) < 0;

    private static List<string> PrimaryKeyColumnNames(CreateTableStmt ct)
    {
        foreach (var definition in ct.Columns)
        {
            if (definition.PrimaryKey)
                return new List<string> { definition.Name };
        }

        foreach (var constraint in ct.Constraints)
        {
            if (constraint.Type == TableConstraint.Kind.PrimaryKey && constraint.Columns.Count > 0)
                return new List<string>(constraint.Columns);
        }

        return new List<string>();
    }

    private static void AddAutoIndex(
        List<IndexInfo> indexes,
        string tableName,
        TableInfo table,
        IReadOnlyList<string> columns,
        bool requireColumns,
        bool isPrimaryKey,
        IndexKeyOrder keyOrder,
        ConflictClause conflict,
        IReadOnlyList<string?>? collations = null)
    {
        foreach (string column in columns)
        {
            if (table.ColumnIndex(column) >= 0)
                continue;
            if (requireColumns)
                throw new SatsaviException($"no such column: {column}", ResultCode.Error);
            return;
        }

        var index = CreateAutoIndex(tableName, table, columns, keyOrder, collations);
        index.IsPrimaryKey = isPrimaryKey;
        index.Conflict = conflict;
        IndexInfo? declared = indexes.Find(existing => SqlIdentifier.Equals(existing.Name, index.Name));
        if (declared == null)
        {
            indexes.Add(index);
            return;
        }

        if (declared.Conflict == ConflictClause.None)
            declared.Conflict = conflict;
        else if (conflict != ConflictClause.None && conflict != declared.Conflict)
            throw new SatsaviException("conflicting ON CONFLICT clauses specified", ResultCode.Error);
    }

    private static ConflictClause PrimaryKeyConflict(CreateTableStmt ct)
    {
        foreach (var definition in ct.Columns)
        {
            if (definition.PrimaryKey)
                return definition.PkConflict;
        }

        foreach (var constraint in ct.Constraints)
        {
            if (constraint.Type == TableConstraint.Kind.PrimaryKey)
                return constraint.Conflict;
        }

        return ConflictClause.None;
    }

    internal static TriggerInfo CreateTrigger(CreateTriggerStmt ct, string? sql, string schema = "main",
        string? tableSchema = null)
    {
        string fixedSchema = DatabaseSchema.IsMainSchema(schema) ? "main" : schema;
        if (!DdlCompiler.IsTempSchema(fixedSchema))
        {
            SchemaQualifier.QualifyExpression(ct.When, fixedSchema);
            foreach (var statement in ct.Body)
                SchemaQualifier.Qualify(statement, fixedSchema);
        }
        return new TriggerInfo
        {
            Name = ct.Name,
            Schema = fixedSchema,
            TableSchema = DatabaseSchema.IsMainSchema(tableSchema ?? fixedSchema) ? "main" : tableSchema ?? fixedSchema,
            Timing = ct.Timing,
            Event = ct.Event,
            Table = ct.Table,
            When = ct.When,
            Body = ct.Body,
            UpdateCols = ct.UpdateCols,
            Sql = sql,
        };
    }

    internal static TableInfo? CreateVirtualTable(CreateVirtualTableStmt cvt, string? sql)
    {
        var arguments = new List<string>(cvt.ModuleArgs.Count);
        foreach (string argument in cvt.ModuleArgs)
        {
            if (argument.Length > 0)
                arguments.Add(argument);
        }

        TableInfo? table = cvt.ModuleName switch
        {
            "fts5" => CreateFtsTable(cvt.Name, arguments),
            "fts5vocab" => CreateFtsVocabularyTable(cvt.Name, arguments),
            "rtree" or "rtree_i32" => CreateRTreeTable(cvt.Name, arguments),
            _ => null,
        };
        if (table != null)
        {
            table.Schema = cvt.Schema ?? "main";
            table.Sql = sql;
            UseQualifiedContentTable(table);
        }

        return table;
    }

    private static void UseQualifiedContentTable(TableInfo table)
    {
        if (table.ContentTable == null)
            return;
        string contentKey = DatabaseSchema.QualifiedKey(table.Schema, table.ContentTable);
        if (table.FtsIndex != null)
            table.FtsIndex.ContentTable = contentKey;
        if (table.RTreeIndex != null)
            table.RTreeIndex.ContentTable = contentKey;
    }

    internal static string ContentTableSql(string contentTable, int contentColumnCount)
    {
        var sql = new System.Text.StringBuilder("CREATE TABLE ");
        sql.Append(SchemaSqlRewriter.QuoteIdentifier(contentTable)).Append("(id INTEGER PRIMARY KEY");
        for (int i = 0; i < contentColumnCount; i++)
            sql.Append(", c").Append(i);
        sql.Append(')');
        return sql.ToString();
    }

    private static TableInfo CreateFtsTable(string tableName, List<string> moduleArguments)
    {
        FtsOptions options = FtsOptions.Parse(tableName, moduleArguments, strict: false);
        var table = new TableInfo
        {
            Name = tableName,
            IsFts5 = true,
            ContentTable = tableName + FtsContentSuffix,
        };
        table.Columns.Add(new ColumnInfo { Name = tableName, TypeName = "TEXT" });
        foreach (string column in options.Columns)
            table.Columns.Add(new ColumnInfo { Name = column, Index = table.Columns.Count });
        table.FtsIndex = new FtsIndex
        {
            ContentColumns = options.Columns,
            UnindexedColumns = options.UnindexedColumns,
            Tokenizer = options.Tokenizer,
            ContentTable = table.ContentTable,
        };
        return table;
    }

    private static TableInfo CreateFtsVocabularyTable(string tableName, List<string> moduleArguments)
    {
        string source = moduleArguments.Count > 0
            ? moduleArguments[0].Trim().Trim('\'', '"')
            : string.Empty;
        var table = new TableInfo
        {
            Name = tableName,
            IsFts5Vocab = true,
            Fts5VocabSource = source,
        };
        table.Columns.Add(new ColumnInfo { Name = "term", TypeName = "TEXT", Index = 0 });
        table.Columns.Add(new ColumnInfo { Name = "doc", TypeName = "INTEGER", Index = 1 });
        table.Columns.Add(new ColumnInfo { Name = "cnt", TypeName = "INTEGER", Index = 2 });
        return table;
    }

    private static TableInfo CreateRTreeTable(string tableName, List<string> moduleArguments)
    {
        var columnNames = new List<string>(moduleArguments.Count);
        foreach (string argument in moduleArguments)
            columnNames.Add(argument.Trim().Trim('\'', '"'));

        var table = new TableInfo
        {
            Name = tableName,
            IsRTree = true,
            ContentTable = tableName + RTreeContentSuffix,
        };
        for (int i = 0; i < columnNames.Count; i++)
        {
            table.Columns.Add(new ColumnInfo
            {
                Name = columnNames[i],
                TypeName = i == 0 ? "INTEGER" : "REAL",
                PrimaryKey = i == 0,
                IsRowidAlias = i == 0,
                Index = i,
            });
        }

        var index = new RTreeIndex { ContentTable = table.ContentTable };
        if (columnNames.Count > 0)
            index.IdColumn = columnNames[0];
        index.CoordColumns = columnNames.Count > 1
            ? columnNames.GetRange(1, columnNames.Count - 1)
            : new List<string>();
        table.RTreeIndex = index;
        table.PkColumnIndex = 0;
        return table;
    }

    private static IndexInfo CreateAutoIndex(
        string tableName, TableInfo table, IReadOnlyList<string> columns, IndexKeyOrder keyOrder,
        IReadOnlyList<string?>? collations)
    {
        var index = new IndexInfo
        {
            TableName = tableName,
            Unique = true,
            IsAutoIndex = true,
        };
        string name = $"satsavi_autoindex_{tableName}_{string.Join("_", columns)}";
        foreach (string? collation in collations ?? [])
            name += collation == null ? "" : "_" + collation.ToLowerInvariant();
        index.AssignName(table.Schema, name);
        index.UseKeyOrder(keyOrder);
        for (int i = 0; i < columns.Count; i++)
            index.TryAddIndexedColumn(table, AutoIndexColumn(columns[i], collations?[i]));

        return index;
    }

    private static IndexedColumn AutoIndexColumn(string columnName, string? collation)
        => new() { Collation = collation, Expr = new Expr { Kind = ExprKind.Column, Name = columnName } };

    private static void AddSelectColumns(TableInfo table, Select select, DatabaseSchema schema)
    {
        foreach (var resultColumn in select.Columns)
        {
            if (resultColumn.IsStar || resultColumn.Expression?.Kind == ExprKind.Star)
            {
                foreach (var from in select.From)
                {
                    var source = from.TableName == null || DerivedTableColumns.FindCte(select.Ctes, from.TableName) != null
                        ? null
                        : schema.FindTable(from.TableName, from.SchemaName ?? "main");
                    if (source == null)
                    {
                        foreach (string name in DerivedTableColumns.SourceColumns(from, schema, select.Ctes) ?? [])
                            table.Columns.Add(new ColumnInfo { Name = name, Index = table.Columns.Count });
                        continue;
                    }

                    foreach (var sourceColumn in source.Columns)
                    {
                        table.Columns.Add(new ColumnInfo
                        {
                            Name = sourceColumn.Name,
                            TypeName = sourceColumn.TypeName,
                            Index = table.Columns.Count,
                        });
                    }
                }
            }
            else
            {
                string name = resultColumn.Alias ?? resultColumn.Expression?.Name ?? $"col{table.Columns.Count}";
                table.Columns.Add(new ColumnInfo { Name = name, Index = table.Columns.Count });
            }
        }

        var names = new List<string>(table.Columns.Count);
        foreach (var column in table.Columns)
            names.Add(column.Name);
        names = DerivedTableColumns.UniqueNames(names);
        for (int i = 0; i < names.Count; i++)
            table.Columns[i].Name = names[i];
    }

    private static void ValidateStrictColumnTypes(CreateTableStmt ct)
    {
        foreach (var definition in ct.Columns)
        {
            if (definition.IsGenerated)
                continue;
            if (!IsStrictType(definition.TypeName))
                throw new SatsaviException(
                    definition.TypeName == null
                        ? $"missing datatype for {ct.Table}.{definition.Name}"
                        : $"unknown datatype for {ct.Table}.{definition.Name}: \"{definition.TypeName}\"",
                    ResultCode.Error);
        }
    }

    private static bool IsStrictType(string? typeName)
    {
        if (typeName == null)
            return false;
        string type = typeName.ToUpperInvariant().Trim();
        int parenthesis = type.IndexOf('(');
        if (parenthesis >= 0)
            type = type[..parenthesis].Trim();
        return type is "INT" or "INTEGER" or "REAL" or "TEXT" or "BLOB" or "ANY";
    }

    private static void AssignPrimaryKey(TableInfo table, CreateTableStmt ct)
    {
        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (table.Columns[i].PrimaryKey)
            {
                table.PkColumnIndex = i;
                table.PrimaryKeyColumns.Add(i);
                return;
            }
        }

        foreach (var constraint in ct.Constraints)
        {
            if (constraint.Type == TableConstraint.Kind.PrimaryKey && constraint.Columns.Count > 0)
            {
                table.PkColumnIndex = table.ColumnIndex(constraint.Columns[0]);
                foreach (string column in constraint.Columns)
                    table.PrimaryKeyColumns.Add(table.ColumnIndex(column));
                return;
            }
        }
    }

    internal static void UseCheckNamesFromSource(TableInfo table, string sql)
    {
        if (table.CheckExprs.Count == 0 || new Parser(sql).ParseOne() is not CreateTableStmt source)
            return;
        var names = new List<string?>(table.CheckExprs.Count);
        foreach (var definition in source.Columns)
        {
            if (definition.CheckExpr != null)
                names.Add(definition.CheckExpr.Alias ?? definition.CheckText);
        }

        foreach (var constraint in source.Constraints)
        {
            if (constraint.Type == TableConstraint.Kind.Check && constraint.CheckExpr != null)
                names.Add(constraint.CheckExpr.Alias ?? constraint.CheckText);
        }

        if (names.Count == table.CheckExprs.Count)
            table.CheckNames = names;
    }

    private static void AddCheck(TableInfo table, Expr check, string? sourceText)
    {
        table.CheckExprs.Add(check);
        table.CheckNames.Add(check.Alias ?? (string.IsNullOrEmpty(sourceText) ? null : sourceText));
    }

    private static void AddCheckConstraints(TableInfo table, CreateTableStmt ct)
    {
        foreach (var definition in ct.Columns)
        {
            if (definition.CheckExpr != null)
                AddCheck(table, definition.CheckExpr, definition.CheckText);
        }

        foreach (var constraint in ct.Constraints)
        {
            if (constraint.Type == TableConstraint.Kind.Check && constraint.CheckExpr != null)
                AddCheck(table, constraint.CheckExpr, constraint.CheckText);
        }
    }

    private static void AddForeignKeys(TableInfo table, CreateTableStmt ct)
    {
        foreach (var definition in ct.Columns)
        {
            if (definition.FkTable == null)
                continue;
            var foreignKey = new ForeignKeyInfo
            {
                ParentTable = definition.FkTable,
                OnDelete = definition.FkOnDelete,
                OnUpdate = definition.FkOnUpdate,
                Deferrable = definition.FkDeferrable,
                InitiallyDeferred = definition.FkInitiallyDeferred,
            };
            foreignKey.ChildColumns.Add(table.ColumnIndex(definition.Name));
            if (definition.FkColumn != null)
                foreignKey.ParentColumns.Add(definition.FkColumn);
            table.ForeignKeys.Add(foreignKey);
        }

        foreach (var constraint in ct.Constraints)
        {
            if (constraint.Type != TableConstraint.Kind.ForeignKey || constraint.FkTable == null)
                continue;
            var foreignKey = new ForeignKeyInfo
            {
                ParentTable = constraint.FkTable,
                OnDelete = constraint.FkOnDelete,
                OnUpdate = constraint.FkOnUpdate,
                Deferrable = constraint.FkDeferrable,
                InitiallyDeferred = constraint.FkInitiallyDeferred,
            };
            foreach (string column in constraint.Columns)
                foreignKey.ChildColumns.Add(table.ColumnIndex(column));
            if (constraint.FkColumns != null)
                foreignKey.ParentColumns.AddRange(constraint.FkColumns);
            table.ForeignKeys.Add(foreignKey);
        }
    }
}
