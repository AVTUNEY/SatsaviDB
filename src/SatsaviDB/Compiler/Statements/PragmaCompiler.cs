using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static class PragmaCompiler
{
    internal static void Compile(PragmaStmt pr, VdbeBuilder b, DatabaseSchema schema)
        => CompilePragma(pr, b, schema);

    private static void CompilePragma(PragmaStmt pr, VdbeBuilder b, DatabaseSchema schema)
    {
        string name = SqlIdentifier.ToLowerAscii(pr.Name);

        switch (name)
        {

            case "table_info":
            case "table_xinfo":
                {
                    string tblName = pr.Value is Expr vExpr ? ExprLiteralString(vExpr) ?? "" : "";
                    var tbl = schema.FindTable(tblName, pr.Schema ?? "main");
                    if (tbl == null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }

                    bool extended = name == "table_xinfo";
                    int columnCount = extended ? 7 : 6;
                    b.SetNumCols(columnCount);
                    b.SetColName(0, 0, "cid");
                    b.SetColName(1, 0, "name");
                    b.SetColName(2, 0, "type");
                    b.SetColName(3, 0, "notnull");
                    b.SetColName(4, 0, "dflt_value");
                    b.SetColName(5, 0, "pk");
                    if (extended)
                        b.SetColName(6, 0, "hidden");

                    foreach (TableInfoRow column in TableInfoRows(tbl, schema, extended))
                    {
                        int r = b.AllocReg(columnCount);
                        b.AddOp2(Opcode.Integer, column.Position, r);
                        b.AddOp4Str(Opcode.String8, 0, r + 1, 0, column.Name);
                        b.AddOp4Str(Opcode.String8, 0, r + 2, 0, column.Type);
                        b.AddOp2(Opcode.Integer, column.NotNull ? 1 : 0, r + 3);
                        if (column.Default != null)
                            b.AddOp4Str(Opcode.String8, 0, r + 4, 0, column.Default);
                        else
                            b.AddOp2(Opcode.Null, 0, r + 4);
                        b.AddOp2(Opcode.Integer, column.KeyPosition, r + 5);
                        if (extended)
                            b.AddOp2(Opcode.Integer, column.Hidden, r + 6);
                        b.AddOp2(Opcode.ResultRow, r, columnCount);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "foreign_key_list":
                {
                    string tblName = pr.Value is Expr vExpr2 ? ExprLiteralString(vExpr2) ?? "" : "";
                    var tbl = schema.FindTable(tblName, pr.Schema ?? "main");
                    if (tbl == null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }

                    b.SetNumCols(8);
                    b.SetColName(0, 0, "id");
                    b.SetColName(1, 0, "seq");
                    b.SetColName(2, 0, "table");
                    b.SetColName(3, 0, "from");
                    b.SetColName(4, 0, "to");
                    b.SetColName(5, 0, "on_update");
                    b.SetColName(6, 0, "on_delete");
                    b.SetColName(7, 0, "match");

                    for (int fi = tbl.ForeignKeys.Count - 1; fi >= 0; fi--)
                    {
                        var fk = tbl.ForeignKeys[fi];
                        int id = tbl.ForeignKeys.Count - 1 - fi;
                        for (int seq = 0; seq < fk.ChildColumns.Count; seq++)
                        {
                            int childColumn = fk.ChildColumns[seq];
                            string fromCol = childColumn >= 0 && childColumn < tbl.Columns.Count ? tbl.Columns[childColumn].Name : "";
                            int r = b.AllocReg(8);
                            b.AddOp2(Opcode.Integer, id, r);
                            b.AddOp2(Opcode.Integer, seq, r + 1);
                            b.AddOp4Str(Opcode.String8, 0, r + 2, 0, fk.ParentTable);
                            b.AddOp4Str(Opcode.String8, 0, r + 3, 0, fromCol);
                            if (seq < fk.ParentColumns.Count)
                                b.AddOp4Str(Opcode.String8, 0, r + 4, 0, fk.ParentColumns[seq]);
                            else
                                b.AddOp2(Opcode.Null, 0, r + 4);
                            b.AddOp4Str(Opcode.String8, 0, r + 5, 0, ForeignKeyActionText(fk.OnUpdate));
                            b.AddOp4Str(Opcode.String8, 0, r + 6, 0, ForeignKeyActionText(fk.OnDelete));
                            b.AddOp4Str(Opcode.String8, 0, r + 7, 0, "NONE");
                            b.AddOp2(Opcode.ResultRow, r, 8);
                        }
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "index_list":
                {
                    string tblName2 = pr.Value is Expr vExpr3 ? ExprLiteralString(vExpr3) ?? "" : "";
                    b.SetNumCols(5);
                    b.SetColName(0, 0, "seq");
                    b.SetColName(1, 0, "name");
                    b.SetColName(2, 0, "unique");
                    b.SetColName(3, 0, "origin");
                    b.SetColName(4, 0, "partial");
                    int seq = 0;
                    var indexedTable = schema.FindTable(tblName2, pr.Schema ?? "main");
                    foreach (IndexInfo idx in indexedTable == null ? [] : schema.IndexesForTable(indexedTable).Reverse())
                    {
                        int r = b.AllocReg(5);
                        b.AddOp2(Opcode.Integer, seq++, r);
                        b.AddOp4Str(Opcode.String8, 0, r + 1, 0, CatalogWriter.NameOf(idx));
                        b.AddOp2(Opcode.Integer, idx.Unique ? 1 : 0, r + 2);
                        b.AddOp4Str(Opcode.String8, 0, r + 3, 0, IndexOrigin(idx));
                        b.AddOp2(Opcode.Integer, idx.WhereExpr == null ? 0 : 1, r + 4);
                        b.AddOp2(Opcode.ResultRow, r, 5);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "database_list":
                {
                    b.SetNumCols(3);
                    b.SetColName(0, 0, "seq");
                    b.SetColName(1, 0, "name");
                    b.SetColName(2, 0, "file");
                    int r = b.AllocReg(3);
                    EmitDatabaseListRow(b, r, 0, "main", schema.MainFile);
                    int sequence = 2;
                    for (int i = 0; i < schema.AttachedSchemaNames.Count; i++)
                    {
                        string attachedName = schema.AttachedSchemaNames[i];
                        if (DdlCompiler.IsTempSchema(attachedName))
                            EmitDatabaseListRow(b, r, 1, attachedName, schema.AttachedSchemaFiles[i]);
                    }
                    for (int i = 0; i < schema.AttachedSchemaNames.Count; i++)
                    {
                        string attachedName = schema.AttachedSchemaNames[i];
                        if (!DdlCompiler.IsTempSchema(attachedName))
                            EmitDatabaseListRow(b, r, sequence++, attachedName, schema.AttachedSchemaFiles[i]);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "schema_version":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "schema_version");
                    if (pr.Value != null)
                    {
                        int newVal = pr.Value is Expr sv ? (int)(ExprLiteralInt(sv) ?? 0) : 0;
                        int r = b.AllocReg();
                        b.AddOp2(Opcode.Integer, newVal, r);
                        b.AddOp3(Opcode.SetCookie, 0, r, 1);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        int r = b.AllocReg();
                        b.AddOp3(Opcode.ReadCookie, 0, r, 1);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "user_version":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "user_version");
                    if (pr.Value != null)
                    {
                        int newVal = pr.Value is Expr uv ? (int)(ExprLiteralInt(uv) ?? 0) : 0;
                        int r = b.AllocReg();
                        b.AddOp2(Opcode.Integer, newVal, r);
                        b.AddOp3(Opcode.SetCookie, 0, r, 6);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        int r = b.AllocReg();
                        b.AddOp3(Opcode.ReadCookie, 0, r, 6);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "integrity_check":
            case "quick_check":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "integrity_check");
                    int r = b.AllocReg();
                    b.AddOp3(Opcode.IntegrityCk, 0, r, 0);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "foreign_keys":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        int enabled = PragmaBooleanValue(pr.Value as Expr) ? 1 : 0;
                        b.AddOp2(Opcode.Integer, enabled, r);
                        b.AddOp4Str(Opcode.SetDbFlag, enabled, r, 0, "foreign_keys");
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1);
                        b.SetColName(0, 0, "foreign_keys");
                        b.AddOp4Str(Opcode.GetDbFlag, 0, r, 0, "foreign_keys");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "journal_mode":
                {
                    int r = b.AllocReg();
                    int mode = -1;
                    if (pr.Value != null)
                    {
                        var requested = ExprLiteralString(pr.Value)?.ToLowerInvariant();
                        mode = requested switch
                        {
                            "delete" => 0,
                            "persist" => 1,
                            "off" => 2,
                            "truncate" => 3,
                            "memory" => 4,
                            "wal" => 5,
                            _ => -1,
                        };
                    }
                    b.AddOp3(Opcode.JournalMode, 0, r, mode);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "journal_mode");
                    return;
                }

            case "synchronous":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        b.AddOp4Str(Opcode.SetDbInt, ParseSynchronousLevel(pr.Value), r, 0, "synchronous");
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        b.AddOp4Str(Opcode.GetDbInt, 0, r, 0, "synchronous");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(1);
                        b.SetColName(0, 0, "synchronous");
                    }
                    return;
                }

            case "cache_size":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    int r = b.AllocReg();
                    b.AddOp4Str(Opcode.GetDbInt, 0, r, 0, "cache_size");
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "cache_size");
                    return;
                }

            case "page_size":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.ReadDbPageSize, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "page_size");
                    return;
                }

            case "application_id":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "application_id");
                    if (pr.Value != null)
                    {
                        var newAppId = pr.Value is Expr av ? (int)(ExprLiteralInt(av) ?? 0) : 0;
                        var r = b.AllocReg();
                        b.AddOp2(Opcode.Integer, newAppId, r);
                        b.AddOp3(Opcode.SetCookie, 0, r, 8);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(0);
                    }
                    else
                    {
                        var r = b.AllocReg();
                        b.AddOp3(Opcode.ReadCookie, 0, r, 8);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }


            case "index_info":
            case "index_xinfo":
                {
                    string idxName = pr.Value is Expr vIdx ? ExprLiteralString(vIdx) ?? "" : "";
                    var idx2 = schema.FindIndex(idxName, pr.Schema ?? "main");
                    bool withStorage = name == "index_xinfo";
                    string[] columnNames = TableFunctions.ColumnsOfPragma("pragma_" + name)!;
                    b.SetNumCols(columnNames.Length);
                    for (int i = 0; i < columnNames.Length; i++)
                        b.SetColName(i, 0, columnNames[i]);
                    if (idx2 != null)
                        EmitIndexColumns(idx2, schema.TableOf(idx2), withStorage, b);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "page_count":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "page_count");
                    var r = b.AllocReg();
                    b.AddOp2(Opcode.Pagecount, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "freelist_count":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "freelist_count");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Pagecount, 1, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "max_page_count":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "max_page_count");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 1073741823, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "busy_timeout":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        int timeout = pr.Value.Kind == ExprKind.Lit_Int ? (int)Math.Max(0, pr.Value.IntVal) : 0;
                        b.AddOp4Str(Opcode.SetDbInt, timeout, r, 0, "busy_timeout");
                        b.AddOp0(Opcode.Halt); b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, "timeout");
                        b.AddOp4Str(Opcode.GetDbInt, 0, r, 0, "busy_timeout");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "wal_autocheckpoint":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        int threshold = 1000;
                        if (pr.Value is Expr wacE && wacE.Kind == ExprKind.Lit_Int)
                            threshold = (int)wacE.IntVal;
                        b.AddOp4Str(Opcode.SetDbInt, threshold, r, 0, "wal_autocheckpoint");
                        b.AddOp0(Opcode.Halt); b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, "wal_autocheckpoint");
                        b.AddOp4Str(Opcode.GetDbInt, 0, r, 0, "wal_autocheckpoint");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "wal_checkpoint":
                {
                    b.SetNumCols(3);
                    b.SetColName(0, 0, "busy");
                    b.SetColName(1, 0, "log");
                    b.SetColName(2, 0, "checkpointed");
                    int mode = 0;
                    if (pr.Value is Expr modeExpr && modeExpr.Kind == ExprKind.Lit_String && modeExpr.StrVal != null)
                        mode = modeExpr.StrVal.ToUpperInvariant() switch
                        {
                            "FULL" => 1,
                            "RESTART" => 2,
                            "TRUNCATE" => 3,
                            _ => 0
                        };
                    int r = b.AllocReg(3);
                    b.AddOp3(Opcode.Checkpoint, r, mode, 0);
                    b.AddOp2(Opcode.ResultRow, r, 3);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "optimize":
                {
                    b.AddOp0(Opcode.Analyze);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(0);
                    return;
                }

            case "mmap_size":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "mmap_size");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "secure_delete":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "secure_delete");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "soft_heap_limit":
            case "hard_heap_limit":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, pr.Name);
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "threads":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "threads");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "data_version":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "data_version");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 1, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }


            case "ignore_check_constraints":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, "ignore_check_constraints");
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "shrink_memory":
                {
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(0);
                    return;
                }

            case "compile_options":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "compile_options");
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "stats":
                {
                    b.SetNumCols(4);
                    b.SetColName(0, 0, "tbl");
                    b.SetColName(1, 0, "idx");
                    b.SetColName(2, 0, "wdth");
                    b.SetColName(3, 0, "hght");
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "cell_size_check":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "cell_size_check");
                    return;
                }

            case "lock_status":
                {
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(2);
                    b.SetColName(0, 0, "database");
                    b.SetColName(0, 1, "status");
                    return;
                }

            case "table_list":
                {
                    b.SetNumCols(6);
                    b.SetColName(0, 0, "schema");
                    b.SetColName(1, 0, "name");
                    b.SetColName(2, 0, "type");
                    b.SetColName(3, 0, "ncol");
                    b.SetColName(4, 0, "wr");
                    b.SetColName(5, 0, "strict");
                    foreach (var tbl in schema.Tables)
                    {
                        int r = b.AllocReg(6);
                        b.AddOp4Str(Opcode.String8, 0, r, 0, tbl.Schema ?? "main");
                        b.AddOp4Str(Opcode.String8, 0, r + 1, 0, tbl.Name);
                        b.AddOp4Str(Opcode.String8, 0, r + 2, 0, "table");
                        b.AddOp2(Opcode.Integer, tbl.Columns.Count, r + 3);
                        b.AddOp2(Opcode.Integer, tbl.WithoutRowid ? 1 : 0, r + 4);
                        b.AddOp2(Opcode.Integer, 0, r + 5);
                        b.AddOp2(Opcode.ResultRow, r, 6);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "function_list":
                {
                    b.SetNumCols(4);
                    b.SetColName(0, 0, "name");
                    b.SetColName(1, 0, "builtin");
                    b.SetColName(2, 0, "type");
                    b.SetColName(3, 0, "enc");
                    foreach (var fnName in SatsaviDB.Functions.FunctionRegistry.GetAllNames())
                    {
                        int r = b.AllocReg(4);
                        b.AddOp4Str(Opcode.String8, 0, r, 0, fnName);
                        b.AddOp2(Opcode.Integer, 1, r + 1);
                        b.AddOp4Str(Opcode.String8, 0, r + 2, 0, "s");
                        b.AddOp4Str(Opcode.String8, 0, r + 3, 0, "utf8");
                        b.AddOp2(Opcode.ResultRow, r, 4);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "pragma_list":
                {
                    b.SetNumCols(1);
                    b.SetColName(0, 0, "name");
                    string[] pragmaNames = {
                    "analysis_limit", "application_id", "auto_vacuum", "automatic_index",
                    "busy_timeout", "cache_size", "cache_spill", "case_sensitive_like",
                    "cell_size_check",
                    "checkpoint_fullfsync", "collation_list", "compile_options", "count_changes",
                    "data_store_directory", "data_version", "database_list", "default_cache_size",
                    "defer_foreign_keys", "empty_result_callbacks", "encoding", "foreign_key_check",
                    "foreign_key_list", "foreign_keys", "freelist_count", "full_column_names",
                    "fullfsync", "function_list", "hard_heap_limit", "ignore_check_constraints",
                    "incremental_vacuum", "index_info", "index_list", "index_xinfo",
                    "integrity_check", "journal_mode", "journal_size_limit", "legacy_alter_table",
                    "legacy_file_format", "locking_mode", "lock_status", "log",
                    "max_page_count", "mmap_size", "module_list", "optimize",
                    "page_count", "page_size", "parser_trace", "pragma_list",
                    "query_only", "quick_check", "read_uncommitted", "recursive_triggers",
                    "reverse_unordered_selects", "schema_version", "secure_delete",
                    "short_column_names", "shrink_memory", "soft_heap_limit", "stats",
                    "synchronous", "table_info", "table_list", "table_xinfo",
                    "temp_store", "temp_store_directory", "threads", "trusted_schema",
                    "user_version", "vdbe_addoptrace", "vdbe_debug", "vdbe_listing",
                    "vdbe_trace", "wal_autocheckpoint", "wal_checkpoint", "wal_hook",
                    "writable_schema"
                };
                    foreach (var pn in pragmaNames)
                    {
                        int r = b.AllocReg(1);
                        b.AddOp4Str(Opcode.String8, 0, r, 0, pn);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "analysis_limit":
            case "automatic_index":
            case "cache_spill":
            case "checkpoint_fullfsync":
            case "count_changes":
            case "default_cache_size":
            case "empty_result_callbacks":
            case "fullfsync":
            case "journal_size_limit":
            case "legacy_alter_table":
            case "legacy_file_format":
            case "reverse_unordered_selects":
            case "short_column_names":
            case "temp_store_directory":
            case "trusted_schema":
            case "vdbe_addoptrace":
            case "vdbe_debug":
            case "wal_hook":
                {
                    if (pr.Value != null) { b.AddOp0(Opcode.Halt); b.SetNumCols(0); return; }
                    b.SetNumCols(1); b.SetColName(0, 0, pr.Name);
                    int r = b.AllocReg();
                    b.AddOp2(Opcode.Integer, 0, r);
                    b.AddOp2(Opcode.ResultRow, r, 1);
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "parser_trace":
            case "query_only":
            case "vdbe_listing":
            case "vdbe_trace":
            case "case_sensitive_like":
            case "writable_schema":
            case "recursive_triggers":
            case "read_uncommitted":
            case "defer_foreign_keys":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        int vv = PragmaBooleanValue(pr.Value as Expr) ? 1 : 0;
                        b.AddOp2(Opcode.Integer, vv, r);
                        b.AddOp4Str(Opcode.SetDbFlag, vv, r, 0, pr.Name);
                        b.AddOp0(Opcode.Halt); b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, pr.Name);
                        b.AddOp4Str(Opcode.GetDbFlag, 0, r, 0, pr.Name);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "auto_vacuum":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        int vv = 0;
                        if (pr.Value is Expr avE)
                        {
                            if (avE.Kind == ExprKind.Lit_Int) vv = (int)avE.IntVal;
                            else if (avE.Kind == ExprKind.Lit_String && avE.StrVal != null)
                                vv = avE.StrVal.ToLowerInvariant() switch { "none" => 0, "full" => 1, "incremental" => 2, _ => int.TryParse(avE.StrVal, out var pi) ? pi : 0 };
                        }
                        b.AddOp2(Opcode.Integer, vv, r);
                        b.AddOp4Str(Opcode.SetDbInt, vv, r, 0, "auto_vacuum");
                        b.AddOp0(Opcode.Halt); b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, "auto_vacuum");
                        b.AddOp4Str(Opcode.GetDbInt, 0, r, 0, "auto_vacuum");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "locking_mode":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        string lmVal = "normal";
                        if (pr.Value is Expr lmE && lmE.Kind == ExprKind.Lit_String && lmE.StrVal != null)
                            lmVal = lmE.StrVal.ToLowerInvariant() is "exclusive" ? "exclusive" : "normal";
                        b.AddOp4Str(Opcode.SetDbStr, 0, r, 0, $"locking_mode|||{lmVal}");
                        b.AddOp4Str(Opcode.String8, 0, r, 0, lmVal);
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.SetNumCols(1); b.SetColName(0, 0, "locking_mode");
                        b.AddOp0(Opcode.Halt);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, "locking_mode");
                        b.AddOp4Str(Opcode.GetDbStr, 0, r, 0, "locking_mode");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "encoding":
                {
                    int r = b.AllocReg();
                    if (pr.Value != null)
                    {
                        string encVal = "UTF-8";
                        if (pr.Value is Expr encE && encE.Kind == ExprKind.Lit_String && encE.StrVal != null)
                            encVal = encE.StrVal.ToUpperInvariant() is "UTF-16" or "UTF-16LE" or "UTF-16BE" ? encE.StrVal.ToUpper() : "UTF-8";
                        b.AddOp4Str(Opcode.SetDbStr, 0, r, 0, $"encoding|||{encVal}");
                        b.AddOp0(Opcode.Halt); b.SetNumCols(0);
                    }
                    else
                    {
                        b.SetNumCols(1); b.SetColName(0, 0, "encoding");
                        b.AddOp4Str(Opcode.GetDbStr, 0, r, 0, "encoding");
                        b.AddOp2(Opcode.ResultRow, r, 1);
                        b.AddOp0(Opcode.Halt);
                    }
                    return;
                }

            case "temp_store":
                b.AddOp0(Opcode.Halt); b.SetNumCols(0); return;

            case "data_store_directory":
                b.AddOp0(Opcode.Halt); b.SetNumCols(0); return;

            case "collation_list":
                {
                    b.SetNumCols(2);
                    b.SetColName(0, 0, "seq");
                    b.SetColName(1, 0, "name");
                    string[] colls = { "BINARY", "NOCASE", "RTRIM" };
                    for (int ci = 0; ci < colls.Length; ci++)
                    {
                        int cr = b.AllocReg(2);
                        b.AddOp2(Opcode.Integer, ci, cr);
                        b.AddOp4Str(Opcode.String8, 0, cr + 1, 0, colls[ci]);
                        b.AddOp2(Opcode.ResultRow, cr, 2);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "module_list":
                {
                    b.SetNumCols(1); b.SetColName(0, 0, "name");
                    foreach (var mn in new[] { "json_each", "json_tree", "jsonb_each", "jsonb_tree" })
                    {
                        int mr = b.AllocReg(1);
                        b.AddOp4Str(Opcode.String8, 0, mr, 0, mn);
                        b.AddOp2(Opcode.ResultRow, mr, 1);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "foreign_key_check":
                {
                    b.SetNumCols(4);
                    b.SetColName(0, 0, "table");
                    b.SetColName(1, 0, "rowid");
                    b.SetColName(2, 0, "parent");
                    b.SetColName(3, 0, "fkid");
                    string? fkTblTarget = pr.Value is Expr fkExpr ? ExprLiteralString(fkExpr) : null;
                    string checkSql = DmlCompiler.ForeignKeyCheckQuery(schema, string.IsNullOrEmpty(fkTblTarget) ? null : fkTblTarget);
                    if (checkSql.Length > 0)
                    {
                        var baseReg = b.AllocReg(4);
                        b.AllocCursor(1);
                        b.AddOp2(Opcode.OpenEphemeral, 0, 4);
                        b.AddOp4Str(Opcode.SubQueryEval, 0, 0, 0, checkSql);
                        int end = b.MakeLabel();
                        b.AddOp2(Opcode.Rewind, 0, end);
                        int top = b.Vdbe.NOp;
                        for (int i = 0; i < 4; i++)
                            b.AddOp3(Opcode.Column, 0, i, baseReg + i);
                        b.AddOp2(Opcode.ResultRow, baseReg, 4);
                        b.AddOp2(Opcode.Next, 0, top);
                        b.ResolveLabel(end);
                    }
                    b.AddOp0(Opcode.Halt);
                    return;
                }

            case "incremental_vacuum":
                b.AddOp0(Opcode.Halt); b.SetNumCols(0); return;

            default:
                {
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(0);
                    return;
                }
        }
    }

    private static string? ExprLiteralString(Expr e)
        => PhysicalSelectCompiler.ExprLiteralString(e);

    private static long? ExprLiteralInt(Expr e)
        => PhysicalSelectCompiler.ExprLiteralInt(e);

    private static int ParseSynchronousLevel(Expr expression)
    {
        if (ExprLiteralInt(expression) is long numeric)
            return Math.Clamp((int)numeric, 0, 3);

        string value = (ExprLiteralString(expression) ?? expression.Name ?? "")
            .Trim().ToUpperInvariant();
        return value switch
        {
            "OFF" => 0,
            "NORMAL" => 1,
            "FULL" => 2,
            "EXTRA" => 3,
            _ => throw new SatsaviException($"unknown synchronous mode: {value}", ResultCode.Error),
        };
    }


    private static string IndexOrigin(IndexInfo index)
        => index.IsPrimaryKey ? "pk" : index.IsAutoIndex ? "u" : "c";

    private static void EmitIndexColumns(IndexInfo index, TableInfo? table, bool withStorage, VdbeBuilder b)
    {
        for (int i = 0; i < index.Columns.Count; i++)
        {
            string column = index.Columns[i];
            Expr? expression = i < index.ColumnExprs.Count ? index.ColumnExprs[i] : null;
            if (expression is { Kind: ExprKind.Column } && table != null)
            {
                column = expression.Name ?? "";
                expression = null;
            }

            int position = expression != null ? -2 : table?.ColumnIndex(column) ?? -1;
            EmitIndexColumn(i, position, expression == null ? column : null, index, i, withStorage, b);
        }

        if (!withStorage || table == null)
            return;
        if (!table.WithoutRowid)
        {
            EmitIndexColumn(index.Columns.Count, -1, null, index, NotAKey, withStorage, b);
            return;
        }

        int next = index.Columns.Count;
        foreach (int key in table.PrimaryKeyColumns)
        {
            if (!index.Columns.Exists(name => SqlIdentifier.Equals(name, table.Columns[key].Name)))
                EmitIndexColumn(next++, key, table.Columns[key].Name, index, NotAKey, withStorage, b);
        }
    }

    private const int NotAKey = -1;

    private static void EmitIndexColumn(
        int sequence, int position, string? name, IndexInfo index, int key, bool withStorage, VdbeBuilder b)
    {
        int row = b.AllocReg(withStorage ? 6 : 3);
        b.AddOp2(Opcode.Integer, sequence, row);
        b.AddOp2(Opcode.Integer, position, row + 1);
        if (name == null)
            b.AddOp2(Opcode.Null, 0, row + 2);
        else
            b.AddOp4Str(Opcode.String8, 0, row + 2, 0, name);
        if (withStorage)
        {
            b.AddOp2(Opcode.Integer, key >= 0 && index.Descending.ElementAtOrDefault(key) ? 1 : 0, row + 3);
            b.AddOp4Str(Opcode.String8, 0, row + 4, 0, (key >= 0 ? index.KeyCollations.ElementAtOrDefault(key) : null) ?? "BINARY");
            b.AddOp2(Opcode.Integer, key >= 0 ? 1 : 0, row + 5);
        }

        b.AddOp2(Opcode.ResultRow, row, withStorage ? 6 : 3);
    }

    private static string ForeignKeyActionText(FkAction action) => action switch
    {
        FkAction.Cascade => "CASCADE",
        FkAction.SetNull => "SET NULL",
        FkAction.SetDefault => "SET DEFAULT",
        FkAction.Restrict => "RESTRICT",
        _ => "NO ACTION",
    };

    internal readonly record struct TableInfoRow(
        int Position, string Name, string Type, bool NotNull, string? Default, int KeyPosition, int Hidden);

    internal static List<TableInfoRow> TableInfoRows(TableInfo table, DatabaseSchema schema, bool extended)
    {
        var rows = new List<TableInfoRow>(table.Columns.Count);
        if (table.IsView && DerivedTableColumns.ViewSelect(table) is { } body &&
            DerivedTableColumns.OutputNames(body, schema, null) is { } names)
        {
            for (int i = 0; i < names.Count; i++)
                rows.Add(new TableInfoRow(i, names[i],
                    DisplayedColumnType(DeclaredColumnTypes.Of(body, i, schema, null)), false, null, 0, 0));
            return rows;
        }

        for (int i = 0; i < table.Columns.Count; i++)
        {
            ColumnInfo column = table.Columns[i];
            int hidden = column.IsGenerated ? (column.IsStored ? 3 : 2) : 0;
            if (hidden == 0 || extended)
                rows.Add(new TableInfoRow(rows.Count, column.Name, DisplayedColumnType(column.TypeName), column.NotNull,
                    column.DefaultValue, PrimaryKeyPosition(table, i, column), hidden));
        }

        return rows;
    }

    private static string DisplayedColumnType(string? typeName)
    {
        if (string.IsNullOrEmpty(typeName))
            return "";
        foreach (string standard in StandardColumnTypes)
        {
            if (SqlIdentifier.Equals(typeName, standard))
                return standard;
        }

        return typeName;
    }

    private static readonly string[] StandardColumnTypes = ["ANY", "BLOB", "INT", "INTEGER", "REAL", "TEXT"];

    private static int PrimaryKeyPosition(TableInfo table, int column, ColumnInfo info)
    {
        int position = table.PrimaryKeyColumns.IndexOf(column);
        if (position >= 0)
            return position + 1;
        return info.PrimaryKey ? 1 : 0;
    }

    private static bool PragmaBooleanValue(Expr? value)
    {
        if (value == null)
            return false;
        if (value.Kind == ExprKind.Lit_Int)
            return value.IntVal != 0;
        string text = (value.Kind == ExprKind.Lit_String ? value.StrVal : value.Name) ?? string.Empty;
        if (long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long number))
            return number != 0;
        return SqlIdentifier.Equals(text, "on") ||
               SqlIdentifier.Equals(text, "true") ||
               SqlIdentifier.Equals(text, "yes") ||
               SqlIdentifier.Equals(text, "full") ||
               SqlIdentifier.Equals(text, "extra");
    }

    private static void EmitDatabaseListRow(VdbeBuilder b, int register, int sequence, string name, string file)
    {
        b.AddOp2(Opcode.Integer, sequence, register);
        b.AddOp4Str(Opcode.String8, 0, register + 1, 0, name);
        b.AddOp4Str(Opcode.String8, 0, register + 2, 0, file);
        b.AddOp2(Opcode.ResultRow, register, 3);
    }
}
