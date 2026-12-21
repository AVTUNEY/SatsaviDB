using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static class MetadataCompiler
{
    internal static void Compile(AnalyzeStmt ana, VdbeBuilder b, DatabaseSchema schema)
    {
        List<string> databases = AnalyzedDatabases(ana, schema);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        foreach (string database in databases)
            b.AddOp4Str(Opcode.Analyze, 0, 0, 0, database);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static List<string> AnalyzedDatabases(AnalyzeStmt ana, DatabaseSchema schema)
    {
        if (ana.Target == null)
        {
            var databases = new List<string> { "main" };
            foreach (string name in schema.AttachedSchemaNames)
            {
                if (!DdlCompiler.IsTempSchema(name))
                    databases.Add(name);
            }
            return databases;
        }

        if (ana.Schema == null)
        {
            if (DdlCompiler.IsTempSchema(ana.Target))
                return new List<string> { schema.EnsureTempSchema() };
            if (schema.HasSchema(ana.Target))
                return new List<string> { schema.CanonicalSchema(ana.Target) };
            string found = schema.SearchSchemaOfIndex(ana.Target) ?? schema.SearchSchemaOf(ana.Target)
                ?? throw new SatsaviException($"no such table: {ana.Target}", ResultCode.Error);
            return new List<string> { found };
        }

        string database = DdlCompiler.IsTempSchema(ana.Schema)
            ? schema.EnsureTempSchema()
            : schema.CanonicalSchema(ana.Schema);
        if (schema.FindIndex(ana.Target, database) == null && schema.FindTable(ana.Target, database) == null)
            throw new SatsaviException($"no such table: {ana.Schema}.{ana.Target}", ResultCode.Error);
        return new List<string> { database };
    }

    internal static void Compile(CreateVirtualTableStmt cvt, VdbeBuilder b, DatabaseSchema schema)
    {
        string targetSchema = DdlCompiler.CreationSchema(false, cvt.Schema, "table", schema);
        if (schema.FindTable(cvt.Name, targetSchema) != null)
        {
            if (!cvt.IfNotExists)
                throw new SatsaviException($"table {cvt.Name} already exists", ResultCode.Error);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        if (schema.FindIndex(cvt.Name, targetSchema) != null)
            throw new SatsaviException($"there is already an index named {cvt.Name}", ResultCode.Error);

        if (cvt.ModuleName == "fts5")
            FtsOptions.Parse(cvt.Name, cvt.ModuleArgs, strict: true);
        string sql = SchemaSqlRewriter.CatalogStatementText(cvt.OriginalSql ?? $"CREATE VIRTUAL TABLE {SchemaSqlRewriter.QuoteIdentifier(cvt.Name)} USING {cvt.ModuleName}({string.Join(", ", cvt.ModuleArgs)})");
        cvt.Schema = targetSchema;
        var table = SchemaObjectFactory.CreateVirtualTable(cvt, sql)
            ?? throw new SatsaviException($"no such module: {cvt.ModuleName}", ResultCode.Error);

        TableInfo? content = null;
        if (table.ContentTable != null)
        {
            if (schema.FindTable(table.ContentTable, targetSchema) != null ||
                schema.FindIndex(table.ContentTable, targetSchema) != null)
            {
                string shownName = table.IsRTree ? $"\"{table.ContentTable}\"" : table.ContentTable;
                throw new SatsaviException($"table {shownName} already exists", ResultCode.Error);
            }
            string contentSql = SchemaObjectFactory.ContentTableSql(table.ContentTable, table.Columns.Count - 1);
            content = new TableInfo { Name = table.ContentTable, Schema = targetSchema, Sql = contentSql, PkColumnIndex = 0 };
            content.Columns.Add(new ColumnInfo { Name = "id", TypeName = "INTEGER", PrimaryKey = true, IsRowidAlias = true, Index = 0 });
            for (int i = 1; i < table.Columns.Count; i++)
                content.Columns.Add(new ColumnInfo { Name = "c" + (i - 1), Index = i });
        }

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        CatalogWriter.InsertRow(b, 0, "table", cvt.Name, cvt.Name, 0, sql, targetSchema);
        if (content != null)
        {
            int rootReg = b.AllocReg(1);
            b.AddOp4Str(Opcode.CreateBtree, 1, rootReg, 0, SchemaRouting.TableTag(content));
            CatalogWriter.InsertRow(b, 0, "table", content.Name, content.Name, rootReg, content.Sql!, targetSchema);
        }

        CatalogWriter.EmitSchemaCookieIncrement(b, targetSchema);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);

        schema.AddTable(table);
        if (content != null)
            schema.AddTable(content);
    }

    internal static void EmitIndexRebuild(TableInfo table, IndexInfo idx, VdbeBuilder b, DatabaseSchema schema)
    {
        if (idx.RootPage <= 0)
            return;

        const int tableCursor = 0;
        const int indexCursor = 1;
        b.AllocCursor(2);
        SchemaRouting.EmitDatabaseOp(b, Opcode.Clear, idx.RootPage, 0, 0, idx.Schema);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, tableCursor, table.RootPage > 0 ? table.RootPage : 1, table);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, idx.Name);

        var ctx = new CompileContext { Builder = b, Schema = schema };
        ctx.Tables.Add((table.Name, table, tableCursor));

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, tableCursor, endLabel);
        int loopTop = b.Vdbe.NOp;

        int columnCount = idx.Columns.Count;
        int keysBase = ctx.AllocTemp(columnCount + 1);
        EmitStoredIndexKey(idx, table, tableCursor, keysBase, ctx);
        b.AddOp2(Opcode.Rowid, tableCursor, keysBase + columnCount);

        int skipInsert = -1;
        if (idx.WhereExpr != null)
        {
            int predicateReg = ctx.AllocTemp();
            ExprCompiler.Compile(idx.WhereExpr, predicateReg, ctx);
            skipInsert = b.AddOp3(Opcode.IfNot, predicateReg, 0, 0);
        }

        b.AddOp3(Opcode.IdxInsert, indexCursor, keysBase, columnCount);
        if (skipInsert >= 0)
            b.JumpHere(skipInsert);

        b.AddOp2(Opcode.Next, tableCursor, loopTop);
        b.ResolveLabel(endLabel);
    }

    internal static void EmitStoredIndexKey(IndexInfo index, TableInfo table, int tableCursor, int keysBase, CompileContext ctx)
    {
        for (int i = 0; i < index.Columns.Count; i++)
        {
            Expr? expression = i < index.ColumnExprs.Count ? index.ColumnExprs[i] : null;
            int column = index.ColumnIndexes[i];
            if (expression == null && column >= 0 && table.Columns[column] is { IsGenerated: true, IsStored: false } computed)
                expression = new Expr { Kind = ExprKind.Column, Name = computed.Name };
            if (expression != null)
                ExprCompiler.Compile(expression, keysBase + i, ctx);
            else
                ExprCompiler.EmitTableColumnRead(ctx.Builder, tableCursor, column, table, keysBase + i);
        }
    }

    internal static void Compile(ReindexStmt rei, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        if (rei.Target == null)
        {
            foreach (string schemaName in IndexedSchemasPendingUpgrade(schema))
                IndexKeyOrderUpgrade.Emit(b, schema, schemaName);
        }

        var targets = new List<(TableInfo table, IndexInfo idx)>();
        if (rei.Target != null)
        {
            var tbl = schema.FindTable(rei.Target, rei.Schema ?? "main");
            if (tbl != null)
            {
                foreach (var idx in schema.IndexesForTable(tbl))
                    targets.Add((tbl, idx));
            }
            else
            {
                var ix = schema.FindIndex(rei.Target, rei.Schema ?? "main");
                if (ix != null)
                {
                    var t2 = schema.TableOf(ix);
                    if (t2 != null) targets.Add((t2, ix));
                }
            }
        }
        else
        {
            foreach (var tbl in schema.Tables)
                foreach (var idx in schema.IndexesForTable(tbl))
                    targets.Add((tbl, idx));
        }

        foreach (var (table, idx) in targets)
            EmitIndexRebuild(table, idx, b, schema);

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void CompileVacuum(string schemaName, VdbeBuilder b, DatabaseSchema schema)
    {
        if (!schema.HasSchema(schemaName))
            throw new SatsaviException($"unknown database {schemaName}");
        b.AddOp4Str(Opcode.Vacuum, VacuumOperation.CheckOnly, 0, 0, schemaName);
        if (!DdlCompiler.IsTempSchema(schemaName))
        {
            b.AddOp3(Opcode.Transaction, 0, 1, 0);
            if (IndexKeyOrderUpgrade.IsPending(schema, schemaName) && IndexKeyOrderUpgrade.HasIndexes(schema, schemaName))
                IndexKeyOrderUpgrade.Emit(b, schema, schemaName);
            b.AddOp4Str(Opcode.Vacuum, VacuumOperation.Compact, 0, 0, schemaName);
            CatalogWriter.EmitSchemaCookieIncrement(b, schemaName);
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static List<string> IndexedSchemasPendingUpgrade(DatabaseSchema schema)
    {
        var names = new List<string>();
        if (IndexKeyOrderUpgrade.IsPending(schema, "main") && IndexKeyOrderUpgrade.HasIndexes(schema, "main"))
            names.Add("main");
        foreach (string name in schema.AttachedSchemaNames)
        {
            if (IndexKeyOrderUpgrade.IsPending(schema, name) && IndexKeyOrderUpgrade.HasIndexes(schema, name))
                names.Add(name);
        }
        return names;
    }

    internal static TableInfo MakeStubTable(string name)
        => new TableInfo { Name = name, Schema = "main", IsTransient = true };

    internal static TableInfo MakeSubSelectTableInfo(
        string alias,
        Select subSel,
        List<string>? columnNames = null,
        DatabaseSchema? schema = null,
        IReadOnlyList<CteDefinition>? visibleCtes = null)
    {
        var ti = new TableInfo { Name = alias, Schema = "main", IsTransient = true };

        var branch = subSel;
        while (branch.Prior != null) branch = branch.Prior;
        List<string>? expanded = columnNames == null && schema != null
            ? DerivedTableColumns.OutputNames(subSel, schema, visibleCtes)
            : null;
        if (expanded != null)
        {
            for (int i = 0; i < expanded.Count; i++)
                ti.Columns.Add(new ColumnInfo { Name = expanded[i], Index = i, ResultAffinity = ResultAffinities.ColumnAffinity(subSel, i, schema!, visibleCtes) });
            ApplyResultCollations(ti, subSel, schema!, visibleCtes);
            return ti;
        }

        if (columnNames is { Count: > 0 } && HasStarColumn(branch))
        {
            List<string> declared = DerivedTableColumns.UniqueNames(columnNames);
            for (int idx = 0; idx < declared.Count; idx++)
                ti.Columns.Add(new ColumnInfo { Name = declared[idx], Index = idx });
            if (schema != null)
                ApplyResultTypes(ti, subSel, schema, visibleCtes);
            return ti;
        }

        var names = new List<string>(branch.Columns.Count);
        for (int idx = 0; idx < branch.Columns.Count; idx++)
        {
            var col = branch.Columns[idx];
            names.Add((columnNames != null && idx < columnNames.Count)
                ? columnNames[idx]
                : col.Alias ?? (col.Expression?.Kind == ExprKind.Column ? col.Expression.Name : null)
                    ?? col.SourceName ?? $"col{idx}");
        }

        names = DerivedTableColumns.UniqueNames(names);
        for (int idx = 0; idx < names.Count; idx++)
            ti.Columns.Add(new ColumnInfo { Name = names[idx], Index = idx, ResultAffinity = schema == null ? Affinity.None : ResultAffinities.ColumnAffinity(subSel, idx, schema, visibleCtes) });
        if (schema != null)
            ApplyResultCollations(ti, subSel, schema, visibleCtes);
        return ti;
    }

    private static bool HasStarColumn(Select select)
        => select.Columns.Exists(static column => column.IsStar || column.Expression?.Kind == ExprKind.Star);

    internal static void ApplyResultTypes(
        TableInfo table, Select body, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes)
    {
        for (int i = 0; i < table.Columns.Count; i++)
            table.Columns[i].ResultAffinity = ResultAffinities.ColumnAffinity(body, i, schema, visibleCtes);
        ApplyResultCollations(table, body, schema, visibleCtes);
    }

    private static void ApplyResultCollations(
        TableInfo table, Select body, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes)
    {
        for (int i = 0; i < table.Columns.Count; i++)
            table.Columns[i].Collation = ResultCollations.ColumnCollation(body, i, schema, visibleCtes);
    }

    internal static TableInfo MakeTvfTableInfo(string funcName, string alias)
    {
        string fn = funcName.ToLowerInvariant();
        if (TableFunctions.ColumnsOfPragma(fn) is { } pragmaColumns)
        {
            var pragma = new TableInfo { Name = alias, Schema = "main", IsTransient = true };
            for (int i = 0; i < pragmaColumns.Length; i++)
                pragma.Columns.Add(new ColumnInfo { Name = pragmaColumns[i], Index = i });
            return pragma;
        }
        if (fn == "generate_series")
        {
            var ti3 = new TableInfo { Name = alias, Schema = "main", IsTransient = true };
            ti3.Columns.Add(new ColumnInfo { Name = "value", Index = 0 });
            return ti3;
        }
        return MakeJsonEachTableInfo(alias);
    }

    internal static TableInfo MakeJsonEachTableInfo(string alias)
    {
        var ti = new TableInfo { Name = alias, Schema = "main", IsTransient = true };
        string[] cols = { "key", "value", "type", "atom", "id", "parent", "fullkey", "path" };
        for (int i = 0; i < cols.Length; i++)
            ti.Columns.Add(new ColumnInfo { Name = cols[i], Index = i });
        return ti;
    }
}

