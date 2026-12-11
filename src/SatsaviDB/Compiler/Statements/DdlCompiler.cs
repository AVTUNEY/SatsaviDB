using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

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
        => string.Equals(schemaName, "temp", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(schemaName, "temporary", StringComparison.OrdinalIgnoreCase);

    internal static void RejectTemp(bool temp, string? schemaName, string kind)
    {
        if (temp || IsTempSchema(schemaName))
            throw new SatsaviException($"temporary {kind} are not supported", ResultCode.Error);
    }

    internal static void RejectTempTarget(string? schemaName, string kind, string name)
    {
        if (IsTempSchema(schemaName))
            throw new SatsaviException($"no such {kind}: {schemaName}.{name}", ResultCode.Error);
    }

    private static void CompileCreateTable(CreateTableStmt ct, VdbeBuilder b, DatabaseSchema schema)
    {
        RejectTemp(ct.Temp, ct.Schema, ct.IsView ? "views" : "tables");
        bool createsTable = EnsureTableNameAvailable(ct, schema);

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        if (createsTable)
        {
            string sqlText = SchemaSqlRewriter.TrimStatementText(ct.OriginalSql ?? ReconstructCreateTableSql(ct));
            var ti = SchemaObjectFactory.CreateTable(ct, schema, sqlText);
            var autoIndexes = SchemaObjectFactory.CreateAutoIndexes(ct, ti, requireColumns: true);

            bool isNonMainSchema = !string.IsNullOrEmpty(ct.Schema) &&
                                   !string.Equals(ct.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (isNonMainSchema)
                schema.AddTableWithSchema(ti, ct.Schema!);
            else
                schema.AddTable(ti);
            foreach (var autoIndex in autoIndexes)
                schema.AddIndex(autoIndex);

            int rootReg = 0;
            if (!ct.IsView)
            {
                rootReg = b.AllocReg(1);
                string createBtreeTag = isNonMainSchema ? $"{ct.Schema}.{ct.Table}" : ct.Table;
                b.AddOp4Str(Opcode.CreateBtree, 1, rootReg, 0, createBtreeTag);
            }

            string satsaviMasterTag = isNonMainSchema ? $"{ct.Schema}.{CatalogWriter.MasterTable}" : CatalogWriter.MasterTable;
            CatalogWriter.InsertRow(b, 0, ct.IsView ? "view" : "table", ct.Table, ct.Table, rootReg, sqlText, satsaviMasterTag);

            if (!ct.IsView && ct.AsSelect != null)
            {
                var ctasCtx = new CompileContext { Builder = b, Schema = schema };
                int tgtCursor = ctasCtx.NextCursor++;
                var tgtTable = schema.FindTable(ct.Table, ct.Schema ?? "main")!;
                b.AllocCursor(Math.Max(ctasCtx.NextCursor + ct.AsSelect.From.Count + 2, 4));
                b.AddOp4Str(Opcode.OpenWrite, tgtCursor, 0, 0, ct.Table);

                int nextSrcCursor = ctasCtx.NextCursor;
                var srcLoopEndLabels = new List<(int cursor, int endLabel)>();
                foreach (var fi in ct.AsSelect.From)
                {
                    if (fi.TableName != null)
                    {
                        var srcTable = schema.FindTable(fi.TableName, fi.SchemaName ?? "main");
                        int srcCursor = nextSrcCursor++;
                        int srcRoot = srcTable?.RootPage > 0 ? srcTable.RootPage : 1;
                        var srcTi = srcTable ?? MetadataCompiler.MakeStubTable(fi.TableName);
                        ctasCtx.Tables.Add((fi.Alias ?? fi.TableName, srcTi, srcCursor));
                        b.AddOp3(Opcode.OpenRead, srcCursor, srcRoot, 0);
                        int endLbl = b.MakeLabel();
                        srcLoopEndLabels.Add((srcCursor, endLbl));
                    }
                }

                var ctasResultExprs = ExpandResultColumns(ct.AsSelect.Columns, ctasCtx);
                int nCtasCols = ctasResultExprs.Count;
                int ctasBase = ctasCtx.AllocTemp(nCtasCols);
                int ctasRowid = ctasCtx.AllocTemp();
                int ctasRec = ctasCtx.AllocTemp();

                var ctasLoopTops = new List<int>();
                foreach (var (srcCursor, endLabel) in srcLoopEndLabels)
                {
                    b.AddOp2(Opcode.Rewind, srcCursor, endLabel);
                    ctasLoopTops.Add(b.Vdbe.NOp);
                }

                int ctasSkipRowLabel = 0;
                if (ct.AsSelect.Where != null)
                {
                    int condReg = ctasCtx.AllocTemp();
                    ExprCompiler.Compile(ct.AsSelect.Where, condReg, ctasCtx);
                    ctasSkipRowLabel = b.MakeLabel();
                    b.AddOp3(Opcode.IfNot, condReg, ctasSkipRowLabel, 1);
                }

                for (int i = 0; i < nCtasCols; i++)
                    ExprCompiler.Compile(ctasResultExprs[i].Expression!, ctasBase + i, ctasCtx);

                b.AddOp3(Opcode.NewRowid, tgtCursor, ctasRowid, 0);
                b.AddOp3(Opcode.MakeRecord, ctasBase, nCtasCols, ctasRec);
                b.AddOp3(Opcode.Insert, tgtCursor, ctasRec, ctasRowid);

                if (ct.AsSelect.Where != null)
                    b.ResolveLabel(ctasSkipRowLabel);

                for (int i = ctasLoopTops.Count - 1; i >= 0; i--)
                {
                    var (srcCursor2, endLabel2) = srcLoopEndLabels[i];
                    b.AddOp2(Opcode.Next, srcCursor2, ctasLoopTops[i]);
                    b.ResolveLabel(endLabel2);
                }
                b.AddOp1(Opcode.Close, tgtCursor);
            }

            CatalogWriter.EmitSchemaCookieIncrement(b);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileDropTable(DropTableStmt dt, VdbeBuilder b, DatabaseSchema schema)
    {
        RejectTempTarget(dt.Schema, dt.IsView ? "view" : "table", dt.Table);
        var table = schema.FindTable(dt.Table, dt.Schema ?? "main");
        if (table == null)
        {
            if (!dt.IfExists)
                throw new SatsaviException($"no such {(dt.IsView ? "view" : "table")}: {dt.Table}", ResultCode.Error);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        if (string.Equals(table.Name, CatalogWriter.MasterTable, StringComparison.OrdinalIgnoreCase))
            throw new SatsaviException($"table {table.Name} may not be dropped", ResultCode.Error);
        if (dt.IsView && !table.IsView)
            throw new SatsaviException($"use DROP TABLE to delete table {dt.Table}", ResultCode.Error);
        if (!dt.IsView && table.IsView)
            throw new SatsaviException($"use DROP VIEW to delete view {dt.Table}", ResultCode.Error);

        var indexes = new List<IndexInfo>(schema.IndexesForTable(table.Name));
        var triggers = schema.TriggersOnTable(table.Name);
        var contentTable = table.FtsContentTable != null ? schema.FindTable(table.FtsContentTable) : null;

        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        CatalogWriter.DeleteRow(b, 0, table.IsView ? "view" : "table", CatalogWriter.NameOf(table));
        foreach (var index in indexes)
        {
            if (index.IsAutoIndex)
                continue;
            CatalogWriter.DeleteRow(b, 0, "index", CatalogWriter.NameOf(index));
            if (index.RootPage > 0)
                b.AddOp2(Opcode.Destroy, index.RootPage, b.AllocReg(1));
        }

        foreach (var trigger in triggers)
            CatalogWriter.DeleteRow(b, 0, "trigger", CatalogWriter.NameOf(trigger));
        if (contentTable != null)
            CatalogWriter.DeleteRow(b, 0, "table", CatalogWriter.NameOf(contentTable));
        CatalogWriter.EmitSchemaCookieIncrement(b);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);

        foreach (var index in indexes)
            schema.DropIndex(index.Name);
        foreach (var trigger in triggers)
            schema.DropTrigger(trigger.Name);
        if (contentTable != null)
            schema.RemoveTable(contentTable.Name, contentTable.Schema);
        schema.RemoveTable(table.Name, table.Schema);
    }

    private static bool EnsureTableNameAvailable(CreateTableStmt ct, DatabaseSchema schema)
    {
        var existing = schema.FindTableInSchema(ct.Table, ct.Schema ?? "main");
        if (existing != null)
        {
            if (ct.IfNotExists)
                return false;
            string kind = existing.IsView ? "view" : "table";
            throw new SatsaviDB.SatsaviException($"{kind} {ct.Table} already exists", ResultCode.Error);
        }

        if (schema.FindIndex(ct.Table) != null)
            throw new SatsaviDB.SatsaviException($"there is already an index named {ct.Table}", ResultCode.Error);

        return true;
    }

    private static bool EnsureIndexNameAvailable(CreateIndexStmt ci, DatabaseSchema schema)
    {
        if (schema.FindTableInSchema(ci.Index, ci.Schema ?? "main") != null)
            throw new SatsaviDB.SatsaviException($"there is already a table named {ci.Index}", ResultCode.Error);

        if (schema.FindIndex(ci.Index) == null)
            return true;
        if (ci.IfNotExists)
            return false;
        throw new SatsaviDB.SatsaviException($"index {ci.Index} already exists", ResultCode.Error);
    }

    private static void CompileCreateIndex(CreateIndexStmt ci, VdbeBuilder b, DatabaseSchema schema)
    {
        RejectTemp(false, ci.Schema, "indexes");
        if (!EnsureIndexNameAvailable(ci, schema))
        {
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        var table = schema.FindTable(ci.Table, ci.Schema ?? "main");
        if (table == null)
            throw new SatsaviDB.SatsaviException($"No such table: {ci.Table}");
        if (table.IsView)
            throw new SatsaviException("views may not be indexed", ResultCode.Error);
        if (table.IsFts5 || table.IsFts5Vocab || table.IsRTree)
            throw new SatsaviException("virtual tables may not be indexed", ResultCode.Error);

        var idx = new IndexInfo
        {
            Name = ci.Index,
            TableName = ci.Table,
            TableRootPage = table.RootPage,
            Unique = ci.Unique,
        };

        foreach (var ic in ci.Columns)
        {
            bool isExpr = ic.Expr != null && ic.Expr.Kind != ExprKind.Column;
            string colName = isExpr ? "" : (ic.Expr?.Name ?? "");
            idx.Columns.Add(colName);
            int colIdx = isExpr ? -1 : table.ColumnIndex(colName);
            idx.ColumnIndexes.Add(colIdx < 0 ? 0 : colIdx);
            idx.Descending.Add(ic.Desc);
            idx.ColumnExprs.Add(isExpr ? ic.Expr : null);
        }

        idx.WhereExpr = ci.Where;
        string idxSql = SchemaSqlRewriter.TrimStatementText(ci.OriginalSql ?? ReconstructCreateIndexSql(ci));
        idx.Sql = idxSql;

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        int indexRootReg = b.AllocReg(1);
        b.AddOp4Str(Opcode.CreateBtree, 0, indexRootReg, 1, ci.Index);

        int tblCsr = 0;
        int idxCsr = 1;
        b.AllocCursor(2);
        b.AddOp3(Opcode.OpenRead, tblCsr, table.RootPage > 0 ? table.RootPage : 1, 0);
        b.AddOp4Str(Opcode.OpenIndex, idxCsr, 0, 0, ci.Index);

        var ctx2 = new CompileContext { Builder = b, Schema = schema };
        ctx2.Tables.Add((ci.Table, table, tblCsr));

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, tblCsr, endLabel);
        int loopTop = b.Vdbe.NOp;

        int nCols = idx.Columns.Count;

        int colsBase = ctx2.AllocTemp(nCols + 1);
        int rowidReg = colsBase + nCols;

        for (int ci2 = 0; ci2 < nCols; ci2++)
        {
            var icol = ci.Columns[ci2];
            if (icol.Expr != null && icol.Expr.Kind != ExprKind.Column)
                ExprCompiler.Compile(icol.Expr, colsBase + ci2, ctx2);
            else
                b.AddOp3(Opcode.Column, tblCsr, idx.ColumnIndexes[ci2], colsBase + ci2);
        }
        b.AddOp2(Opcode.Rowid, tblCsr, rowidReg);

        int skipIdxInsert = -1;
        if (idx.WhereExpr != null)
        {
            int condReg = ctx2.AllocTemp();
            ExprCompiler.Compile(idx.WhereExpr, condReg, ctx2);
            skipIdxInsert = b.AddOp3(Opcode.IfNot, condReg, 0, 1);
        }

        b.AddOp3(Opcode.IdxInsert, idxCsr, colsBase, nCols);

        if (skipIdxInsert >= 0)
            b.JumpHere(skipIdxInsert);

        b.AddOp2(Opcode.Next, tblCsr, loopTop);
        b.ResolveLabel(endLabel);


        CatalogWriter.InsertRow(b, 2, "index", ci.Index, ci.Table, indexRootReg, idxSql);
        CatalogWriter.EmitSchemaCookieIncrement(b);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
        schema.AddIndex(idx);
    }

    private static void CompileDropIndex(DropIndexStmt di, VdbeBuilder b, DatabaseSchema schema)
    {
        RejectTempTarget(di.Schema, "index", di.Index);
        var existingIndex = schema.FindIndex(di.Index);
        if (existingIndex == null)
        {
            if (!di.IfExists)
                throw new SatsaviException($"no such index: {di.Index}", ResultCode.Error);
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        if (existingIndex.IsAutoIndex)
            throw new SatsaviException(
                "index associated with UNIQUE or PRIMARY KEY constraint cannot be dropped", ResultCode.Error);

        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        CatalogWriter.DeleteRow(b, 0, "index", CatalogWriter.NameOf(existingIndex));
        if (existingIndex.RootPage > 0)
            b.AddOp2(Opcode.Destroy, existingIndex.RootPage, b.AllocReg(1));
        CatalogWriter.EmitSchemaCookieIncrement(b);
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

    private static List<ResultColumn> ExpandResultColumns(List<ResultColumn> cols, CompileContext ctx)
        => PhysicalSelectCompiler.ExpandResultColumns(cols, ctx);

}
