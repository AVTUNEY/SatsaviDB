using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class DdlCompiler
{
    internal static void Compile(CreateTableStmt ct, VdbeBuilder b, DatabaseSchema schema)
        => CompileCreateTable(ct, b, schema);

    internal static void Compile(DropTableStmt dt, VdbeBuilder b, DatabaseSchema schema)
        => CompileDropTable(dt, b, schema);

    internal static void Compile(CreateIndexStmt ci, VdbeBuilder b, DatabaseSchema schema)
        => CompileCreateIndex(ci, b, schema);

    internal static void Compile(DropIndexStmt di, VdbeBuilder b, DatabaseSchema schema)
        => CompileDropIndex(di, b, schema);

    internal static void Compile(AlterTableStmt alt, VdbeBuilder b, DatabaseSchema schema)
        => CompileAlterTable(alt, b, schema);

    internal static bool IsTempSchema(string? schemaName)
        => SqlIdentifier.Equals(schemaName, DatabaseSchema.TempSchemaName);

    internal static string CreationSchema(bool temp, string? schemaName, string kind, DatabaseSchema schema)
    {
        if (!temp && !IsTempSchema(schemaName))
            return schema.CanonicalSchema(schemaName);
        if (temp && schemaName != null && !IsTempSchema(schemaName))
            throw new SatsaviException($"temporary {kind} name must be unqualified", ResultCode.Error);
        return schema.EnsureTempSchema();
    }

    private static void CompileCreateTable(CreateTableStmt ct, VdbeBuilder b, DatabaseSchema schema)
    {
        string targetSchema = CreationSchema(ct.Temp, ct.Schema, ct.IsView ? "view" : "table", schema);
        bool createsTable = EnsureTableNameAvailable(ct, targetSchema, schema);

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        if (createsTable && !ct.IsView && ct.AsSelect != null)
        {
            CompileCreateTableAsSelect(ct, b, schema);
            return;
        }

        if (createsTable)
        {
            EnsureDistinctColumnNames(ct.Columns);
            string sqlText = SchemaSqlRewriter.CatalogStatementText(ct.OriginalSql ?? ReconstructCreateTableSql(ct));
            bool isNonMainSchema = !DatabaseSchema.IsMainSchema(targetSchema);
            ct.Schema = targetSchema;
            var rowidRule = SchemaObjectFactory.RowidRuleForNewTable(ct);
            var ti = SchemaObjectFactory.CreateTable(ct, schema, sqlText, rowidRule);
            if (ct.OriginalSql != null)
                SchemaObjectFactory.UseCheckNamesFromSource(ti, sqlText);
            if (!ct.IsView)
            {
                DefinitionRules.CheckTable(ct, ti);
                NameResolver.CheckTableDefinition(ti, schema);
            }
            var autoIndexes = SchemaObjectFactory.CreateAutoIndexes(
                ct, ti, requireColumns: true, schema.IndexKeyOrderOf(targetSchema));
            AutoincrementSequence.ValidateDefinition(ti);
            bool upgradesKeyOrder = IndexKeyOrderUpgrade.IsPending(schema, targetSchema) &&
                autoIndexes.Exists(static index => index.RequiresCollatedOrder);
            if (upgradesKeyOrder)
            {
                foreach (var autoIndex in autoIndexes)
                    IndexKeyOrderUpgrade.AdoptForNewIndex(autoIndex, ti);
            }

            if (ti.Autoincrement && isNonMainSchema)
                throw new SatsaviException("AUTOINCREMENT is not supported on attached databases");
            schema.AddTable(ti);
            foreach (var autoIndex in autoIndexes)
                schema.AddIndex(autoIndex);
            if (upgradesKeyOrder)
                IndexKeyOrderUpgrade.Emit(b, schema, targetSchema);

            int rootReg = 0;
            if (!ct.IsView)
            {
                rootReg = b.AllocReg(1);
                b.AddOp4Str(Opcode.CreateBtree, 1, rootReg, 0, SchemaRouting.TableTag(ti));
            }

            CatalogWriter.InsertRow(b, 0, ct.IsView ? "view" : "table", ct.Table, ct.Table, rootReg, sqlText, targetSchema);
            if (rowidRule == RowidAliasRule.IntegerPrimaryKey)
                CatalogWriter.InsertRowidRuleRow(b, 0, ct.Table, targetSchema);
            if (ti.Autoincrement && AutoincrementSequence.EmitCreateIfMissing(b, schema) is { } sequence)
                schema.AddTable(sequence);

            CatalogWriter.EmitSchemaCookieIncrement(b, targetSchema);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void EnsureDistinctColumnNames(List<ColumnDef> columns)
    {
        var names = new HashSet<string>(SqlIdentifier.Comparer);
        foreach (ColumnDef column in columns)
        {
            if (!names.Add(column.Name))
                throw new SatsaviException($"duplicate column name: {column.Name}", ResultCode.Error);
            KnownCollations.Require(column.Collation);
        }
    }

    private static void CompileDropTable(DropTableStmt dt, VdbeBuilder b, DatabaseSchema schema)
    {
        var table = dt.Schema != null && !schema.HasSchema(dt.Schema)
            ? null
            : schema.FindTable(dt.Table, dt.Schema ?? "main");
        if (table == null)
        {
            if (!dt.IfExists)
                throw new SatsaviException(
                    $"no such {(dt.IsView ? "view" : "table")}: {QualifiedObjectName(dt.Schema, dt.Table)}",
                    ResultCode.Error);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        if (SqlIdentifier.Equals(table.Name, CatalogWriter.MasterTable) ||
            AutoincrementSequence.IsSequenceTable(table.Name))
            throw new SatsaviException($"table {table.Name} may not be dropped", ResultCode.Error);
        if (dt.IsView && !table.IsView)
            throw new SatsaviException($"use DROP TABLE to delete table {dt.Table}", ResultCode.Error);
        if (!dt.IsView && table.IsView)
            throw new SatsaviException($"use DROP VIEW to delete view {dt.Table}", ResultCode.Error);

        string tableSchema = table.Schema;
        var indexes = new List<IndexInfo>(schema.IndexesForTable(table));
        var triggers = new List<TriggerInfo>(schema.TriggersOnTable(table));
        var contentTable = table.ContentTable != null ? schema.FindTable(table.ContentTable, tableSchema) : null;
        if (contentTable != null)
        {
            indexes.AddRange(schema.IndexesForTable(contentTable));
            triggers.AddRange(schema.TriggersOnTable(contentTable));
        }

        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        CatalogWriter.DeleteRow(b, 0, table.IsView ? "view" : "table", CatalogWriter.NameOf(table), tableSchema);
        if (table.RowidRule == RowidAliasRule.IntegerPrimaryKey)
            CatalogWriter.DeleteRow(b, 0, CatalogWriter.RowidRuleRowType, CatalogWriter.NameOf(table), tableSchema);
        foreach (var index in indexes)
        {
            if (!index.IsAutoIndex)
                CatalogWriter.DeleteRow(b, 0, "index", CatalogWriter.NameOf(index), tableSchema);
            EmitTreeRelease(index.RootPage, tableSchema, b);
        }
        EmitTreeRelease(table.RootPage, tableSchema, b);
        EmitTreeRelease(contentTable?.RootPage ?? 0, tableSchema, b);

        foreach (var trigger in triggers)
            CatalogWriter.DeleteRow(b, 0, "trigger", CatalogWriter.NameOf(trigger), trigger.Schema);
        if (table.Autoincrement && AutoincrementSequence.Find(schema) is { } sequence)
            AutoincrementSequence.EmitDeleteOrRename(b, sequence, 3, CatalogWriter.NameOf(table), null);
        if (contentTable != null)
            CatalogWriter.DeleteRow(b, 0, "table", CatalogWriter.NameOf(contentTable), tableSchema);
        CatalogWriter.EmitSchemaCookieIncrement(b, tableSchema);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);

        foreach (var index in indexes)
            schema.DropIndex(index.Name);
        foreach (var trigger in triggers)
            schema.DropTrigger(trigger.Name, trigger.Schema);
        if (contentTable != null)
            schema.RemoveTable(contentTable.Name, contentTable.Schema);
        schema.RemoveTable(table.Name, table.Schema);
    }

    private static void EmitTreeRelease(int rootPage, string schemaName, VdbeBuilder b)
    {
        if (rootPage > 0)
            SchemaRouting.EmitDatabaseOp(b, Opcode.Destroy, rootPage, b.AllocReg(1), 0, schemaName);
    }

    private static string QualifiedObjectName(string? schemaName, string name)
        => schemaName == null ? name : schemaName + "." + name;

    private static bool EnsureTableNameAvailable(CreateTableStmt ct, string targetSchema, DatabaseSchema schema)
    {
        if (AutoincrementSequence.IsSequenceTable(ct.Table) && AutoincrementSequence.Find(schema) == null)
            throw new SatsaviException($"object name reserved for internal use: {ct.Table}", ResultCode.Error);
        DefinitionRules.CheckName(ct.Table);
        var existing = schema.FindTable(ct.Table, targetSchema);
        if (existing != null)
        {
            if (ct.IfNotExists)
                return false;
            string kind = existing.IsView ? "view" : "table";
            throw new SatsaviDB.SatsaviException($"{kind} {ct.Table} already exists", ResultCode.Error);
        }

        if (schema.FindIndex(ct.Table, targetSchema) != null)
            throw new SatsaviDB.SatsaviException($"there is already an index named {ct.Table}", ResultCode.Error);

        return true;
    }

    private static bool EnsureIndexNameAvailable(CreateIndexStmt ci, string targetSchema, DatabaseSchema schema)
    {
        if (schema.FindTable(ci.Index, targetSchema) != null)
            throw new SatsaviDB.SatsaviException($"there is already a table named {ci.Index}", ResultCode.Error);

        if (schema.FindIndex(ci.Index, targetSchema) == null)
            return true;
        if (ci.IfNotExists)
            return false;
        throw new SatsaviDB.SatsaviException($"index {ci.Index} already exists", ResultCode.Error);
    }

    private static void CompileCreateIndex(CreateIndexStmt ci, VdbeBuilder b, DatabaseSchema schema)
    {
        string targetSchema = ci.Schema != null && !schema.HasSchema(ci.Schema) && IsTempSchema(ci.Schema)
            ? throw new SatsaviException($"no such table: {ci.Schema}.{ci.Table}", ResultCode.Error)
            : schema.CanonicalSchema(ci.Schema);
        if (!EnsureIndexNameAvailable(ci, targetSchema, schema))
        {
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        DefinitionRules.CheckIndex(ci);
        foreach (var indexedColumn in ci.Columns)
            KnownCollations.Require(indexedColumn.Collation ?? indexedColumn.Expr.Collation);
        var table = schema.FindTable(ci.Table, targetSchema);
        if (table == null)
            throw new SatsaviDB.SatsaviException($"no such table: {targetSchema}.{ci.Table}", ResultCode.Error);
        if (table.IsView)
            throw new SatsaviException("views may not be indexed", ResultCode.Error);
        if (DmlCompiler.IsCatalogTable(table))
            throw new SatsaviException($"table {DmlCompiler.CatalogTableName(table)} may not be indexed", ResultCode.Error);
        if (table.IsFts5 || table.IsFts5Vocab || table.IsRTree)
            throw new SatsaviException("virtual tables may not be indexed", ResultCode.Error);

        var idx = new IndexInfo
        {
            TableName = table.Name,
            TableRootPage = table.RootPage,
            Unique = ci.Unique,
        };
        idx.AssignName(targetSchema, ci.Index);
        idx.UseKeyOrder(schema.IndexKeyOrderOf(targetSchema));

        foreach (var ic in ci.Columns)
        {
            if (!idx.TryAddIndexedColumn(table, ic))
                throw new SatsaviDB.SatsaviException($"no such column: {ic.Expr?.Name}", ResultCode.Error);
        }

        bool upgradesKeyOrder = IndexKeyOrderUpgrade.IsPending(schema, targetSchema) && idx.RequiresCollatedOrder;
        if (upgradesKeyOrder)
            IndexKeyOrderUpgrade.AdoptForNewIndex(idx, table);

        idx.WhereExpr = ci.Where;
        string idxSql = SchemaSqlRewriter.CatalogStatementText(ci.OriginalSql ?? ReconstructCreateIndexSql(ci));
        idx.Sql = idxSql;

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        if (upgradesKeyOrder)
            IndexKeyOrderUpgrade.Emit(b, schema, targetSchema);

        int indexRootReg = b.AllocReg(1);
        b.AddOp4Str(Opcode.CreateBtree, 0, indexRootReg, 1, idx.Name);

        int tblCsr = 0;
        int idxCsr = 1;
        b.AllocCursor(2);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, tblCsr, table.RootPage > 0 ? table.RootPage : 1, table);
        b.AddOp4Str(Opcode.OpenIndex, idxCsr, 0, 0, idx.Name);

        var ctx2 = new CompileContext { Builder = b, Schema = schema };
        ctx2.Tables.Add((ci.Table, table, tblCsr));

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, tblCsr, endLabel);
        int loopTop = b.Vdbe.NOp;

        int nCols = idx.Columns.Count;

        int colsBase = ctx2.AllocTemp(nCols + 1);
        int rowidReg = colsBase + nCols;

        MetadataCompiler.EmitStoredIndexKey(idx, table, tblCsr, colsBase, ctx2);
        b.AddOp2(Opcode.Rowid, tblCsr, rowidReg);

        int skipIdxInsert = -1;
        if (idx.WhereExpr != null)
        {
            int condReg = ctx2.AllocTemp();
            ExprCompiler.Compile(idx.WhereExpr, condReg, ctx2);
            skipIdxInsert = b.AddOp3(Opcode.IfNot, condReg, 0, 0);
        }

        b.AddOp3(Opcode.IdxInsert, idxCsr, colsBase, nCols);

        if (skipIdxInsert >= 0)
            b.JumpHere(skipIdxInsert);

        b.AddOp2(Opcode.Next, tblCsr, loopTop);
        b.ResolveLabel(endLabel);


        CatalogWriter.InsertRow(b, 2, "index", ci.Index, table.Name, indexRootReg, idxSql, targetSchema);
        CatalogWriter.EmitSchemaCookieIncrement(b, targetSchema);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
        schema.AddIndex(idx);
    }

    private static void CompileDropIndex(DropIndexStmt di, VdbeBuilder b, DatabaseSchema schema)
    {
        var existingIndex = di.Schema != null && !schema.HasSchema(di.Schema)
            ? null
            : schema.FindIndex(di.Index, di.Schema ?? "main");
        if (existingIndex == null)
        {
            if (!di.IfExists)
                throw new SatsaviException($"no such index: {QualifiedObjectName(di.Schema, di.Index)}", ResultCode.Error);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        if (existingIndex.IsAutoIndex)
            throw new SatsaviException(
                "index associated with UNIQUE or PRIMARY KEY constraint cannot be dropped", ResultCode.Error);

        string indexSchema = existingIndex.Schema;
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        CatalogWriter.DeleteRow(b, 0, "index", CatalogWriter.NameOf(existingIndex), indexSchema);
        if (existingIndex.RootPage > 0)
            SchemaRouting.EmitDatabaseOp(b, Opcode.Destroy, existingIndex.RootPage, b.AllocReg(1), 0, indexSchema);
        CatalogWriter.EmitSchemaCookieIncrement(b, indexSchema);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
        schema.DropIndex(existingIndex.Name);
    }

    private static bool ExprReferencesColumn(Expr? e, string colName)
        => PhysicalSelectCompiler.ExprReferencesColumn(e, colName);

    private static string ReconstructCreateTableSql(CreateTableStmt ct)
        => PhysicalSelectCompiler.ReconstructCreateTableSql(ct);

    private static string ReconstructCreateIndexSql(CreateIndexStmt ci)
        => PhysicalSelectCompiler.ReconstructCreateIndexSql(ci);


}
