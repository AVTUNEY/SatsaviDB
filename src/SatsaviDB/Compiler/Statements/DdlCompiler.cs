using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static class DdlCompiler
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

    private static void CompileCreateTable(CreateTableStmt ct, VdbeBuilder b, DatabaseSchema schema)
    {
        bool createsTable = EnsureTableNameAvailable(ct, schema);

        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        if (createsTable)
        {

            var ti = new TableInfo { Name = ct.Table, Schema = ct.Schema ?? "main", IsView = ct.IsView };

            if (ct.IsView && ct.AsSelect != null)
                ti.ViewSql = StatementSerializer.SelectToSql(ct.AsSelect);

            if (ct.AsSelect != null && ct.Columns.Count == 0)
            {
                int colIdx = 0;
                foreach (var rc in ct.AsSelect.Columns)
                {
                    if (rc.IsStar || rc.Expression?.Kind == ExprKind.Star)
                    {
                        foreach (var fi in ct.AsSelect.From)
                        {
                            if (fi.TableName != null)
                            {
                                var srcTbl = schema.FindTable(fi.TableName, fi.SchemaName ?? "main");
                                if (srcTbl != null)
                                {
                                    foreach (var srcCol in srcTbl.Columns)
                                    {
                                        ti.Columns.Add(new ColumnInfo
                                        {
                                            Name = srcCol.Name,
                                            TypeName = srcCol.TypeName,
                                            Index = colIdx++
                                        });
                                    }
                                }
                            }
                        }
                    }
                    else
                    {
                        string colName = rc.Alias ?? (rc.Expression?.Name) ?? $"col{colIdx}";
                        ti.Columns.Add(new ColumnInfo { Name = colName, Index = colIdx++ });
                    }
                }
            }

            for (int i = 0; i < ct.Columns.Count; i++)
            {
                var cd = ct.Columns[i];
                ti.Columns.Add(new ColumnInfo
                {
                    Name = cd.Name,
                    TypeName = cd.TypeName,
                    Index = i,
                    NotNull = cd.NotNull,
                    PrimaryKey = cd.PrimaryKey,
                    Collation = cd.Collation,
                    GeneratedExpr = cd.GeneratedExpr,
                    IsStored = cd.IsStored,
                    IsGenerated = cd.IsGenerated,
                    DefaultExpr = cd.DefaultExpr,
                });
            }
            bool isNonMainSchema = !string.IsNullOrEmpty(ct.Schema) &&
                                   !string.Equals(ct.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (isNonMainSchema)
                schema.AddTableWithSchema(ti, ct.Schema!);
            else
                schema.AddTable(ti);
            ti.IsStrict = ct.Strict;

            if (ct.Strict)
            {
                static bool IsStrictType(string? typeName)
                {
                    if (typeName == null) return false;
                    string t = typeName.ToUpperInvariant().Trim();
                    int p = t.IndexOf('('); if (p >= 0) t = t[..p].Trim();
                    return t is "INT" or "INTEGER" or "REAL" or "TEXT" or "BLOB" or "ANY";
                }
                foreach (var cd in ct.Columns)
                {
                    if (cd.IsGenerated) continue;
                    if (!IsStrictType(cd.TypeName))
                        throw new SatsaviException(
                            $"unknown datatype for {ti.Name}.{cd.Name}: \"{cd.TypeName ?? ""}\"");
                }
            }

            if (ti.WithoutRowid)
            {
                for (int i2 = 0; i2 < ti.Columns.Count; i2++)
                    if (ti.Columns[i2].PrimaryKey) { ti.PkColumnIndex = i2; break; }

                if (ti.PkColumnIndex < 0)
                    foreach (var tc in ct.Constraints)
                        if (tc.Type == TableConstraint.Kind.PrimaryKey && tc.Columns.Count > 0)
                        {
                            ti.PkColumnIndex = ti.ColumnIndex(tc.Columns[0]);
                            break;
                        }
            }

            foreach (var cd in ct.Columns)
                if (cd.CheckExpr != null) ti.CheckExprs.Add(cd.CheckExpr);
            foreach (var tc2 in ct.Constraints)
                if (tc2.Type == TableConstraint.Kind.Check && tc2.CheckExpr != null)
                    ti.CheckExprs.Add(tc2.CheckExpr);

            foreach (var cd in ct.Columns)
            {
                if (cd.FkTable != null)
                {
                    int localIdx = ti.ColumnIndex(cd.Name);
                    ti.ForeignKeys.Add(new ForeignKeyInfo
                    {
                        LocalColIndex = localIdx,
                        ParentTable = cd.FkTable,
                        ParentColName = cd.FkColumn,
                        OnDelete = cd.FkOnDelete,
                        OnUpdate = cd.FkOnUpdate,
                        Deferrable = cd.FkDeferrable,
                        InitiallyDeferred = cd.FkInitiallyDeferred,
                    });
                }
            }
            foreach (var tc2 in ct.Constraints)
            {
                if (tc2.Type == TableConstraint.Kind.ForeignKey && tc2.FkTable != null)
                {
                    for (int i2 = 0; i2 < tc2.Columns.Count; i2++)
                    {
                        int localIdx = ti.ColumnIndex(tc2.Columns[i2]);
                        ti.ForeignKeys.Add(new ForeignKeyInfo
                        {
                            LocalColIndex = localIdx,
                            ParentTable = tc2.FkTable,
                            ParentColName = tc2.FkColumns != null && i2 < tc2.FkColumns.Count ? tc2.FkColumns[i2] : null,
                            OnDelete = tc2.FkOnDelete,
                            OnUpdate = tc2.FkOnUpdate,
                            Deferrable = tc2.FkDeferrable,
                            InitiallyDeferred = tc2.FkInitiallyDeferred,
                        });
                    }
                }
            }

            foreach (var cd in ct.Columns)
            {
                if (cd.Unique && !cd.PrimaryKey)
                {
                    var idx = new IndexInfo
                    {
                        Name = $"satsavi_autoindex_{ct.Table}_{cd.Name}",
                        TableName = ct.Table,
                        Unique = true,
                    };
                    idx.Columns.Add(cd.Name);
                    int colIdx = ti.ColumnIndex(cd.Name);
                    idx.ColumnIndexes.Add(colIdx < 0 ? 0 : colIdx);
                    idx.Descending.Add(false);
                    idx.ColumnExprs.Add(null);
                    schema.AddIndex(idx);
                }
            }
            foreach (var tc in ct.Constraints)
            {
                if (tc.Type == TableConstraint.Kind.Unique && tc.Columns.Count > 0)
                {
                    var idx = new IndexInfo
                    {
                        Name = $"satsavi_autoindex_{ct.Table}_{string.Join("_", tc.Columns)}",
                        TableName = ct.Table,
                        Unique = true,
                    };
                    foreach (var cn in tc.Columns)
                    {
                        idx.Columns.Add(cn);
                        int colIdx = ti.ColumnIndex(cn);
                        idx.ColumnIndexes.Add(colIdx < 0 ? 0 : colIdx);
                        idx.Descending.Add(false);
                        idx.ColumnExprs.Add(null);
                    }
                    schema.AddIndex(idx);
                }
            }



            int baseReg = b.AllocReg(5);
            int rootReg = baseReg + 3;

            string createBtreeTag = isNonMainSchema ? $"{ct.Schema}.{ct.Table}" : ct.Table;
            string satsaviMasterTag = isNonMainSchema ? $"{ct.Schema}.satsavi_master" : "satsavi_master";

            b.AddOp4Str(Opcode.CreateBtree, 1, rootReg, 0, createBtreeTag);


            string sqlText = ct.OriginalSql ?? ReconstructCreateTableSql(ct);
            int recReg = b.AllocReg(1);
            int rowidReg = b.AllocReg(1);

            b.AddOp4Str(Opcode.String8, 0, baseReg, 0, ct.IsView ? "view" : "table");
            b.AddOp4Str(Opcode.String8, 0, baseReg + 1, 0, ct.Table);
            b.AddOp4Str(Opcode.String8, 0, baseReg + 2, 0, ct.Table);

            b.AddOp4Str(Opcode.String8, 0, baseReg + 4, 0, sqlText);

            b.AddOp4Str(Opcode.OpenWrite, 0, 1, 0, satsaviMasterTag);
            b.AddOp3(Opcode.NewRowid, 0, rowidReg, 0);
            b.AddOp3(Opcode.MakeRecord, baseReg, 5, recReg);
            b.AddOp3(Opcode.Insert, 0, recReg, rowidReg);
            b.AddOp1(Opcode.Close, 0);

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
        }

        if (createsTable) EmitSchemaCookieIncrement(b);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileDropTable(DropTableStmt dt, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        bool tableExists = schema.FindTable(dt.Table, dt.Schema ?? "main") != null;
        if (!dt.IfExists || tableExists)
            schema.RemoveTable(dt.Table, dt.Schema ?? "main");

        if (tableExists || !dt.IfExists)
        {
            var expectedType = dt.IsView ? "view" : "table";
            int nameReg = b.AllocReg(3);
            b.AllocCursor(1);
            b.AddOp4Str(Opcode.OpenWrite, 0, 1, 0, "satsavi_master");
            int endLbl = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, 0, endLbl);
            int loopTop = b.Vdbe.NOp;
            b.AddOp4Str(Opcode.String8, 0, nameReg, 0, dt.Table);
            b.AddOp3(Opcode.Column, 0, 1, nameReg + 1);
            int neAddr = b.AddOp3(Opcode.Ne, nameReg, 0, nameReg + 1);
            b.AddOp4Str(Opcode.String8, 0, nameReg + 2, 0, expectedType);
            b.AddOp3(Opcode.Column, 0, 0, nameReg + 1);
            int neType = b.AddOp3(Opcode.Ne, nameReg + 2, 0, nameReg + 1);
            b.AddOp1(Opcode.Delete, 0);
            b.AddOp2(Opcode.Goto, 0, endLbl);
            b.JumpHere(neType);
            b.JumpHere(neAddr);
            b.AddOp2(Opcode.Next, 0, loopTop);
            b.ResolveLabel(endLbl);
            b.AddOp1(Opcode.Close, 0);
        }

        if (tableExists || !dt.IfExists) EmitSchemaCookieIncrement(b);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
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
        if (!EnsureIndexNameAvailable(ci, schema))
        {
            b.AddOp0(Opcode.Halt);
            b.SetNumCols(0);
            return;
        }

        var table = schema.FindTable(ci.Table, ci.Schema ?? "main");
        if (table == null)
            throw new SatsaviDB.SatsaviException($"No such table: {ci.Table}");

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
            if (!isExpr && colIdx < 0)
                throw new SatsaviDB.SatsaviException($"no such column: {colName}", ResultCode.Error);
            idx.ColumnIndexes.Add(colIdx);
            idx.Descending.Add(ic.Desc);
            idx.ColumnExprs.Add(isExpr ? ic.Expr : null);
        }

        idx.WhereExpr = ci.Where;
        schema.AddIndex(idx);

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
            skipIdxInsert = b.AddOp3(Opcode.IfNot, condReg, 0, 0);
        }

        b.AddOp3(Opcode.IdxInsert, idxCsr, colsBase, nCols);

        if (skipIdxInsert >= 0)
            b.JumpHere(skipIdxInsert);

        b.AddOp2(Opcode.Next, tblCsr, loopTop);
        b.ResolveLabel(endLabel);


        {
            string idxSql = ci.OriginalSql ?? ReconstructCreateIndexSql(ci);
            int mBaseReg = b.AllocReg(5);
            int mRecReg = b.AllocReg(1);
            int mRowidReg = b.AllocReg(1);
            b.AddOp4Str(Opcode.String8, 0, mBaseReg, 0, "index");
            b.AddOp4Str(Opcode.String8, 0, mBaseReg + 1, 0, ci.Index);
            b.AddOp4Str(Opcode.String8, 0, mBaseReg + 2, 0, ci.Table);
            b.AddOp2(Opcode.IntCopy, indexRootReg, mBaseReg + 3);
            b.AddOp4Str(Opcode.String8, 0, mBaseReg + 4, 0, idxSql);
            b.AddOp4Str(Opcode.OpenWrite, 2, 1, 0, "satsavi_master");
            b.AddOp3(Opcode.NewRowid, 2, mRowidReg, 0);
            b.AddOp3(Opcode.MakeRecord, mBaseReg, 5, mRecReg);
            b.AddOp3(Opcode.Insert, 2, mRecReg, mRowidReg);
            b.AddOp1(Opcode.Close, 2);
        }

        EmitSchemaCookieIncrement(b);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileDropIndex(DropIndexStmt di, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var existingIndex = schema.FindIndex(di.Index);
        bool indexExists = existingIndex != null;
        int indexRootPage = existingIndex?.RootPage ?? 0;
        if (!di.IfExists || indexExists)
            schema.DropIndex(di.Index);

        if (indexExists || !di.IfExists)
        {
            int nameReg = b.AllocReg(3);
            b.AllocCursor(1);
            b.AddOp4Str(Opcode.OpenWrite, 0, 1, 0, "satsavi_master");
            int endLbl = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, 0, endLbl);
            int loopTop = b.Vdbe.NOp;
            b.AddOp4Str(Opcode.String8, 0, nameReg, 0, di.Index);
            b.AddOp3(Opcode.Column, 0, 1, nameReg + 1);
            int neAddr = b.AddOp3(Opcode.Ne, nameReg, 0, nameReg + 1);
            b.AddOp4Str(Opcode.String8, 0, nameReg + 2, 0, "index");
            b.AddOp3(Opcode.Column, 0, 0, nameReg + 1);
            int neType = b.AddOp3(Opcode.Ne, nameReg + 2, 0, nameReg + 1);
            b.AddOp1(Opcode.Delete, 0);
            b.AddOp2(Opcode.Goto, 0, endLbl);
            b.JumpHere(neType);
            b.JumpHere(neAddr);
            b.AddOp2(Opcode.Next, 0, loopTop);
            b.ResolveLabel(endLbl);
            b.AddOp1(Opcode.Close, 0);
            if (indexRootPage > 0)
            {
                int movedRootReg = b.AllocReg(1);
                b.AddOp2(Opcode.Destroy, indexRootPage, movedRootReg);
            }
        }

        if (indexExists || !di.IfExists) EmitSchemaCookieIncrement(b);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void CompileAlterTable(AlterTableStmt alt, VdbeBuilder b, DatabaseSchema schema)
    {
        b.AddOp3(Opcode.Transaction, 0, 1, 0);
        var table = schema.FindTable(alt.Table, alt.Schema ?? "main");
        if (table == null) throw new SatsaviDB.SatsaviException($"No such table: {alt.Table}");
        switch (alt.Action)
        {
            case AlterAction.Rename:
                {
                    string oldName = table.Name;
                    string newName = alt.NewTableName!;
                    schema.RemoveTable(oldName, table.Schema);
                    table.Name = newName;
                    schema.AddTable(table);

                    foreach (var v in schema.AllTables())
                    {
                        if (!v.IsView || v.ViewSql == null) continue;
                        v.ViewSql = ReplaceTableNameInSql(v.ViewSql, oldName, newName);
                    }
                    break;
                }
            case AlterAction.RenameColumn:
                {
                    var col = table.FindColumn(alt.OldColumnName!);
                    if (col != null) col.Name = alt.NewColumnName!;
                    table.InvalidateColumnCache();
                    break;
                }
            case AlterAction.AddColumn:
                {
                    var cd = alt.NewColumn!;
                    table.Columns.Add(new ColumnInfo
                    {
                        Name = cd.Name,
                        TypeName = cd.TypeName,
                        Index = table.Columns.Count,
                        NotNull = cd.NotNull,
                        DefaultExpr = cd.DefaultExpr,
                    });
                    break;
                }
            case AlterAction.DropColumn:
                {
                    string dropColName = alt.DropColumnName!;
                    int dropIdx = table.ColumnIndex(dropColName);
                    if (dropIdx < 0)
                        throw new SatsaviException($"no such column: \"{dropColName}\"");

                    if (table.Columns.Count == 1)
                        throw new SatsaviException($"cannot drop column \"{dropColName}\": it is the only column");

                    var dropCol = table.Columns[dropIdx];
                    if (dropCol.PrimaryKey || table.PkColumnIndex == dropIdx)
                        throw new SatsaviException($"cannot drop column \"{dropColName}\": it is part of the PRIMARY KEY");

                    var referencingIndexes = schema.IndexesForTable(alt.Table!)
                        .Where(ix => ix.Columns.Any(c =>
                            string.Equals(c, dropColName, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
                    if (referencingIndexes.Count > 0)
                        throw new SatsaviException(
                            $"cannot drop column \"{dropColName}\": used in index \"{referencingIndexes[0].Name}\"");

                    bool usedInFk = table.ForeignKeys.Any(fk =>
                        fk.LocalColIndex == dropIdx);
                    if (!usedInFk)
                        usedInFk = schema.AllTables().Any(t2 =>
                            t2.ForeignKeys.Any(fk2 =>
                                string.Equals(fk2.ParentTable, alt.Table, StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(fk2.ParentColName, dropColName, StringComparison.OrdinalIgnoreCase)));
                    if (usedInFk)
                        throw new SatsaviException(
                            $"cannot drop column \"{dropColName}\": used in a foreign key constraint");

                    bool usedInGenerated = table.Columns.Any(c =>
                        c.IsGenerated && c.GeneratedExpr != null &&
                        ExprReferencesColumn(c.GeneratedExpr, dropColName));
                    if (usedInGenerated)
                        throw new SatsaviException(
                            $"cannot drop column \"{dropColName}\": used in a generated column expression");

                    bool usedInCheck = table.CheckExprs.Any(ce =>
                        ExprReferencesColumn(ce, dropColName));
                    if (usedInCheck)
                        throw new SatsaviException(
                            $"cannot drop column \"{dropColName}\": used in a CHECK constraint");

                    int oldColCount = table.Columns.Count;
                    int rootPage = table.RootPage > 0 ? table.RootPage : 1;
                    int newColCount = oldColCount - 1;

                    int initAddr2 = b.AddOp1(Opcode.Init, 0);
                    b.JumpHere(initAddr2);
                    b.AddOp3(Opcode.Transaction, 0, 1, 0);

                    int rdCur = 0, wrCur = 1;
                    b.AllocCursor(2);
                    b.AddOp3(Opcode.OpenRead, rdCur, rootPage, 0);
                    b.AddOp3(Opcode.OpenWrite, wrCur, rootPage, 0);

                    int colBase = b.AllocReg(Math.Max(newColCount, 1));
                    int rowidReg = b.AllocReg(1);
                    int recReg = b.AllocReg(1);

                    int endLbl = b.MakeLabel();
                    b.AddOp2(Opcode.Rewind, rdCur, endLbl);
                    int loopTop = b.Vdbe.NOp;

                    int newIdx2 = 0;
                    for (int ci2 = 0; ci2 < oldColCount; ci2++)
                    {
                        if (ci2 == dropIdx) continue;
                        b.AddOp3(Opcode.Column, rdCur, ci2, colBase + newIdx2);
                        newIdx2++;
                    }
                    b.AddOp2(Opcode.Rowid, rdCur, rowidReg);
                    b.AddOp3(Opcode.MakeRecord, colBase, Math.Max(newColCount, 1), recReg);
                    b.AddOp3(Opcode.Insert, wrCur, recReg, rowidReg);

                    b.AddOp2(Opcode.Next, rdCur, loopTop);
                    b.ResolveLabel(endLbl);
                    b.AddOp1(Opcode.Close, rdCur);
                    b.AddOp1(Opcode.Close, wrCur);

                    table.Columns.RemoveAt(dropIdx);
                    for (int i = 0; i < table.Columns.Count; i++) table.Columns[i].Index = i;
                    if (table.PkColumnIndex > dropIdx) table.PkColumnIndex--;

                    foreach (var ix in schema.IndexesForTable(alt.Table!).ToList())
                    {
                        for (int ki = 0; ki < ix.ColumnIndexes.Count; ki++)
                            if (ix.ColumnIndexes[ki] > dropIdx) ix.ColumnIndexes[ki]--;
                    }

                    EmitSchemaCookieIncrement(b);
                    b.AddOp0(Opcode.Halt);
                    break;
                }
            case AlterAction.DropConstraint:
                {
                    if (alt.ConstraintName != null)
                        table.CheckExprs.RemoveAll(e => string.Equals(e.Alias, alt.ConstraintName, StringComparison.OrdinalIgnoreCase));
                    break;
                }
            case AlterAction.AlterColumnDropNotNull:
                {
                    var col = table.FindColumn(alt.AlterColumnName!);
                    if (col == null) throw new SatsaviException($"no such column: {alt.AlterColumnName}");
                    col.NotNull = false;
                    break;
                }
            case AlterAction.AlterColumnSetNotNull:
                {
                    var col = table.FindColumn(alt.AlterColumnName!);
                    if (col == null) throw new SatsaviException($"no such column: {alt.AlterColumnName}");
                    col.NotNull = true;
                    break;
                }
            case AlterAction.AddConstraintCheck:
                {
                    var expr = alt.AddCheckExpr!;
                    expr.Alias = alt.ConstraintName;
                    table.CheckExprs.Add(expr);
                    break;
                }
        }
        EmitSchemaCookieIncrement(b);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static bool ExprReferencesColumn(Expr? e, string colName)
        => PhysicalSelectCompiler.ExprReferencesColumn(e, colName);

    private static void EmitSchemaCookieIncrement(VdbeBuilder b)
    {
        int cookie = b.AllocReg(1);
        b.AddOp3(Opcode.ReadCookie, 0, cookie, 1);
        b.AddOp2(Opcode.AddImm, cookie, 1);
        b.AddOp3(Opcode.SetCookie, 0, cookie, 1);
    }

    private static string ReconstructCreateTableSql(CreateTableStmt ct)
        => PhysicalSelectCompiler.ReconstructCreateTableSql(ct);

    private static string ReplaceTableNameInSql(string sql, string oldName, string newName)
        => PhysicalSelectCompiler.ReplaceTableNameInSql(sql, oldName, newName);

    private static string ReconstructCreateIndexSql(CreateIndexStmt ci)
        => PhysicalSelectCompiler.ReconstructCreateIndexSql(ci);

    private static List<ResultColumn> ExpandResultColumns(List<ResultColumn> cols, CompileContext ctx)
        => PhysicalSelectCompiler.ExpandResultColumns(cols, ctx);

}
