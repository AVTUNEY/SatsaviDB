using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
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
            if (schema.TriggersForTable(del.Table, TriggerEvent.Delete, TriggerTiming.InsteadOf).Any())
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
        var ti = table ?? throw new SatsaviException($"no such table: {del.Table}");
        ctx.Tables.Add((del.Table, ti, cursor));

        if (del.Ctes != null && del.Ctes.Count > 0)
            SetupDmlCtes(del.Ctes, ctx, b, schema, 200);

        var delIndexes = schema.IndexesForTable(del.Table);
        const int delIdxBase = 100;
        for (int ii = 0; ii < delIndexes.Count; ii++)
            b.AddOp4Str(Opcode.OpenIndex, delIdxBase + ii, 0, 0, delIndexes[ii].Name);
        bool canUseRowidFastDelete = CanUseRowidDeleteFastPath(del, ti, schema, delIndexes);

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
                ? SelectQueryPlan(delTerms2, del.Table, table!, schema)
                : new QueryPlan();

            if (delQPlan.Type == QueryPlan.PlanType.RowidEquality)
            {

                int rowidRegD = ctx.AllocTemp();
                ExprCompiler.Compile(delQPlan.EqualityTerm!.Value.ValueExpr, rowidRegD, ctx);
                int exitLD = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, exitLD, rowidRegD);
                if (delQPlan.RemainingTerms.Count > 0 && del.Where != null)
                {
                    int condRegD = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where, condRegD, ctx);
                    b.AddOp2(Opcode.IfNot, condRegD, exitLD);
                }
                if (delLimitReg >= 0) { b.AddOp3(Opcode.Ge, delLimitCountReg, exitLD, delLimitReg); b.AddOp2(Opcode.AddImm, delLimitCountReg, 1); }
                if (canUseRowidFastDelete)
                    b.AddOp1(Opcode.Delete, cursor);
                else
                    EmitDeleteRow(cursor);
                b.ResolveLabel(exitLD);
            }
            else if (delQPlan.Type == QueryPlan.PlanType.RowidRange)
            {
                int exitLD = b.MakeLabel();

                if (delQPlan.RemainingTerms.Count == 0)
                {
                    int rowidSorterCur = 202;
                    b.AddOp4(Opcode.SorterOpen, rowidSorterCur, 1, 0,
                        new P4Union { Ai = new[] { 1 } }, P4Type.IntArray);

                    if (delQPlan.LowerBound != null)
                    {
                        int rowidRegD = ctx.AllocTemp();
                        ExprCompiler.Compile(delQPlan.LowerBound.Value.ValueExpr, rowidRegD, ctx);
                        var seekOp = delQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOp, cursor, exitLD, rowidRegD, 1);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Rewind, cursor, exitLD);
                    }

                    int loopTopD = b.Vdbe.NOp;

                    if (delQPlan.UpperBound != null)
                    {
                        int rowidRegD2 = ctx.AllocTemp();
                        int upperRegD = ctx.AllocTemp();
                        b.AddOp2(Opcode.Rowid, cursor, rowidRegD2);
                        ExprCompiler.Compile(delQPlan.UpperBound.Value.ValueExpr, upperRegD, ctx);
                        var stopOpD = delQPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                        b.AddOp3(stopOpD, rowidRegD2, exitLD, upperRegD);
                    }

                    int skipCollectLD = b.MakeLabel();
                    int collectRowidReg = ctx.AllocTemp(2);
                    b.AddOp2(Opcode.Rowid, cursor, collectRowidReg);

                    if (delQPlan.LowerBound != null)
                    {
                        int lowerCheckReg = ctx.AllocTemp();
                        ExprCompiler.Compile(delQPlan.LowerBound.Value.ValueExpr, lowerCheckReg, ctx);
                        var skipLowerOp = delQPlan.LowerOp == ">=" ? Opcode.Lt : Opcode.Le;
                        b.AddOp3(skipLowerOp, collectRowidReg, skipCollectLD, lowerCheckReg);
                    }

                    if (delQPlan.UpperBound != null)
                    {
                        int upperCheckReg = ctx.AllocTemp();
                        ExprCompiler.Compile(delQPlan.UpperBound.Value.ValueExpr, upperCheckReg, ctx);
                        var skipUpperOp = delQPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                        b.AddOp3(skipUpperOp, collectRowidReg, skipCollectLD, upperCheckReg);
                    }

                    b.AddOp2(Opcode.SCopy, collectRowidReg, collectRowidReg + 1);
                    b.AddOp3(Opcode.SorterInsert, rowidSorterCur, collectRowidReg, 2);
                    b.ResolveLabel(skipCollectLD);
                    b.AddOp2(Opcode.Next, cursor, loopTopD);

                    b.ResolveLabel(exitLD);
                    b.AddOp1(Opcode.SorterSort, rowidSorterCur);
                    int drainEndLD = b.MakeLabel();
                    b.AddOp2(Opcode.Rewind, rowidSorterCur, drainEndLD);
                    int drainTopD = b.Vdbe.NOp;

                    if (delLimitReg >= 0)
                    {
                        b.AddOp3(Opcode.Ge, delLimitCountReg, drainEndLD, delLimitReg);
                        b.AddOp2(Opcode.AddImm, delLimitCountReg, 1);
                    }

                    int deleteRowidReg = ctx.AllocTemp();
                    int seekSkipLD = b.MakeLabel();
                    b.AddOp3(Opcode.SorterData, rowidSorterCur, deleteRowidReg, 1);
                    b.AddOp3(Opcode.SeekRowid, cursor, seekSkipLD, deleteRowidReg);
                    EmitDeleteRow(cursor);
                    b.ResolveLabel(seekSkipLD);
                    b.AddOp2(Opcode.SorterNext, rowidSorterCur, drainTopD);
                    b.ResolveLabel(drainEndLD);
                }
                else
                {
                    if (delQPlan.LowerBound != null)
                    {
                        int rowidRegD = ctx.AllocTemp();
                        ExprCompiler.Compile(delQPlan.LowerBound.Value.ValueExpr, rowidRegD, ctx);
                        var seekOp = delQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOp, cursor, exitLD, rowidRegD, 1);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Rewind, cursor, exitLD);
                    }

                    int loopTopD = b.Vdbe.NOp;

                    if (delQPlan.UpperBound != null)
                    {
                        int rowidRegD2 = ctx.AllocTemp();
                        int upperRegD = ctx.AllocTemp();
                        b.AddOp2(Opcode.Rowid, cursor, rowidRegD2);
                        ExprCompiler.Compile(delQPlan.UpperBound.Value.ValueExpr, upperRegD, ctx);
                        var stopOpD = delQPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                        b.AddOp3(stopOpD, rowidRegD2, exitLD, upperRegD);
                    }

                    int condRegD = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where!, condRegD, ctx);
                    int skipLD = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, condRegD, skipLD);
                    if (delLimitReg >= 0)
                    {
                        b.AddOp3(Opcode.Ge, delLimitCountReg, exitLD, delLimitReg);
                        b.AddOp2(Opcode.AddImm, delLimitCountReg, 1);
                    }
                    EmitDeleteRow(cursor);
                    b.ResolveLabel(skipLD);
                    b.AddOp2(Opcode.Next, cursor, loopTopD);

                    b.ResolveLabel(exitLD);
                }
            }
            else if ((delQPlan.Type == QueryPlan.PlanType.IndexEquality ||
                      delQPlan.Type == QueryPlan.PlanType.IndexRange) &&
                     schema.FindIndex(delQPlan.IndexName!) != null)
            {

                int seekIdxCsrD = delIdxBase + delIndexes.Count;
                b.AddOp4Str(Opcode.OpenIndex, seekIdxCsrD, 0, 0, delQPlan.IndexName!);
                int indexDeleteSorterCur = Math.Max(205, b.NextCursorSlot);
                b.AllocCursor(indexDeleteSorterCur + 1);
                b.AddOp4(Opcode.SorterOpen, indexDeleteSorterCur, 1, 0,
                    new P4Union { Ai = new[] { 0 } }, P4Type.IntArray);

                int keyRegD = ctx.AllocTemp();
                int scanEndLD2 = b.MakeLabel();

                if (delQPlan.Type == QueryPlan.PlanType.IndexEquality)
                {
                    ExprCompiler.Compile(delQPlan.EqualityTerm!.Value.ValueExpr, keyRegD, ctx);
                    b.AddOp4Int(Opcode.SeekGE, seekIdxCsrD, scanEndLD2, keyRegD, 1);
                }
                else
                {
                    if (delQPlan.LowerBound != null)
                    {
                        ExprCompiler.Compile(delQPlan.LowerBound.Value.ValueExpr, keyRegD, ctx);
                        var seekOpD = delQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOpD, seekIdxCsrD, scanEndLD2, keyRegD, 1);
                    }
                    else b.AddOp2(Opcode.Rewind, seekIdxCsrD, scanEndLD2);
                }

                int loopTopD = b.Vdbe.NOp;

                if (delQPlan.Type == QueryPlan.PlanType.IndexEquality)
                    b.AddOp4Int(Opcode.IdxGT, seekIdxCsrD, scanEndLD2, keyRegD, 1);
                else if (delQPlan.UpperBound != null)
                {
                    int ubRegD = ctx.AllocTemp();
                    ExprCompiler.Compile(delQPlan.UpperBound.Value.ValueExpr, ubRegD, ctx);
                    var stopOpD = delQPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                    b.AddOp4Int(stopOpD, seekIdxCsrD, scanEndLD2, ubRegD, 1);
                }

                int collectBaseD = ctx.AllocTemp(2);
                b.AddOp2(Opcode.Sequence, indexDeleteSorterCur, collectBaseD);
                b.AddOp2(Opcode.IdxRowid, seekIdxCsrD, collectBaseD + 1);
                b.AddOp3(Opcode.SorterInsert, indexDeleteSorterCur, collectBaseD, 2);
                b.AddOp2(Opcode.Next, seekIdxCsrD, loopTopD);
                b.ResolveLabel(scanEndLD2);

                b.AddOp1(Opcode.SorterSort, indexDeleteSorterCur);
                int drainEndLD2 = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, indexDeleteSorterCur, drainEndLD2);
                int drainTopD = b.Vdbe.NOp;
                int idxRowRegD = ctx.AllocTemp();
                b.AddOp3(Opcode.SorterData, indexDeleteSorterCur, idxRowRegD, 1);
                int skipLD = b.MakeLabel();
                b.AddOp3(Opcode.SeekRowid, cursor, skipLD, idxRowRegD);

                if (del.Where != null && delQPlan.RemainingTerms.Count > 0)
                {
                    int condRegD2 = ctx.AllocTemp();
                    ExprCompiler.Compile(del.Where, condRegD2, ctx);
                    b.AddOp2(Opcode.IfNot, condRegD2, skipLD);
                }

                if (delLimitReg >= 0)
                {
                    b.AddOp3(Opcode.Ge, delLimitCountReg, drainEndLD2, delLimitReg);
                    b.AddOp2(Opcode.AddImm, delLimitCountReg, 1);
                }

                EmitDeleteRow(cursor);

                b.ResolveLabel(skipLD);
                b.AddOp2(Opcode.SorterNext, indexDeleteSorterCur, drainTopD);
                b.ResolveLabel(drainEndLD2);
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

                if (del.Where == null)
                {
                    int currentRowidReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.Rowid, cursor, currentRowidReg);
                    EmitDeleteRow(cursor);
                    b.AddOp4Int(Opcode.SeekGT, cursor, endLabel, currentRowidReg, 1);
                    b.AddOp2(Opcode.Goto, 0, loopTop);
                }
                else
                {
                    EmitDeleteRow(cursor);
                }

                if (del.Where != null) b.ResolveLabel(skipLabel);

                b.AddOp2(Opcode.Next, cursor, loopTop);
                b.ResolveLabel(endLabel);
            }
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(del.Returning != null ? del.Returning.Count : 0);
    }

    private static void EmitForeignKeyDeleteCheck(string tableName, int rowidReg, CompileContext ctx, VdbeBuilder b, DatabaseSchema schema)
        => PhysicalSelectCompiler.EmitForeignKeyDeleteCheck(tableName, rowidReg, ctx, b, schema);

    private static bool CanUseRowidDeleteFastPath(DeleteStmt del, TableInfo table, DatabaseSchema schema, IReadOnlyList<IndexInfo> indexes)
    {
        if (del.Returning is { Count: > 0 } ||
            del.OrderBy is { Count: > 0 } ||
            del.Limit != null ||
            del.Ctes is { Count: > 0 } ||
            table.IsView ||
            table.ForeignKeys.Count > 0 ||
            indexes.Count > 0)
            return false;

        if (schema.TriggersForTable(del.Table, TriggerEvent.Delete, TriggerTiming.Before).Any() ||
            schema.TriggersForTable(del.Table, TriggerEvent.Delete, TriggerTiming.After).Any() ||
            schema.TriggersForTable(del.Table, TriggerEvent.Delete, TriggerTiming.InsteadOf).Any())
            return false;

        return true;
    }
}
