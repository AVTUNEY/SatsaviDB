using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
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
            if (schema.HasTriggerForTable(ins.Table, TriggerEvent.Insert, TriggerTiming.InsteadOf))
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

        var insIndexes = schema.IndexesForTable(ins.Table);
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

        void EmitIdxDeletes(int baseReg, int nFullCols2, int rowidReg2)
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
                b.AddOp3(Opcode.IdxDelete, insIdxBase + ii, keyReg, nKeyCols);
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

                var suppliedColumns = new bool[nFullCols];
                if (ins.Columns != null && table != null)
                {
                    for (int vi = 0; vi < Math.Min(ins.Columns.Count, row.Count); vi++)
                    {
                        int colIdx = table.ColumnIndex(ins.Columns[vi]);
                        if (colIdx >= 0)
                        {
                            ExprCompiler.Compile(row[vi], baseReg + colIdx, ctx);
                            suppliedColumns[colIdx] = true;
                        }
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
                            suppliedColumns[ci] = true;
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
                        if (col.DefaultExpr == null || col.IsGenerated || suppliedColumns[ci]) continue;
                        ExprCompiler.Compile(col.DefaultExpr, baseReg + ci, genCtx);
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

                    IReadOnlyList<ColumnInfo> colList = table?.Columns is null
                        ? Array.Empty<ColumnInfo>()
                        : table.Columns;
                    int nAllCols = colList.Count > 0 ? colList.Count : nFullCols;
                    int updBase = ctx.AllocTemp(nAllCols);
                    int updRowid = ctx.AllocTemp();
                    int updRec = ctx.AllocTemp();
                    b.AddOp2(Opcode.Rowid, cursor, updRowid);

                    for (int ci = 0; ci < nAllCols; ci++)
                        ExprCompiler.EmitTableColumnRead(b, cursor, ci, table, updBase + ci);

                    EmitIdxDeletes(updBase, nAllCols, updRowid);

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
                        int oldBase = ctx.AllocTemp(nFullCols);
                        for (int ci = 0; ci < nFullCols; ci++)
                            ExprCompiler.EmitTableColumnRead(b, cursor, ci, table, oldBase + ci);
                        EmitIdxDeletes(oldBase, nFullCols, rowidReg);
                        b.AddOp2(Opcode.Delete, cursor, 0);
                        b.ResolveLabel(ifNotFoundL);
                    }
                    else if (usesPk && table != null && !table.WithoutRowid
                        && IsIntegerPrimaryKey(table.Columns[pkColIdx]))
                    {
                        int noDupLabel = b.MakeLabel();
                        b.AddOp3(Opcode.NotFound, cursor, noDupLabel, rowidReg);
                        b.AddOp4Str(Opcode.Halt, ExtendedResultCode.ConstraintPrimaryKey, 0, 0,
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
            {
                var suppliedColumns = new bool[nFullCols];
                foreach (int targetIdx in colMap)
                    if (targetIdx >= 0 && targetIdx < nFullCols) suppliedColumns[targetIdx] = true;
                for (int i = 0; i < nFullCols; i++)
                {
                    ColumnInfo? col = table != null && i < table.Columns.Count ? table.Columns[i] : null;
                    if (col?.DefaultExpr != null && !col.IsGenerated && !suppliedColumns[i])
                        ExprCompiler.Compile(col.DefaultExpr, fullBaseReg + i, selCtx);
                    else
                        b.AddOp2(Opcode.Null, 0, fullBaseReg + i);
                }
            }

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

        b.Vdbe.SkipsStatementJournal = CanSkipInsertStatementJournal(ins, table, insIndexes, schema);
        b.AddOp0(Opcode.Halt);
        int nRetCols = ins.Returning != null ? ins.Returning.Count : 0;
        b.SetNumCols(nRetCols);
    }

    private static void EmitForeignKeyInsertCheck(TableInfo? table, int baseReg, int nextCursor, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
    {
        if (schema.ForeignKeysEnabled)
            EmitForeignKeyInsertCheckCore(table, baseReg, nextCursor, ctx, b, schema);
    }

    private static bool CanSkipInsertStatementJournal(
        InsertStmt ins, TableInfo? table, IReadOnlyList<IndexInfo> indexes, DatabaseSchema schema)
    {
        if (table == null || table.IsView || table.IsFts5 || table.IsRTree)
            return false;
        bool singleRow = ins.DefaultValues || ins.Values is { Count: 1 };
        if (!singleRow || ins.SelectSource != null || ins.Returning is { Count: > 0 } ||
            ins.OnConflict == ConflictClause.Replace || ins.UpsertSetClauses is { Count: > 0 } ||
            schema.HasTriggerForTable(ins.Table, TriggerEvent.Insert))
            return false;
        foreach (var index in indexes)
        {
            if (index.Unique)
                return false;
        }

        return true;
    }

    private static bool IsIntegerPrimaryKey(ColumnInfo col)
        => PhysicalSelectCompiler.IsIntegerPrimaryKey(col);

    private static List<ResultColumn> ExpandResultColumns(List<ResultColumn> cols, CompileContext ctx)
        => PhysicalSelectCompiler.ExpandResultColumns(cols, ctx);
}
