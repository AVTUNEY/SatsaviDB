using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static class MetadataCompiler
{
    internal static void Compile(AnalyzeStmt ana, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        b.AddOp4Str(Opcode.Analyze, 0, 0, 0, ana.Schema ?? "main");
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    internal static void Compile(CreateVirtualTableStmt cvt, VdbeBuilder b, DatabaseSchema schema)
    {
        if (DdlCompiler.IsTempSchema(cvt.Schema))
            throw new SatsaviException("temporary virtual tables are not supported", ResultCode.Error);
        if (!DatabaseSchema.IsMainSchema(cvt.Schema))
            throw new SatsaviException("virtual tables in attached databases are not supported", ResultCode.Error);
        if (schema.FindTable(cvt.Name, cvt.Schema ?? "main") != null)
        {
            if (!cvt.IfNotExists)
                throw new SatsaviException($"table {cvt.Name} already exists", ResultCode.Error);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        if (schema.FindIndex(cvt.Name, "main") != null)
            throw new SatsaviException($"there is already an index named {cvt.Name}", ResultCode.Error);

        string sql = SchemaSqlRewriter.CatalogStatementText(cvt.OriginalSql ?? $"CREATE VIRTUAL TABLE {SchemaSqlRewriter.QuoteIdentifier(cvt.Name)} USING {cvt.ModuleName}({string.Join(", ", cvt.ModuleArgs)})");
        var table = SchemaObjectFactory.CreateVirtualTable(cvt, sql)
            ?? throw new SatsaviException($"no such module: {cvt.ModuleName}", ResultCode.Error);

        if (table.IsRTree)
        {
            table.Sql = null;
            schema.AddTable(table);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        TableInfo? content = null;
        if (table.IsFts5)
        {
            if (schema.FindTable(table.FtsContentTable!) != null || schema.FindIndex(table.FtsContentTable!, "main") != null)
                throw new SatsaviException($"table {table.FtsContentTable} already exists", ResultCode.Error);
            string contentSql = SchemaObjectFactory.FtsContentTableSql(table.FtsContentTable!, table.Columns.Count - 1);
            content = new TableInfo { Name = table.FtsContentTable!, Sql = contentSql, PkColumnIndex = 0 };
            content.Columns.Add(new ColumnInfo { Name = "id", TypeName = "INTEGER", PrimaryKey = true, IsRowidAlias = true, Index = 0 });
            for (int i = 1; i < table.Columns.Count; i++)
                content.Columns.Add(new ColumnInfo { Name = "c" + (i - 1), Index = i });
        }

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        CatalogWriter.InsertRow(b, 0, "table", cvt.Name, cvt.Name, 0, sql);
        if (content != null)
        {
            int rootReg = b.AllocReg(1);
            b.AddOp4Str(Opcode.CreateBtree, 1, rootReg, 0, content.Name);
            CatalogWriter.InsertRow(b, 0, "table", content.Name, content.Name, rootReg, content.Sql!);
        }

        CatalogWriter.EmitSchemaCookieIncrement(b);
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
        for (int i = 0; i < columnCount; i++)
        {
            var columnExpr = i < idx.ColumnExprs.Count ? idx.ColumnExprs[i] : null;
            if (columnExpr != null)
                ExprCompiler.Compile(columnExpr, keysBase + i, ctx);
            else
                ExprCompiler.EmitTableColumnRead(b, tableCursor, idx.ColumnIndexes[i], table, keysBase + i);
        }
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

    internal static void CompileVacuum(VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp0(Opcode.Vacuum);
        if (IndexKeyOrderUpgrade.IsPending(schema, "main") && IndexKeyOrderUpgrade.HasIndexes(schema, "main"))
        {
            b.AddOp3(Opcode.Transaction, 0, 1, 0);
            IndexKeyOrderUpgrade.Emit(b, schema, "main");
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
        => new TableInfo { Name = name, Schema = "main" };

    internal static TableInfo MakeSubSelectTableInfo(
        string alias,
        Select subSel,
        List<string>? columnNames = null,
        DatabaseSchema? schema = null,
        IReadOnlyList<CteDefinition>? visibleCtes = null)
    {
        var ti = new TableInfo { Name = alias, Schema = "main" };

        var branch = subSel;
        while (branch.Prior != null) branch = branch.Prior;
        List<string>? expanded = columnNames == null && schema != null
            ? DerivedTableColumns.OutputNames(subSel, schema, visibleCtes)
            : null;
        if (expanded != null)
        {
            for (int i = 0; i < expanded.Count; i++)
                ti.Columns.Add(new ColumnInfo { Name = expanded[i], Index = i, ResultAffinity = ResultColumnAffinity(subSel, i, schema) });
            ApplyResultCollations(ti, subSel, schema!, visibleCtes);
            return ti;
        }

        if (columnNames is { Count: > 0 } && HasStarColumn(branch))
        {
            List<string> declared = DerivedTableColumns.UniqueNames(columnNames);
            for (int idx = 0; idx < declared.Count; idx++)
                ti.Columns.Add(new ColumnInfo { Name = declared[idx], Index = idx });
            if (schema != null)
                ApplyResultCollations(ti, subSel, schema, visibleCtes);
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
            ti.Columns.Add(new ColumnInfo { Name = names[idx], Index = idx, ResultAffinity = ResultColumnAffinity(subSel, idx, schema) });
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
            table.Columns[i].ResultAffinity = ResultColumnAffinity(body, i, schema);
        ApplyResultCollations(table, body, schema, visibleCtes);
    }

    private static void ApplyResultCollations(
        TableInfo table, Select body, DatabaseSchema schema, IReadOnlyList<CteDefinition>? visibleCtes)
    {
        for (int i = 0; i < table.Columns.Count; i++)
            table.Columns[i].Collation = ResultCollations.ColumnCollation(body, i, schema, visibleCtes);
    }

    internal static Affinity ResultColumnAffinity(Select subSel, int column, DatabaseSchema? schema)
    {
        if (schema == null)
            return Affinity.None;
        var branches = new List<Select>();
        for (var branch = subSel; branch != null; branch = branch.Prior)
            branches.Add(branch);
        var scope = new CompileContext { Schema = schema };
        for (int i = branches.Count - 1; i >= 0; i--)
        {
            var branch = branches[i];
            if (branch.Columns.Exists(c => c.IsStar || c.TableStar != null || c.Expression?.Kind == ExprKind.Star))
                return Affinity.None;
            Affinity affinity = ExprCompiler.SelectColumnAffinity(branch, column, scope);
            if (affinity != Affinity.None)
                return affinity;
        }
        return Affinity.None;
    }

    internal static TableInfo MakeTvfTableInfo(string funcName, string alias)
    {
        string fn = funcName.ToLowerInvariant();
        if (fn == "pragma_table_info" || fn == "pragma_table_xinfo")
        {
            var ti2 = new TableInfo { Name = alias, Schema = "main" };
            string[] cols2 = { "cid", "name", "type", "notnull", "dflt_value", "pk" };
            for (int i = 0; i < cols2.Length; i++)
                ti2.Columns.Add(new ColumnInfo { Name = cols2[i], Index = i });
            return ti2;
        }
        if (fn == "generate_series")
        {
            var ti3 = new TableInfo { Name = alias, Schema = "main" };
            ti3.Columns.Add(new ColumnInfo { Name = "value", Index = 0 });
            return ti3;
        }
        if (fn == "pragma_index_list")
        {
            var ti4 = new TableInfo { Name = alias, Schema = "main" };
            string[] cols4 = { "seq", "name", "unique", "origin", "partial" };
            for (int i = 0; i < cols4.Length; i++)
                ti4.Columns.Add(new ColumnInfo { Name = cols4[i], Index = i });
            return ti4;
        }
        return MakeJsonEachTableInfo(alias);
    }

    internal static TableInfo MakeJsonEachTableInfo(string alias)
    {
        var ti = new TableInfo { Name = alias, Schema = "main" };
        string[] cols = { "key", "value", "type", "atom", "id", "parent", "fullkey", "path" };
        for (int i = 0; i < cols.Length; i++)
            ti.Columns.Add(new ColumnInfo { Name = cols[i], Index = i });
        return ti;
    }
}

