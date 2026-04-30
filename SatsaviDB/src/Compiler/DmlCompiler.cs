using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

internal static class DmlCompiler
{
    internal static void Compile(InsertStmt ins, VdbeBuilder b, DatabaseSchema schema)
        => CompileInsert(ins, b, schema);

    internal static void Compile(UpdateStmt upd, VdbeBuilder b, DatabaseSchema schema)
        => CompileUpdate(upd, b, schema);

    internal static void Compile(DeleteStmt del, VdbeBuilder b, DatabaseSchema schema)
        => CompileDelete(del, b, schema);

    private static void CompileInsert(InsertStmt ins, VdbeBuilder b, DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var table = schema.FindTable(ins.Table, ins.Schema ?? "main");
        int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
        int cursor = 0;

        if (table?.IsView == true)
        {
            var ioTriggers = schema.TriggersForTable(ins.Table, TriggerEvent.Insert, TriggerTiming.InsteadOf).ToList();
            if (ioTriggers.Count > 0)
            {
                var ctx2 = new CompileContext { Builder = b, Schema = schema };
                int nViewCols = table.Columns.Count > 0 ? table.Columns.Count
                    : (ins.Columns?.Count > 0 ? ins.Columns.Count : ins.Values?.FirstOrDefault()?.Count ?? 0);
                if (ins.Values != null && ins.Values.Count > 0)
                {
                    foreach (var row in ins.Values)
                    {
                        int newReg = ctx2.AllocTemp(Math.Max(nViewCols, row.Count));
                        for (int ci = 0; ci < row.Count; ci++)
                            ExprCompiler.Compile(row[ci], newReg + ci, ctx2);
                        TriggerCompiler.EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.InsteadOf, schema, b,
                            newRowBase: newReg, nCols: Math.Max(nViewCols, row.Count));
                    }
                }
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(0);
                return;
            }
        }

        if (table?.IsFts5 == true || table?.IsRTree == true)
            b.AddOp4Str(Opcode.OpenWrite, cursor, 0, 0, ins.Table);
        else
        {
            bool insIsAttached = table != null &&
                                 !string.IsNullOrEmpty(table.Schema) &&
                                 !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (insIsAttached)
                b.AddOp4Str(Opcode.OpenWrite, cursor, rootPage, 0, $"{table!.Schema}.{ins.Table}");
            else
                b.AddOp3(Opcode.OpenWrite, cursor, rootPage, 0);
        }

        var ctx = new CompileContext { Builder = b, Schema = schema };
        if (table != null) ctx.Tables.Add((ins.Table, table, cursor));

        if (ins.Ctes != null && ins.Ctes.Count > 0)
            SetupDmlCtes(ins.Ctes, ctx, b, schema, 200);

        var insIndexes = schema.IndexesForTable(ins.Table).ToList();
        const int insIdxBase = 100;
        for (int ii = 0; ii < insIndexes.Count; ii++)
            b.AddOp4Str(Opcode.OpenIndex, insIdxBase + ii, 0, 0, insIndexes[ii].Name);

        void EmitIdxInserts(int baseReg, int nFullCols2, int rowidReg2)
        {
            for (int ii = 0; ii < insIndexes.Count; ii++)
            {
                var idx2 = insIndexes[ii];
                int nKeyCols = idx2.Columns.Count;
                int keyReg = ctx.AllocTemp(nKeyCols + 1);
                var exprCtx = new CompileContext(ctx) { RowBaseReg = baseReg, RowTable = table, RowTableName = ins.Table };
                for (int ki = 0; ki < nKeyCols; ki++)
                {
                    var colExpr = ki < idx2.ColumnExprs.Count ? idx2.ColumnExprs[ki] : null;
                    if (colExpr != null)
                    {
                        ExprCompiler.Compile(colExpr, keyReg + ki, exprCtx);
                    }
                    else
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nFullCols2) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, baseReg + colIdx2, keyReg + ki);
                    }
                }
                b.AddOp2(Opcode.SCopy, rowidReg2, keyReg + nKeyCols);
                b.AddOp3(Opcode.IdxInsert, insIdxBase + ii, keyReg, nKeyCols);
            }
        }



        void EmitIdxConflictChecks(int baseReg, int nFullCols2, int skipLabel)
        {
            for (int ii = 0; ii < insIndexes.Count; ii++)
            {
                var idx2 = insIndexes[ii];
                if (!idx2.Unique) continue;
                int nKeyCols = idx2.Columns.Count;
                int keyReg = ctx.AllocTemp(nKeyCols);
                var exprCtx = new CompileContext(ctx) { RowBaseReg = baseReg, RowTable = table, RowTableName = ins.Table };
                for (int ki = 0; ki < nKeyCols; ki++)
                {
                    var colExpr = ki < idx2.ColumnExprs.Count ? idx2.ColumnExprs[ki] : null;
                    if (colExpr != null)
                    {
                        ExprCompiler.Compile(colExpr, keyReg + ki, exprCtx);
                    }
                    else
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nFullCols2) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, baseReg + colIdx2, keyReg + ki);
                    }
                }
                b.AddOp4Int(Opcode.IdxConflict, insIdxBase + ii, skipLabel, keyReg, nKeyCols);
            }
        }

        if (ins.DefaultValues)
        {
            int nFullCols = table?.Columns.Count ?? 1;
            int baseReg = ctx.AllocTemp(nFullCols);
            int rowidReg = ctx.AllocTemp();
            int recReg = ctx.AllocTemp();
            b.AddOp3(Opcode.NewRowid, cursor, rowidReg, 0);
            for (int ci = 0; ci < nFullCols; ci++)
            {
                var col = table?.Columns[ci];
                if (col?.DefaultExpr != null)
                    ExprCompiler.Compile(col.DefaultExpr, baseReg + ci, ctx);
                else
                    b.AddOp2(Opcode.Null, 0, baseReg + ci);
            }
            b.AddOp3(Opcode.MakeRecord, baseReg, nFullCols, recReg);
            b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
        }
        else if (ins.Values != null)
        {

            int pkColIdx = -1;
            if (table != null)
            {
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    if (table.Columns[ci].PrimaryKey) { pkColIdx = ci; break; }
                if (pkColIdx < 0 && table.WithoutRowid && table.PkColumnIndex >= 0)
                    pkColIdx = table.PkColumnIndex;
            }

            foreach (var row in ins.Values)
            {

                int nFullCols = table?.Columns.Count ?? 0;
                if (nFullCols == 0) nFullCols = row.Count;

                int baseReg = ctx.AllocTemp(nFullCols);
                int rowidReg = ctx.AllocTemp();
                int recReg = ctx.AllocTemp();

                for (int ci = 0; ci < nFullCols; ci++)
                    b.AddOp2(Opcode.Null, 0, baseReg + ci);

                if (ins.Columns != null && table != null)
                {
                    for (int vi = 0; vi < Math.Min(ins.Columns.Count, row.Count); vi++)
                    {
                        int colIdx = table.ColumnIndex(ins.Columns[vi]);
                        if (colIdx >= 0)
                            ExprCompiler.Compile(row[vi], baseReg + colIdx, ctx);
                    }
                }
                else if (table != null)
                {

                    int userIdx = 0;
                    for (int ci = 0; ci < table.Columns.Count && userIdx < row.Count; ci++)
                    {
                        if (!table.Columns[ci].IsGenerated)
                        {
                            ExprCompiler.Compile(row[userIdx], baseReg + ci, ctx);
                            userIdx++;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i < row.Count; i++)
                        ExprCompiler.Compile(row[i], baseReg + i, ctx);
                }

                if (table != null)
                {
                    var genCtx = new CompileContext
                    {
                        Builder = b,
                        Schema = schema,
                        RowBaseReg = baseReg,
                        RowTable = table,
                        RowTableName = ins.Table
                    };
                    genCtx.Tables.Add((ins.Table, table, cursor));

                    for (int ci = 0; ci < table.Columns.Count; ci++)
                    {
                        var col = table.Columns[ci];
                        if (col.DefaultExpr == null || col.IsGenerated) continue;
                        int skipDefault = b.AddOp2(Opcode.NotNull, baseReg + ci, 0);
                        ExprCompiler.Compile(col.DefaultExpr, baseReg + ci, genCtx);
                        b.JumpHere(skipDefault);
                    }

                    for (int ci = 0; ci < table.Columns.Count; ci++)
                    {
                        var col = table.Columns[ci];
                        if (col.IsGenerated && col.IsStored && col.GeneratedExpr != null)
                            ExprCompiler.Compile(col.GeneratedExpr, baseReg + ci, genCtx);
                    }
                }


                if (table != null && table.IsStrict)
                    EmitStrictTypeChecks(table, baseReg, b);

                bool usesPk = pkColIdx >= 0 && pkColIdx < nFullCols;
                if (usesPk)
                    b.AddOp2(Opcode.SCopy, baseReg + pkColIdx, rowidReg);
                else
                    b.AddOp3(Opcode.NewRowid, cursor, rowidReg, 0);

                EmitCheckConstraints(table, baseReg, ins.Table, ctx, b, schema);

                EmitForeignKeyInsertCheck(table, baseReg, cursor + 1, ctx, b, schema);

                if ((ins.OnConflict == ConflictClause.Ignore || ins.UpsertDoNothing) && usesPk)
                {

                    int skipLabel = b.MakeLabel();
                    b.AddOp3(Opcode.Found, cursor, skipLabel, rowidReg);

                    EmitIdxConflictChecks(baseReg, nFullCols, skipLabel);
                    TriggerCompiler.EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.Before, schema, b,
                        newRowBase: baseReg, nCols: nFullCols);
                    b.AddOp3(Opcode.MakeRecord, baseReg, nFullCols, recReg);
                    b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
                    EmitIdxInserts(baseReg, nFullCols, rowidReg);
                    if (ins.Returning != null && ins.Returning.Count > 0)
                        EmitReturningFromRegs(ins.Returning, baseReg, nFullCols, rowidReg, table, ctx, b);
                    TriggerCompiler.EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.After, schema, b,
                        newRowBase: baseReg, nCols: nFullCols);
                    b.ResolveLabel(skipLabel);
                }
                else if (ins.UpsertSetClauses != null && ins.UpsertSetClauses.Count > 0 && usesPk)
                {

                    int existsLabel = b.MakeLabel();
                    int afterLabel = b.MakeLabel();
                    int conflictSkip = ins.UpsertConflictWhere != null ? b.MakeLabel() : -1;
                    b.AddOp3(Opcode.Found, cursor, existsLabel, rowidReg);

                    b.AddOp3(Opcode.MakeRecord, baseReg, nFullCols, recReg);
                    b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
                    EmitIdxInserts(baseReg, nFullCols, rowidReg);
                    if (ins.Returning != null && ins.Returning.Count > 0)
                        EmitReturningFromRegs(ins.Returning, baseReg, nFullCols, rowidReg, table, ctx, b);
                    b.AddOp2(Opcode.Goto, 0, afterLabel);
                    b.ResolveLabel(existsLabel);

                    if (ins.UpsertConflictWhere != null)
                    {
                        int cwReg = ctx.AllocTemp();
                        ExprCompiler.Compile(ins.UpsertConflictWhere, cwReg, ctx);
                        b.AddOp2(Opcode.IfNot, cwReg, afterLabel);
                    }

                    var colList = table?.Columns ?? new System.Collections.Generic.List<ColumnInfo>();
                    int nAllCols = colList.Count > 0 ? colList.Count : nFullCols;
                    int updBase = ctx.AllocTemp(nAllCols);
                    int updRowid = ctx.AllocTemp();
                    int updRec = ctx.AllocTemp();
                    b.AddOp2(Opcode.Rowid, cursor, updRowid);

                    for (int ci = 0; ci < nAllCols; ci++)
                        b.AddOp3(Opcode.Column, cursor, ci, updBase + ci);

                    var colNameToIdx = new System.Collections.Generic.Dictionary<string, int>(
                        System.StringComparer.OrdinalIgnoreCase);
                    for (int ci = 0; ci < colList.Count; ci++)
                        colNameToIdx[colList[ci].Name] = ci;

                    var excludedCtx = new CompileContext(ctx) { RowBaseReg = baseReg, RowTable = table, RowTableName = "excluded" };

                    if (ins.UpsertDoUpdateWhere != null)
                    {
                        int dwReg = excludedCtx.AllocTemp();
                        ExprCompiler.Compile(ins.UpsertDoUpdateWhere, dwReg, excludedCtx);
                        b.AddOp2(Opcode.IfNot, dwReg, afterLabel);
                    }

                    for (int si = 0; si < ins.UpsertSetClauses.Count; si++)
                    {
                        var (setCol, setExpr) = ins.UpsertSetClauses[si];
                        int colIdx = colNameToIdx.TryGetValue(setCol, out int ci2) ? ci2 : si;
                        ExprCompiler.Compile(setExpr, updBase + colIdx, excludedCtx);
                    }
                    b.AddOp3(Opcode.MakeRecord, updBase, nAllCols, updRec);
                    b.AddOp3(Opcode.Insert, cursor, updRec, updRowid);
                    EmitIdxInserts(updBase, nAllCols, updRowid);
                    if (ins.Returning != null && ins.Returning.Count > 0)
                        EmitReturningFromRegs(ins.Returning, updBase, nAllCols, updRowid, table, ctx, b);
                    b.ResolveLabel(afterLabel);
                }
                else
                {

                    if (ins.OnConflict == ConflictClause.Replace && usesPk)
                    {
                        int ifNotFoundL = b.MakeLabel();
                        b.AddOp3(Opcode.NotFound, cursor, ifNotFoundL, rowidReg);
                        b.AddOp2(Opcode.Delete, cursor, 0);
                        b.ResolveLabel(ifNotFoundL);
                    }
                    else if (usesPk && table != null && !table.WithoutRowid
                        && IsIntegerPrimaryKey(table.Columns[pkColIdx]))
                    {
                        int noDupLabel = b.MakeLabel();
                        b.AddOp3(Opcode.NotFound, cursor, noDupLabel, rowidReg);
                        b.AddOp4Str(Opcode.Halt, 1, 0, 0,
                            $"UNIQUE constraint failed: {ins.Table}.{table.Columns[pkColIdx].Name}");
                        b.ResolveLabel(noDupLabel);
                    }

                    bool hasIgnoreSkip = false;
                    int ignoreSkipLabel = 0;
                    if ((ins.OnConflict == ConflictClause.Ignore || ins.UpsertDoNothing) && !usesPk)
                    {
                        hasIgnoreSkip = true;
                        ignoreSkipLabel = b.MakeLabel();
                        EmitIdxConflictChecks(baseReg, nFullCols, ignoreSkipLabel);
                    }

                    TriggerCompiler.EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.Before, schema, b,
                        newRowBase: baseReg, nCols: nFullCols);
                    b.AddOp3(Opcode.MakeRecord, baseReg, nFullCols, recReg);
                    b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
                    EmitIdxInserts(baseReg, nFullCols, rowidReg);
                    if (ins.Returning != null && ins.Returning.Count > 0)
                        EmitReturningFromRegs(ins.Returning, baseReg, nFullCols, rowidReg, table, ctx, b);
                    TriggerCompiler.EmitTriggers(ins.Table, TriggerEvent.Insert, TriggerTiming.After, schema, b,
                        newRowBase: baseReg, nCols: nFullCols);
                    if (hasIgnoreSkip) b.ResolveLabel(ignoreSkipLabel);
                }
            }
        }
        else if (ins.SelectSource != null)
        {
            var sel = ins.SelectSource;
            int nextCursor = 1;
            var srcCursorMap = new List<(int cursor, int endLabel)>();
            var srcOpens = new List<(int cursor, int rootPage)>();
            
            var selCtx = new CompileContext { Builder = b, Schema = schema };
            selCtx.CteDefs = ctx.CteDefs;
            selCtx.CtePrefix = ctx.CtePrefix;

            foreach (var fi in sel.From)
            {
                if (fi.TableName != null)
                {
                    if (ctx.CteDefs.TryGetValue(fi.TableName, out var cteInfo))
                    {
                        selCtx.Tables.Add((fi.Alias ?? fi.TableName, cteInfo.ti, cteInfo.cursor));
                        int endLabel = b.MakeLabel();
                        srcCursorMap.Add((cteInfo.cursor, endLabel));
                    }
                    else
                    {
                        var srcTable = schema.FindTable(fi.TableName, fi.SchemaName ?? "main");
                        int srcCursor = nextCursor++;
                        int srcRoot = srcTable?.RootPage > 0 ? srcTable.RootPage : 1;
                        var srcTi = srcTable ?? MetadataCompiler.MakeStubTable(fi.TableName);
                        selCtx.Tables.Add((fi.Alias ?? fi.TableName, srcTi, srcCursor));
                        int endLabel = b.MakeLabel();
                        srcCursorMap.Add((srcCursor, endLabel));
                        srcOpens.Add((srcCursor, srcRoot));
                    }
                }
            }

            foreach (var (c, rp) in srcOpens)
                b.AddOp3(Opcode.OpenRead, c, rp, 0);

            var srcResultExprs = ExpandResultColumns(sel.Columns, selCtx);
            int nSrcCols = srcResultExprs.Count;
            int nFullCols = table?.Columns.Count ?? nSrcCols;
            if (nFullCols == 0) nFullCols = nSrcCols;

            int fullBaseReg = ctx.AllocTemp(Math.Max(nFullCols, 1));
            int rowidReg2 = ctx.AllocTemp();
            int recReg2 = ctx.AllocTemp();

            var colMap = new int[nSrcCols];
            if (ins.Columns != null && table != null)
            {
                for (int i = 0; i < nSrcCols; i++)
                    colMap[i] = i < ins.Columns.Count ? table.ColumnIndex(ins.Columns[i]) : i;
            }
            else
            {
                for (int i = 0; i < nSrcCols; i++) colMap[i] = i;
            }

            var srcLoopTops = new List<int>();
            for (int i = 0; i < srcCursorMap.Count; i++)
            {
                var (srcCursor, srcEndLabel) = srcCursorMap[i];
                b.AddOp2(Opcode.Rewind, srcCursor, srcEndLabel);
                srcLoopTops.Add(b.Vdbe.NOp);
            }

            int srcSkipLabel = b.MakeLabel();
            if (sel.Where != null)
            {
                int condReg2 = selCtx.AllocTemp();
                ExprCompiler.Compile(sel.Where, condReg2, selCtx);
                b.AddOp2(Opcode.IfNot, condReg2, srcSkipLabel);
            }

            if (ins.Columns != null)
                for (int i = 0; i < nFullCols; i++)
                    b.AddOp2(Opcode.Null, 0, fullBaseReg + i);

            for (int i = 0; i < nSrcCols; i++)
            {
                int targetIdx = colMap[i];
                if (targetIdx < 0 || targetIdx >= nFullCols) targetIdx = i < nFullCols ? i : 0;
                ExprCompiler.Compile(srcResultExprs[i].Expression!, fullBaseReg + targetIdx, selCtx);
            }

            b.AddOp3(Opcode.MakeRecord, fullBaseReg, Math.Max(nFullCols, 1), recReg2);
            int selPkColIdx = -1;
            if (table != null)
            {
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    if (table.Columns[ci].PrimaryKey) { selPkColIdx = ci; break; }
                if (selPkColIdx < 0 && table.WithoutRowid && table.PkColumnIndex >= 0)
                    selPkColIdx = table.PkColumnIndex;
            }
            if (selPkColIdx >= 0 && selPkColIdx < nFullCols)
                b.AddOp2(Opcode.SCopy, fullBaseReg + selPkColIdx, rowidReg2);
            else
                b.AddOp3(Opcode.NewRowid, cursor, rowidReg2, 0);
            b.AddOp3(Opcode.Insert, cursor, recReg2, rowidReg2);

            b.ResolveLabel(srcSkipLabel);

            for (int i = srcCursorMap.Count - 1; i >= 0; i--)
            {
                var (srcCursor2, srcEndLabel2) = srcCursorMap[i];
                b.AddOp2(Opcode.Next, srcCursor2, srcLoopTops[i]);
                b.ResolveLabel(srcEndLabel2);
            }
        }

        b.AddOp0(Opcode.Halt);
        int nRetCols = ins.Returning != null ? ins.Returning.Count : 0;
        b.SetNumCols(nRetCols);
    }

    private static void CompileUpdate(UpdateStmt upd, VdbeBuilder b, DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var table = schema.FindTable(upd.Table, upd.Schema ?? "main");
        int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
        int cursor = 0;

        if (table?.IsView == true && !string.IsNullOrEmpty(table.ViewSql))
        {
            var ioTriggers = schema.TriggersForTable(upd.Table, TriggerEvent.Update, TriggerTiming.InsteadOf,
                upd.Sets.Select(s => s.Col)).ToList();
            if (ioTriggers.Count > 0)
            {
                var ctx2 = new CompileContext { Builder = b, Schema = schema };
                int nCols2 = table.Columns.Count > 0 ? table.Columns.Count : upd.Sets.Count;
                int viewCur = 50;
                b.AllocCursor(viewCur + 1);
                b.AddOp2(Opcode.OpenEphemeral, viewCur, 0);
                b.AddOp4Str(Opcode.SubQueryEval, viewCur, 0, 0, table.ViewSql);
                b.AddOp2(Opcode.Rewind, viewCur, b.MakeLabel());
                int viewLoopTop = b.Vdbe.NOp;
                int oldReg = ctx2.AllocTemp(nCols2);
                int newReg = ctx2.AllocTemp(nCols2);
                var updColToIdx = new System.Collections.Generic.Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    updColToIdx[table.Columns[ci].Name] = ci;
                for (int ci = 0; ci < nCols2; ci++)
                    b.AddOp3(Opcode.Column, viewCur, ci, oldReg + ci);
                ctx2.Tables.Add((upd.Alias ?? upd.Table, table, viewCur));
                for (int ci = 0; ci < nCols2; ci++)
                    b.AddOp2(Opcode.SCopy, oldReg + ci, newReg + ci);
                for (int si = 0; si < upd.Sets.Count; si++)
                {
                    ExprCompiler.Compile(upd.Sets[si].Val, newReg + si, ctx2);
                    if (updColToIdx.TryGetValue(upd.Sets[si].Col, out int ci2) && ci2 < nCols2)
                        b.AddOp2(Opcode.SCopy, newReg + si, newReg + ci2);
                }
                if (upd.Where != null)
                {
                    int condReg = ctx2.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condReg, ctx2);
                    int skipLbl = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condReg, skipLbl);
                    TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.InsteadOf, schema, b,
                        newRowBase: newReg, nCols: nCols2, oldRowBase: oldReg,
                        updatedCols: upd.Sets.Select(s => s.Col));
                    b.ResolveLabel(skipLbl);
                }
                else
                {
                    TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.InsteadOf, schema, b,
                        newRowBase: newReg, nCols: nCols2, oldRowBase: oldReg,
                        updatedCols: upd.Sets.Select(s => s.Col));
                }
                b.AddOp2(Opcode.Next, viewCur, viewLoopTop);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(0);
                return;
            }
        }

        {
            bool updIsAttached = table != null &&
                                 !string.IsNullOrEmpty(table.Schema) &&
                                 !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (updIsAttached)
                b.AddOp4Str(Opcode.OpenWrite, cursor, rootPage, 0, $"{table!.Schema}.{upd.Table}");
            else
                b.AddOp3(Opcode.OpenWrite, cursor, rootPage, 0);
        }
        
        var updatedColSet = new HashSet<string>(
            upd.Sets.Select(s => s.Col), StringComparer.OrdinalIgnoreCase);
        var updIndexes = schema.IndexesForTable(upd.Table)
            .Where(idx => idx.ColumnExprs.Any(e => e != null) ||
                          idx.Columns.Any(c => updatedColSet.Contains(c)))
            .ToList();
        const int updIdxBase = 100;
        for (int ii = 0; ii < updIndexes.Count; ii++)
            b.AddOp4Str(Opcode.OpenIndex, updIdxBase + ii, 0, 0, updIndexes[ii].Name);

        var ctx = new CompileContext { Builder = b, Schema = schema };
        var ti = table ?? MetadataCompiler.MakeStubTable(upd.Table);
        ctx.Tables.Add((upd.Alias ?? upd.Table, ti, cursor));

        if (upd.Ctes != null && upd.Ctes.Count > 0)
            SetupDmlCtes(upd.Ctes, ctx, b, schema, 200);

        int fromCursorBase = 50;
        var fromActualCursors = new System.Collections.Generic.List<int>();
        if (upd.From != null && upd.From.Count > 0)
        {
            for (int fi = 0; fi < upd.From.Count; fi++)
            {
                var fromItem = upd.From[fi];
                if (fromItem.TableName == null) continue;
                if (ctx.CteDefs.TryGetValue(fromItem.TableName, out var cteDef))
                {
                    ctx.Tables.Add((fromItem.Alias ?? fromItem.TableName, cteDef.ti, cteDef.cursor));
                    fromActualCursors.Add(cteDef.cursor);
                    continue;
                }
                var fromTi = schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main") ?? MetadataCompiler.MakeStubTable(fromItem.TableName);
                int fromRp = fromTi.RootPage > 0 ? fromTi.RootPage : 1;
                int fCur = fromCursorBase + fi;
                b.AddOp3(Opcode.OpenRead, fCur, fromRp, 0);
                ctx.Tables.Add((fromItem.Alias ?? fromItem.TableName, fromTi, fCur));
                fromActualCursors.Add(fCur);
            }
        }

        bool needsSort = upd.OrderBy != null && upd.OrderBy.Count > 0;
        int limitReg = -1;
        int limitCountReg = -1;
        if (upd.Limit != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(upd.Limit, limitReg, ctx);
            limitCountReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, limitCountReg);
        }

        if (needsSort)
        {

            int sorterCur = 200;
            int nSortKeys = upd.OrderBy!.Count;
            var updDescFlags = new int[nSortKeys];
            for (int k = 0; k < nSortKeys; k++)
                updDescFlags[k] = upd.OrderBy[k].Desc ? 1 : 0;
            b.AddOp4(Opcode.SorterOpen, sorterCur, nSortKeys, 0,
                     new P4Union { Ai = updDescFlags }, P4Type.IntArray);

            int endLabel1 = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, cursor, endLabel1);
            int scanTop = b.Vdbe.NOp;

            if (upd.Where != null)
            {
                int cReg = ctx.AllocTemp();
                ExprCompiler.Compile(upd.Where, cReg, ctx);
                int skipSorterInsert = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, cReg, skipSorterInsert);
                int sortKeyBase = ctx.AllocTemp(nSortKeys + 1);
                for (int ki = 0; ki < nSortKeys; ki++)
                    ExprCompiler.Compile(upd.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
                b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nSortKeys);
                b.AddOp3(Opcode.SorterInsert, sorterCur, sortKeyBase, nSortKeys + 1);
                b.ResolveLabel(skipSorterInsert);
            }
            else
            {
                int sortKeyBase = ctx.AllocTemp(nSortKeys + 1);
                for (int ki = 0; ki < nSortKeys; ki++)
                    ExprCompiler.Compile(upd.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
                b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nSortKeys);
                b.AddOp3(Opcode.SorterInsert, sorterCur, sortKeyBase, nSortKeys + 1);
            }
            b.AddOp2(Opcode.Next, cursor, scanTop);
            b.ResolveLabel(endLabel1);

            b.AddOp1(Opcode.SorterSort, sorterCur);
            int sortEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, sorterCur, sortEnd);
            int sortLoop = b.Vdbe.NOp;

            int rowidReg = ctx.AllocTemp();
            b.AddOp3(Opcode.SorterData, sorterCur, rowidReg, 1);
            b.AddOp3(Opcode.SeekRowid, cursor, sortEnd, rowidReg);

            if (limitReg >= 0)
            {
                b.AddOp3(Opcode.Ge, limitCountReg, sortEnd, limitReg);
                b.AddOp2(Opcode.AddImm, limitCountReg, 1);
            }

            int nCols2 = upd.Sets.Count > 0 ? upd.Sets.Count : 1;
            int nUpdCols2 = table?.Columns.Count ?? nCols2;
            int baseReg2 = ctx.AllocTemp(nCols2);
            int recReg2 = ctx.AllocTemp();
            for (int i = 0; i < upd.Sets.Count; i++)
                ExprCompiler.Compile(upd.Sets[i].Val, baseReg2 + i, ctx);

            int oldRowBase2 = ctx.AllocTemp(nUpdCols2);
            for (int ci = 0; ci < nUpdCols2; ci++)
                b.AddOp3(Opcode.Column, cursor, ci, oldRowBase2 + ci);
            int newRowBase2 = ctx.AllocTemp(nUpdCols2);
            for (int ci = 0; ci < nUpdCols2; ci++)
                b.AddOp2(Opcode.SCopy, oldRowBase2 + ci, newRowBase2 + ci);
            var updColToIdx2 = new System.Collections.Generic.Dictionary<string, int>(
                System.StringComparer.OrdinalIgnoreCase);
            if (table != null)
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    updColToIdx2[table.Columns[ci].Name] = ci;
            for (int si = 0; si < upd.Sets.Count; si++)
            {
                string setCol2 = upd.Sets[si].Col;
                int colIdx3 = updColToIdx2.TryGetValue(setCol2, out int found3) ? found3 : si;
                if (colIdx3 < nUpdCols2)
                    b.AddOp2(Opcode.SCopy, baseReg2 + si, newRowBase2 + colIdx3);
            }
            b.AddOp3(Opcode.MakeRecord, newRowBase2, nUpdCols2, recReg2);
                EmitCheckConstraints(table, newRowBase2, upd.Table, ctx, b, schema);
                if (table != null && table.IsStrict)
                    EmitStrictTypeChecks(table, newRowBase2, b);
                TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.Before, schema, b,
                    newRowBase: newRowBase2, nCols: nUpdCols2, oldRowBase: oldRowBase2,
                    updatedCols: upd.Sets.Select(s => s.Col));
                for (int ii = 0; ii < updIndexes.Count; ii++)
                {
                    var idx2 = updIndexes[ii];
                    int nKeyCols = idx2.Columns.Count;
                    int oldKeyReg = ctx.AllocTemp(nKeyCols + 1);
                    for (int ki = 0; ki < nKeyCols; ki++)
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nUpdCols2) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, oldRowBase2 + colIdx2, oldKeyReg + ki);
                    }
                    b.AddOp2(Opcode.SCopy, rowidReg, oldKeyReg + nKeyCols);
                    b.AddOp3(Opcode.IdxDelete, updIdxBase + ii, oldKeyReg, nKeyCols);
                }
                b.AddOp3(Opcode.Insert, cursor, recReg2, rowidReg);
                for (int ii = 0; ii < updIndexes.Count; ii++)
                {
                    var idx2 = updIndexes[ii];
                    int nKeyCols = idx2.Columns.Count;
                    int newKeyReg = ctx.AllocTemp(nKeyCols + 1);
                    for (int ki = 0; ki < nKeyCols; ki++)
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nUpdCols2) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, newRowBase2 + colIdx2, newKeyReg + ki);
                    }
                    b.AddOp2(Opcode.SCopy, rowidReg, newKeyReg + nKeyCols);
                    b.AddOp3(Opcode.IdxInsert, updIdxBase + ii, newKeyReg, nKeyCols);
                }
                TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.After, schema, b,
                    newRowBase: newRowBase2, nCols: nUpdCols2, oldRowBase: oldRowBase2,
                    updatedCols: upd.Sets.Select(s => s.Col));

            if (upd.Returning != null && upd.Returning.Count > 0)
                EmitReturningFromRegs(upd.Returning, newRowBase2, nUpdCols2, rowidReg, table, ctx, b);

            b.AddOp2(Opcode.SorterNext, sorterCur, sortLoop);
            b.ResolveLabel(sortEnd);
        }
        else
        {

            int nUpdCols = table?.Columns.Count ?? (upd.Sets.Count > 0 ? upd.Sets.Count : 1);
            int nCols = upd.Sets.Count > 0 ? upd.Sets.Count : 1;
            int baseReg = ctx.AllocTemp(nCols);
            int rowidReg = ctx.AllocTemp();
            int recReg = ctx.AllocTemp();
            int oldRowBase = ctx.AllocTemp(nUpdCols);
            int newRowBase = ctx.AllocTemp(nUpdCols);
            var updColToIdx = new System.Collections.Generic.Dictionary<string, int>(
                System.StringComparer.OrdinalIgnoreCase);
            if (table != null)
                for (int ci = 0; ci < table.Columns.Count; ci++)
                    updColToIdx[table.Columns[ci].Name] = ci;

            void EmitUpdateBody()
            {
                for (int ci = 0; ci < nUpdCols; ci++)
                    b.AddOp3(Opcode.Column, cursor, ci, oldRowBase + ci);
                b.AddOp2(Opcode.Rowid, cursor, rowidReg);
                for (int i = 0; i < upd.Sets.Count; i++)
                    ExprCompiler.Compile(upd.Sets[i].Val, baseReg + i, ctx);
                for (int ci = 0; ci < nUpdCols; ci++)
                    b.AddOp2(Opcode.SCopy, oldRowBase + ci, newRowBase + ci);
                for (int si = 0; si < upd.Sets.Count; si++)
                {
                    string setColU = upd.Sets[si].Col;
                    int colIdxU = updColToIdx.TryGetValue(setColU, out int foundU) ? foundU : si;
                    if (colIdxU < nUpdCols)
                        b.AddOp2(Opcode.SCopy, baseReg + si, newRowBase + colIdxU);
                }
                for (int ii = 0; ii < updIndexes.Count; ii++)
                {
                    var idx2 = updIndexes[ii];
                    int nKeyCols = idx2.Columns.Count;
                    int oldKeyReg = ctx.AllocTemp(nKeyCols + 1);
                    for (int ki = 0; ki < nKeyCols; ki++)
                    {
                        int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                        if (colIdx2 < 0 || colIdx2 >= nUpdCols) colIdx2 = 0;
                        b.AddOp2(Opcode.SCopy, oldRowBase + colIdx2, oldKeyReg + ki);
                    }
                    b.AddOp2(Opcode.SCopy, rowidReg, oldKeyReg + nKeyCols);
                    b.AddOp3(Opcode.IdxDelete, updIdxBase + ii, oldKeyReg, nKeyCols);
                }
                b.AddOp3(Opcode.MakeRecord, newRowBase, nUpdCols, recReg);
                EmitCheckConstraints(table, newRowBase, upd.Table, ctx, b, schema);
                if (table != null && table.IsStrict)
                    EmitStrictTypeChecks(table, newRowBase, b);
                TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.Before, schema, b,
                    newRowBase: newRowBase, nCols: nUpdCols, oldRowBase: oldRowBase,
                    updatedCols: upd.Sets.Select(s => s.Col));
                b.AddOp3(Opcode.Insert, cursor, recReg, rowidReg);
                for (int ii = 0; ii < updIndexes.Count; ii++)
                {
                    var idx2 = updIndexes[ii];
                    int nKeyCols = idx2.Columns.Count;
                    int newKeyReg = ctx.AllocTemp(nKeyCols + 1);
                    var exprCtx = new CompileContext(ctx) { RowBaseReg = newRowBase, RowTable = table, RowTableName = upd.Table };
                    for (int ki = 0; ki < nKeyCols; ki++)
                    {
                        var colExpr = ki < idx2.ColumnExprs.Count ? idx2.ColumnExprs[ki] : null;
                        if (colExpr != null)
                            ExprCompiler.Compile(colExpr, newKeyReg + ki, exprCtx);
                        else
                        {
                            int colIdx2 = ki < idx2.ColumnIndexes.Count ? idx2.ColumnIndexes[ki] : ki;
                            if (colIdx2 < 0 || colIdx2 >= nUpdCols) colIdx2 = 0;
                            b.AddOp2(Opcode.SCopy, newRowBase + colIdx2, newKeyReg + ki);
                        }
                    }
                    b.AddOp2(Opcode.SCopy, rowidReg, newKeyReg + nKeyCols);
                    b.AddOp3(Opcode.IdxInsert, updIdxBase + ii, newKeyReg, nKeyCols);
                }
                EmitForeignKeyUpdateCheck(upd.Table, rowidReg, rowidReg, ctx, b, schema);
                TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.After, schema, b,
                    newRowBase: newRowBase, nCols: nUpdCols, oldRowBase: oldRowBase,
                    updatedCols: upd.Sets.Select(s => s.Col));
                if (upd.Returning != null && upd.Returning.Count > 0)
                    EmitReturningFromRegs(upd.Returning, newRowBase, nUpdCols, rowidReg, table, ctx, b);
            }

            bool hasFrom = upd.From != null && upd.From.Count > 0;
            var updTerms = CollectWhereTerms(upd.Where);
            var updQPlan = (!hasFrom && upd.Where != null)
                ? SelectQueryPlan(updTerms, upd.Alias ?? upd.Table, table ?? MetadataCompiler.MakeStubTable(upd.Table), schema)
                : new QueryPlan();

            if (updQPlan.Type == QueryPlan.PlanType.RowidEquality)
            {

                int rowidRegU = ctx.AllocTemp();
                ExprCompiler.Compile(updQPlan.EqualityTerm!.ValueExpr, rowidRegU, ctx);
                int exitLU = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, exitLU, rowidRegU);
                if (updQPlan.RemainingTerms.Count > 0 && upd.Where != null)
                {
                    int condRegU = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condRegU, ctx);
                    b.AddOp2(Opcode.IfNot, condRegU, exitLU);
                }
                if (limitReg >= 0) { b.AddOp3(Opcode.Ge, limitCountReg, exitLU, limitReg); b.AddOp2(Opcode.AddImm, limitCountReg, 1); }
                EmitUpdateBody();
                b.ResolveLabel(exitLU);
            }
            else if ((updQPlan.Type == QueryPlan.PlanType.IndexEquality ||
                      updQPlan.Type == QueryPlan.PlanType.IndexRange) &&
                     schema.FindIndex(updQPlan.IndexName!) != null)
            {

                const int seekIdxCsrU = 100;
                b.AddOp4Str(Opcode.OpenIndex, seekIdxCsrU, 0, 0, updQPlan.IndexName!);

                int keyRegU = ctx.AllocTemp();
                int exitLU2 = b.MakeLabel();

                if (updQPlan.Type == QueryPlan.PlanType.IndexEquality)
                {
                    ExprCompiler.Compile(updQPlan.EqualityTerm!.ValueExpr, keyRegU, ctx);
                    b.AddOp4Int(Opcode.SeekGE, seekIdxCsrU, exitLU2, keyRegU, 1);
                }
                else
                {
                    if (updQPlan.LowerBound != null)
                    {
                        ExprCompiler.Compile(updQPlan.LowerBound.ValueExpr, keyRegU, ctx);
                        var seekOpU = updQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOpU, seekIdxCsrU, exitLU2, keyRegU, 1);
                    }
                    else b.AddOp2(Opcode.Rewind, seekIdxCsrU, exitLU2);
                }

                int loopTopU = b.Vdbe.NOp;

                if (updQPlan.Type == QueryPlan.PlanType.IndexEquality)
                    b.AddOp4Int(Opcode.IdxGT, seekIdxCsrU, exitLU2, keyRegU, 1);
                else if (updQPlan.UpperBound != null)
                {
                    int ubRegU = ctx.AllocTemp();
                    ExprCompiler.Compile(updQPlan.UpperBound.ValueExpr, ubRegU, ctx);
                    var stopOpU = updQPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                    b.AddOp4Int(stopOpU, seekIdxCsrU, exitLU2, ubRegU, 1);
                }

                int idxRowRegU = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, seekIdxCsrU, idxRowRegU);
                int skipLU = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, skipLU, idxRowRegU);

                if (upd.Where != null && updQPlan.RemainingTerms.Count > 0)
                {
                    int condRegU2 = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condRegU2, ctx);
                    b.AddOp2(Opcode.IfNot, condRegU2, skipLU);
                }
                if (limitReg >= 0) { b.AddOp3(Opcode.Ge, limitCountReg, exitLU2, limitReg); b.AddOp2(Opcode.AddImm, limitCountReg, 1); }

                EmitUpdateBody();

                b.ResolveLabel(skipLU);
                b.AddOp2(Opcode.Next, seekIdxCsrU, loopTopU);
                b.ResolveLabel(exitLU2);
            }
            else
            {

                int endLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, cursor, endLabel);
                int loopTop = b.Vdbe.NOp;

                var fromLoopTops = new System.Collections.Generic.List<int>();
                var fromEndLabels = new System.Collections.Generic.List<int>();
                if (upd.From != null && upd.From.Count > 0)
                {
                    for (int fi = 0; fi < fromActualCursors.Count; fi++)
                    {
                        int fCur2 = fromActualCursors[fi];
                        int fEnd = b.MakeLabel();
                        fromEndLabels.Add(fEnd);
                        b.AddOp2(Opcode.Rewind, fCur2, fEnd);
                        fromLoopTops.Add(b.Vdbe.NOp);
                    }
                }

                int skipLabel = -1;
                if (upd.Where != null)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condReg, ctx);
                    skipLabel = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condReg, skipLabel);
                }

                if (limitReg >= 0)
                {
                    int doneLabel = b.MakeLabel();
                    b.AddOp3(Opcode.Ge, limitCountReg, doneLabel, limitReg);
                    b.AddOp2(Opcode.AddImm, limitCountReg, 1);
                }

                EmitUpdateBody();

                if (upd.Where != null) b.ResolveLabel(skipLabel);

                for (int fi = fromActualCursors.Count - 1; fi >= 0; fi--)
                {
                    b.AddOp2(Opcode.Next, fromActualCursors[fi], fromLoopTops[fi]);
                    b.ResolveLabel(fromEndLabels[fi]);
                }

                b.AddOp2(Opcode.Next, cursor, loopTop);
                b.ResolveLabel(endLabel);
            }
        }
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(upd.Returning != null ? upd.Returning.Count : 0);
    }

    private static void CompileDelete(DeleteStmt del, VdbeBuilder b, DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var table = schema.FindTable(del.Table, del.Schema ?? "main");
        int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
        int cursor = 0;

        if (table?.IsView == true && !string.IsNullOrEmpty(table.ViewSql))
        {
            var ioTriggers = schema.TriggersForTable(del.Table, TriggerEvent.Delete, TriggerTiming.InsteadOf).ToList();
            if (ioTriggers.Count > 0)
            {
                var ctx2 = new CompileContext { Builder = b, Schema = schema };
                int nCols2 = table.Columns.Count > 0 ? table.Columns.Count : 1;
                int viewCur = 50;
                b.AllocCursor(viewCur + 1);
                b.AddOp2(Opcode.OpenEphemeral, viewCur, 0);
                b.AddOp4Str(Opcode.SubQueryEval, viewCur, 0, 0, table.ViewSql);
                int viewEnd = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, viewCur, viewEnd);
                int viewLoopTop = b.Vdbe.NOp;
                int oldReg = ctx2.AllocTemp(nCols2);
                for (int ci = 0; ci < nCols2; ci++)
                    b.AddOp3(Opcode.Column, viewCur, ci, oldReg + ci);
                ctx2.Tables.Add((del.Table, table, viewCur));
                if (del.Where != null)
                {
                    int condReg = ctx2.AllocTemp();
                    ExprCompiler.Compile(del.Where, condReg, ctx2);
                    int skipLbl = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condReg, skipLbl);
                    TriggerCompiler.EmitTriggers(del.Table, TriggerEvent.Delete, TriggerTiming.InsteadOf, schema, b,
                        oldRowBase: oldReg, nCols: nCols2);
                    b.ResolveLabel(skipLbl);
                }
                else
                {
                    TriggerCompiler.EmitTriggers(del.Table, TriggerEvent.Delete, TriggerTiming.InsteadOf, schema, b,
                        oldRowBase: oldReg, nCols: nCols2);
                }
                b.AddOp2(Opcode.Next, viewCur, viewLoopTop);
                b.ResolveLabel(viewEnd);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(0);
                return;
            }
        }

        if (table?.IsFts5 == true || table?.IsRTree == true)
            b.AddOp4Str(Opcode.OpenWrite, cursor, 0, 0, del.Table);
        else
        {
            bool delIsAttached = table != null &&
                                 !string.IsNullOrEmpty(table.Schema) &&
                                 !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (delIsAttached)
                b.AddOp4Str(Opcode.OpenWrite, cursor, rootPage, 0, $"{table!.Schema}.{del.Table}");
            else
                b.AddOp3(Opcode.OpenWrite, cursor, rootPage, 0);
        }

        var ctx = new CompileContext { Builder = b, Schema = schema };
        var ti = table ?? MetadataCompiler.MakeStubTable(del.Table);
        ctx.Tables.Add((del.Table, ti, cursor));

        if (del.Ctes != null && del.Ctes.Count > 0)
            SetupDmlCtes(del.Ctes, ctx, b, schema, 200);

        var delIndexes = schema.IndexesForTable(del.Table).ToList();
        const int delIdxBase = 100;
        for (int ii = 0; ii < delIndexes.Count; ii++)
            b.AddOp4Str(Opcode.OpenIndex, delIdxBase + ii, 0, 0, delIndexes[ii].Name);

        bool delNeedsSort = del.OrderBy != null && del.OrderBy.Count > 0;
        int delLimitReg = -1;
        int delLimitCountReg = -1;
        if (del.Limit != null)
        {
            delLimitReg = ctx.AllocTemp();
            ExprCompiler.Compile(del.Limit, delLimitReg, ctx);
            delLimitCountReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, delLimitCountReg);
        }

        void EmitDeleteRow(int rowCursor)
        {
            if (del.Returning != null && del.Returning.Count > 0)
            {
                int nFullCols2 = table?.Columns.Count ?? 1;
                int colsBase2 = ctx.AllocTemp(Math.Max(nFullCols2, 1));
                int ridReg3 = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, rowCursor, ridReg3);
                for (int ci2 = 0; ci2 < nFullCols2; ci2++)
                    b.AddOp3(Opcode.Column, rowCursor, ci2, colsBase2 + ci2);
                EmitReturningFromRegs(del.Returning, colsBase2, nFullCols2, ridReg3, table, ctx, b);
            }

            int nOldCols = table?.Columns.Count ?? 1;
            int delOldBase = ctx.AllocTemp(nOldCols);
            for (int ci2 = 0; ci2 < nOldCols; ci2++)
                b.AddOp3(Opcode.Column, rowCursor, ci2, delOldBase + ci2);
            int rowidForFk2 = ctx.AllocTemp();
            b.AddOp2(Opcode.Rowid, rowCursor, rowidForFk2);
            TriggerCompiler.EmitTriggers(del.Table, TriggerEvent.Delete, TriggerTiming.Before, schema, b,
                oldRowBase: delOldBase, nCols: nOldCols);
            EmitForeignKeyDeleteCheck(del.Table, rowidForFk2, ctx, b, schema);
            if (delIndexes.Count > 0)
            {
                int nAllCols2 = table?.Columns.Count ?? 1;
                int delColsBase2 = ctx.AllocTemp(Math.Max(nAllCols2, 1));
                int delRowid2 = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, rowCursor, delRowid2);
                for (int ci2 = 0; ci2 < nAllCols2; ci2++)
                    b.AddOp3(Opcode.Column, rowCursor, ci2, delColsBase2 + ci2);
                for (int ii2 = 0; ii2 < delIndexes.Count; ii2++)
                {
                    var didx2 = delIndexes[ii2];
                    int nKeyCols2 = didx2.Columns.Count;
                    int keyReg2 = ctx.AllocTemp(nKeyCols2 + 1);
                    for (int ki2 = 0; ki2 < nKeyCols2; ki2++)
                    {
                        int colIdx3 = ki2 < didx2.ColumnIndexes.Count ? didx2.ColumnIndexes[ki2] : ki2;
                        if (colIdx3 < 0 || colIdx3 >= nAllCols2) colIdx3 = 0;
                        b.AddOp2(Opcode.SCopy, delColsBase2 + colIdx3, keyReg2 + ki2);
                    }
                    b.AddOp2(Opcode.SCopy, delRowid2, keyReg2 + nKeyCols2);
                    b.AddOp3(Opcode.IdxDelete, delIdxBase + ii2, keyReg2, nKeyCols2);
                }
            }
            b.AddOp1(Opcode.Delete, rowCursor);
            TriggerCompiler.EmitTriggers(del.Table, TriggerEvent.Delete, TriggerTiming.After, schema, b,
                oldRowBase: delOldBase, nCols: nOldCols);
        }

        if (delNeedsSort)
        {
            int delSorterCur = 201;
            int nDelSortKeys = del.OrderBy!.Count;
            var delDescFlags = new int[nDelSortKeys];
            for (int k = 0; k < nDelSortKeys; k++)
                delDescFlags[k] = del.OrderBy[k].Desc ? 1 : 0;
            b.AddOp4(Opcode.SorterOpen, delSorterCur, nDelSortKeys, 0,
                     new P4Union { Ai = delDescFlags }, P4Type.IntArray);

            int scanEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, cursor, scanEnd);
            int scanTop = b.Vdbe.NOp;

            if (del.Where != null)
            {
                int cReg = ctx.AllocTemp();
                ExprCompiler.Compile(del.Where, cReg, ctx);
                int skipSorterLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, cReg, skipSorterLabel);
                int sortKeyBase = ctx.AllocTemp(nDelSortKeys + 1);
                for (int ki = 0; ki < nDelSortKeys; ki++)
                    ExprCompiler.Compile(del.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
                b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nDelSortKeys);
                b.AddOp3(Opcode.SorterInsert, delSorterCur, sortKeyBase, nDelSortKeys + 1);
                b.ResolveLabel(skipSorterLabel);
            }
            else
            {
                int sortKeyBase = ctx.AllocTemp(nDelSortKeys + 1);
                for (int ki = 0; ki < nDelSortKeys; ki++)
                    ExprCompiler.Compile(del.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
                b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nDelSortKeys);
                b.AddOp3(Opcode.SorterInsert, delSorterCur, sortKeyBase, nDelSortKeys + 1);
            }
            b.AddOp2(Opcode.Next, cursor, scanTop);
            b.ResolveLabel(scanEnd);

            b.AddOp1(Opcode.SorterSort, delSorterCur);
            int sortEndLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, delSorterCur, sortEndLabel);
            int sortLoopTop = b.Vdbe.NOp;

            if (delLimitReg >= 0)
            {
                b.AddOp3(Opcode.Ge, delLimitCountReg, sortEndLabel, delLimitReg);
                b.AddOp2(Opcode.AddImm, delLimitCountReg, 1);
            }

            int delRid = ctx.AllocTemp();
            b.AddOp3(Opcode.SorterData, delSorterCur, delRid, 1);
            b.AddOp3(Opcode.SeekRowid, cursor, sortEndLabel, delRid);
            EmitDeleteRow(cursor);

            b.AddOp2(Opcode.SorterNext, delSorterCur, sortLoopTop);
            b.ResolveLabel(sortEndLabel);
        }
        else
        {

            var delTerms2 = CollectWhereTerms(del.Where);
            var delQPlan = del.Where != null
                ? SelectQueryPlan(delTerms2, del.Table, table ?? MetadataCompiler.MakeStubTable(del.Table), schema)
                : new QueryPlan();

            if (delQPlan.Type == QueryPlan.PlanType.RowidEquality)
            {

                int rowidRegD = ctx.AllocTemp();
                ExprCompiler.Compile(delQPlan.EqualityTerm!.ValueExpr, rowidRegD, ctx);
                int exitLD = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, exitLD, rowidRegD);
                if (delQPlan.RemainingTerms.Count > 0 && del.Where != null)
                {
                    int condRegD = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where, condRegD, ctx);
                    b.AddOp2(Opcode.IfNot, condRegD, exitLD);
                }
                if (delLimitReg >= 0) { b.AddOp3(Opcode.Ge, delLimitCountReg, exitLD, delLimitReg); b.AddOp2(Opcode.AddImm, delLimitCountReg, 1); }
                EmitDeleteRow(cursor);
                b.ResolveLabel(exitLD);
            }
            else if ((delQPlan.Type == QueryPlan.PlanType.IndexEquality ||
                      delQPlan.Type == QueryPlan.PlanType.IndexRange) &&
                     schema.FindIndex(delQPlan.IndexName!) != null)
            {

                int seekIdxCsrD = delIdxBase + delIndexes.Count;
                b.AddOp4Str(Opcode.OpenIndex, seekIdxCsrD, 0, 0, delQPlan.IndexName!);

                int keyRegD = ctx.AllocTemp();
                int exitLD2 = b.MakeLabel();

                if (delQPlan.Type == QueryPlan.PlanType.IndexEquality)
                {
                    ExprCompiler.Compile(delQPlan.EqualityTerm!.ValueExpr, keyRegD, ctx);
                    b.AddOp4Int(Opcode.SeekGE, seekIdxCsrD, exitLD2, keyRegD, 1);
                }
                else
                {
                    if (delQPlan.LowerBound != null)
                    {
                        ExprCompiler.Compile(delQPlan.LowerBound.ValueExpr, keyRegD, ctx);
                        var seekOpD = delQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOpD, seekIdxCsrD, exitLD2, keyRegD, 1);
                    }
                    else b.AddOp2(Opcode.Rewind, seekIdxCsrD, exitLD2);
                }

                int loopTopD = b.Vdbe.NOp;

                if (delQPlan.Type == QueryPlan.PlanType.IndexEquality)
                    b.AddOp4Int(Opcode.IdxGT, seekIdxCsrD, exitLD2, keyRegD, 1);
                else if (delQPlan.UpperBound != null)
                {
                    int ubRegD = ctx.AllocTemp();
                    ExprCompiler.Compile(delQPlan.UpperBound.ValueExpr, ubRegD, ctx);
                    var stopOpD = delQPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                    b.AddOp4Int(stopOpD, seekIdxCsrD, exitLD2, ubRegD, 1);
                }

                int idxRowRegD = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, seekIdxCsrD, idxRowRegD);
                int skipLD = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, skipLD, idxRowRegD);

                if (del.Where != null && delQPlan.RemainingTerms.Count > 0)
                {
                    int condRegD2 = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where, condRegD2, ctx);
                    b.AddOp2(Opcode.IfNot, condRegD2, skipLD);
                }

                if (delLimitReg >= 0) { b.AddOp3(Opcode.Ge, delLimitCountReg, exitLD2, delLimitReg); b.AddOp2(Opcode.AddImm, delLimitCountReg, 1); }

                EmitDeleteRow(cursor);

                b.ResolveLabel(skipLD);
                b.AddOp2(Opcode.Next, seekIdxCsrD, loopTopD);
                b.ResolveLabel(exitLD2);
            }
            else
            {

                int endLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, cursor, endLabel);
                int loopTop = b.Vdbe.NOp;

                int skipLabel = -1;
                if (del.Where != null)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where, condReg, ctx);
                    skipLabel = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condReg, skipLabel);
                }

                if (delLimitReg >= 0)
                {
                    b.AddOp3(Opcode.Ge, delLimitCountReg, endLabel, delLimitReg);
                    b.AddOp2(Opcode.AddImm, delLimitCountReg, 1);
                }

                EmitDeleteRow(cursor);

                if (del.Where != null) b.ResolveLabel(skipLabel);

                b.AddOp2(Opcode.Next, cursor, loopTop);
                b.ResolveLabel(endLabel);
            }
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(del.Returning != null ? del.Returning.Count : 0);
    }

    // Forwarding to SelectCompiler's internal helpers
    private static void SetupDmlCtes(List<CteDefinition> ctes, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema, int cteCursorBase = 200)
        => SelectCompiler.SetupDmlCtes(ctes, ctx, b, schema, cteCursorBase);

    private static void EmitReturningFromRegs(List<ResultColumn> returning, int baseReg, int nCols, int rowidReg, TableInfo? table, CompileContext ctx, VdbeBuilder b)
        => SelectCompiler.EmitReturningFromRegs(returning, baseReg, nCols, rowidReg, table, ctx, b);

    private static void EmitStrictTypeChecks(TableInfo table, int baseReg, VdbeBuilder b)
        => SelectCompiler.EmitStrictTypeChecks(table, baseReg, b);

    private static void EmitCheckConstraints(TableInfo? table, int baseReg, string tableName, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
        => SelectCompiler.EmitCheckConstraints(table, baseReg, tableName, ctx, b, schema);

    private static void EmitForeignKeyInsertCheck(TableInfo? table, int baseReg, int nextCursor, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
        => SelectCompiler.EmitForeignKeyInsertCheck(table, baseReg, nextCursor, ctx, b, schema);

    private static void EmitForeignKeyUpdateCheck(string tableName, int oldRowidReg, int newRowidReg, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
        => SelectCompiler.EmitForeignKeyUpdateCheck(tableName, oldRowidReg, newRowidReg, ctx, b, schema);

    private static void EmitForeignKeyDeleteCheck(string tableName, int rowidReg, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
        => SelectCompiler.EmitForeignKeyDeleteCheck(tableName, rowidReg, ctx, b, schema);

    private static bool IsIntegerPrimaryKey(ColumnInfo col)
        => SelectCompiler.IsIntegerPrimaryKey(col);

    private static List<ResultColumn> ExpandResultColumns(List<ResultColumn> cols, CompileContext ctx)
        => SelectCompiler.ExpandResultColumns(cols, ctx);

    private static List<WhereTerm> CollectWhereTerms(Expr? where)
        => SelectCompiler.CollectWhereTerms(where);

    private static QueryPlan SelectQueryPlan(List<WhereTerm> terms, string tableName, TableInfo table, DatabaseSchema schema)
        => SelectCompiler.SelectQueryPlan(terms, tableName, table, schema);

}
