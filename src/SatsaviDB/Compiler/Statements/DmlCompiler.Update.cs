using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class DmlCompiler
{
    private static void CompileUpdate(UpdateStmt upd, VdbeBuilder b, DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp3(Opcode.Transaction, 0, 1, 0);

        var table = schema.FindTable(upd.Table, upd.Schema ?? "main");
        int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
        int cursor = 0;

        var updatedColNames = new string[upd.Sets.Count];
        for (int _i = 0; _i < upd.Sets.Count; _i++)
            updatedColNames[_i] = upd.Sets[_i].Col;

        if (table?.IsView == true && !string.IsNullOrEmpty(table.ViewSql))
        {
            if (schema.TriggersForTable(upd.Table, TriggerEvent.Update, TriggerTiming.InsteadOf,
                updatedColNames).Any())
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
                        updatedCols: updatedColNames);
                    b.ResolveLabel(skipLbl);
                }
                else
                {
                    TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.InsteadOf, schema, b,
                        newRowBase: newReg, nCols: nCols2, oldRowBase: oldReg,
                        updatedCols: updatedColNames);
                }
                b.AddOp2(Opcode.Next, viewCur, viewLoopTop);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(0);
                return;
            }
        }

        if (table == null)
            throw new SatsaviException($"no such table: {QualifiedTableName(upd.Schema, upd.Table)}");
        if (table.IsView)
            throw new SatsaviException($"cannot modify {upd.Table} because it is a view");
        if (table.IsFts5 || table.IsRTree)
        {
            CompileVirtualTableUpdate(upd, table, b, schema);
            return;
        }
        if (table.RootPage <= 0)
            throw new SatsaviException($"table {upd.Table} may not be modified");

        {
            bool updIsAttached = table != null &&
                                 !string.IsNullOrEmpty(table.Schema) &&
                                 !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
            if (updIsAttached)
                b.AddOp4Str(Opcode.OpenWrite, cursor, rootPage, 0, $"{table!.Schema}.{upd.Table}");
            else
                b.AddOp3(Opcode.OpenWrite, cursor, rootPage, 0);
        }

        var changedValueColSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < upd.Sets.Count; i++)
        {
            var assignment = upd.Sets[i];
            if (!IsIdentityColumnAssignment(upd, assignment.Col, assignment.Val))
                changedValueColSet.Add(assignment.Col);
        }
        var allIndexes = schema.IndexesForTable(upd.Table);
        var updIndexes = new System.Collections.Generic.List<IndexInfo>(allIndexes.Count);
        for (int i = 0; i < allIndexes.Count; i++)
        {
            var idx = allIndexes[i];
            bool match = false;
            for (int j = 0; j < idx.ColumnExprs.Count; j++)
                if (idx.ColumnExprs[j] != null) { match = true; break; }
            if (!match)
                for (int j = 0; j < idx.Columns.Count; j++)
                    if (changedValueColSet.Contains(idx.Columns[j])) { match = true; break; }
            if (match) updIndexes.Add(idx);
        }
        const int updIdxBase = 100;
        for (int ii = 0; ii < updIndexes.Count; ii++)
            b.AddOp4Str(Opcode.OpenIndex, updIdxBase + ii, 0, 0, updIndexes[ii].Name);

        var ctx = new CompileContext { Builder = b, Schema = schema };
        var ti = table ?? throw new SatsaviException($"no such table: {upd.Table}");
        ctx.Tables.Add((upd.Alias ?? upd.Table, ti, cursor));
        var updateForeignKeys = ForeignKeysApply(ti, schema) ? new ForeignKeyEmitter(b, ctx, schema) : null;

        void EmitForeignKeysBeforeWrite(int oldBase, int newBase)
            => updateForeignKeys?.EmitParentRestrictChecks(ti, oldBase, newBase, restrictOnly: true, onDelete: false, updatedColNames);

        void EmitForeignKeysAfterWrite(int oldBase, int newBase)
        {
            if (updateForeignKeys == null)
                return;
            updateForeignKeys.EmitChildChecks(ti, newBase, updatedColNames);
            updateForeignKeys.EmitParentActions(ti, oldBase, newBase, onDelete: false, updatedColNames);
            updateForeignKeys.EmitParentRestrictChecks(ti, oldBase, newBase, restrictOnly: false, onDelete: false, updatedColNames);
        }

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
        var limit = EmitLimitSetup(upd.Limit, upd.Offset, ctx, b);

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

            int sortSkip = b.MakeLabel();
            EmitLimitCheck(limit, sortSkip, sortEnd, b);

            int nCols2 = upd.Sets.Count > 0 ? upd.Sets.Count : 1;
            int nUpdCols2 = table?.Columns.Count ?? nCols2;
            int baseReg2 = ctx.AllocTemp(nCols2);
            int recReg2 = ctx.AllocTemp();
            for (int i = 0; i < upd.Sets.Count; i++)
                ExprCompiler.Compile(upd.Sets[i].Val, baseReg2 + i, ctx);

            int oldRowBase2 = ctx.AllocTemp(nUpdCols2);
            for (int ci = 0; ci < nUpdCols2; ci++)
                ExprCompiler.EmitTableColumnRead(b, cursor, ci, table, oldRowBase2 + ci);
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
                updatedCols: updatedColNames);
            EmitForeignKeysBeforeWrite(oldRowBase2, newRowBase2);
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
            EmitPositionedUpdateInsert(b, cursor, recReg2, rowidReg);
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
            EmitForeignKeysAfterWrite(oldRowBase2, newRowBase2);
            TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.After, schema, b,
                newRowBase: newRowBase2, nCols: nUpdCols2, oldRowBase: oldRowBase2,
                updatedCols: updatedColNames);

            if (upd.Returning != null && upd.Returning.Count > 0)
                EmitReturningFromRegs(upd.Returning, newRowBase2, nUpdCols2, rowidReg, table, ctx, b);

            b.ResolveLabel(sortSkip);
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
            int patchColumnIndex = CanUseSingleColumnRecordPatch(upd, table!, schema, updIndexes)
                ? table!.ColumnIndex(upd.Sets[0].Col)
                : -1;

            void EmitUpdateBody()
            {
                if (patchColumnIndex >= 0)
                {
                    b.AddOp2(Opcode.Rowid, cursor, rowidReg);
                    ExprCompiler.Compile(upd.Sets[0].Val, baseReg, ctx);
                    int patchAddr = b.AddOp4Int(
                        Opcode.PatchRecord, cursor, baseReg, recReg, patchColumnIndex);
                    b.Vdbe.AOp[patchAddr].P5 = VdbeOpFlags.PatchInPlaceAndSkipInsert;
                    EmitPositionedUpdateInsert(b, cursor, recReg, rowidReg);
                    return;
                }
                for (int ci = 0; ci < nUpdCols; ci++)
                    ExprCompiler.EmitTableColumnRead(b, cursor, ci, table, oldRowBase + ci);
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
                    updatedCols: updatedColNames);
                EmitForeignKeysBeforeWrite(oldRowBase, newRowBase);
                EmitPositionedUpdateInsert(b, cursor, recReg, rowidReg);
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
                EmitForeignKeysAfterWrite(oldRowBase, newRowBase);
                TriggerCompiler.EmitTriggers(upd.Table, TriggerEvent.Update, TriggerTiming.After, schema, b,
                    newRowBase: newRowBase, nCols: nUpdCols, oldRowBase: oldRowBase,
                    updatedCols: updatedColNames);
                if (upd.Returning != null && upd.Returning.Count > 0)
                    EmitReturningFromRegs(upd.Returning, newRowBase, nUpdCols, rowidReg, table, ctx, b);
            }

            bool hasFrom = upd.From != null && upd.From.Count > 0;
            var updTerms = CollectWhereTerms(upd.Where);
            var updQPlan = (!hasFrom && upd.Where != null)
                ? SelectQueryPlan(updTerms, upd.Alias ?? upd.Table, table!, schema)
                : new QueryPlan();
            MarkUntrackedResidualIfNeeded(upd.Where, updQPlan);
            bool canUseRowidFastUpdate =
                updQPlan.Type == QueryPlan.PlanType.RowidEquality &&
                CanUseRowidUpdateFastPath(upd, table!, schema, allIndexes);

            if (updQPlan.Type == QueryPlan.PlanType.RowidEquality)
            {

                int rowidRegU = ctx.AllocTemp();
                ExprCompiler.Compile(updQPlan.EqualityTerm!.Value.ValueExpr, rowidRegU, ctx);
                int exitLU = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, exitLU, rowidRegU);
                if (updQPlan.RemainingTerms.Count > 0 && upd.Where != null)
                {
                    int condRegU = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condRegU, ctx);
                    b.AddOp2(Opcode.IfNot, condRegU, exitLU);
                }
                EmitLimitCheck(limit, exitLU, exitLU, b);
                if (canUseRowidFastUpdate)
                {
                    EmitRowidFastUpdateBody(upd, b, ctx, table!, cursor, rowidReg, newRowBase, nUpdCols, recReg);
                    b.Vdbe.SkipsStatementJournal = !IsReferencedByForeignKey(upd.Table, schema);
                }
                else
                    EmitUpdateBody();
                b.ResolveLabel(exitLU);
            }
            else if (updQPlan.Type == QueryPlan.PlanType.RowidRange)
            {
                int exitLU = b.MakeLabel();
                int rangeUpdateRowidsReg = ctx.AllocTemp();

                if (updQPlan.LowerBound != null)
                {
                    int rowidRegU = ctx.AllocTemp();
                    ExprCompiler.Compile(updQPlan.LowerBound.Value.ValueExpr, rowidRegU, ctx);
                    var seekOpU = updQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                    b.AddOp4Int(seekOpU, cursor, exitLU, rowidRegU, 1);
                }
                else
                {
                    b.AddOp2(Opcode.Rewind, cursor, exitLU);
                }

                int loopTopU = b.Vdbe.NOp;

                if (updQPlan.UpperBound != null)
                {
                    int rowidRegU2 = ctx.AllocTemp();
                    int upperRegU = ctx.AllocTemp();
                    b.AddOp2(Opcode.Rowid, cursor, rowidRegU2);
                    ExprCompiler.Compile(updQPlan.UpperBound.Value.ValueExpr, upperRegU, ctx);
                    var stopOpU = updQPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                    b.AddOp3(stopOpU, rowidRegU2, exitLU, upperRegU);
                }

                int skipCollectLU = b.MakeLabel();
                int conditionRegU = ctx.AllocTemp();
                ExprCompiler.Compile(upd.Where!, conditionRegU, ctx);
                b.AddOp2(Opcode.IfNot, conditionRegU, skipCollectLU);
                int collectRowidRegU = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, cursor, collectRowidRegU);
                b.AddOp2(Opcode.RowidListAdd, rangeUpdateRowidsReg, collectRowidRegU);
                b.ResolveLabel(skipCollectLU);
                b.AddOp2(Opcode.Next, cursor, loopTopU);
                b.ResolveLabel(exitLU);

                int drainEndLU = b.MakeLabel();
                int drainTopLU = b.Vdbe.NOp;
                int updateRowidReg = ctx.AllocTemp();
                b.AddOp3(Opcode.RowidListRead, rangeUpdateRowidsReg, drainEndLU, updateRowidReg);
                int seekSkipLU = b.MakeLabel();
                b.AddOp3(Opcode.SeekRowid, cursor, seekSkipLU, updateRowidReg);
                EmitLimitCheck(limit, seekSkipLU, drainEndLU, b);
                EmitUpdateBody();
                b.ResolveLabel(seekSkipLU);
                b.AddOp2(Opcode.Goto, 0, drainTopLU);
                b.ResolveLabel(drainEndLU);
            }
            else if ((updQPlan.Type == QueryPlan.PlanType.IndexEquality ||
                      updQPlan.Type == QueryPlan.PlanType.IndexRange) &&
                     schema.FindIndex(updQPlan.IndexName!) != null)
            {

                int seekIdxCsrU = updIdxBase + updIndexes.Count;
                b.AddOp4Str(Opcode.OpenIndex, seekIdxCsrU, 0, 0, updQPlan.IndexName!);
                bool mutatesSeekIndex = updIndexes.Any(index =>
                    string.Equals(index.Name, updQPlan.IndexName, StringComparison.OrdinalIgnoreCase));

                int keyRegU = ctx.AllocTemp();
                int scanEndLU2 = b.MakeLabel();

                if (updQPlan.Type == QueryPlan.PlanType.IndexEquality)
                {
                    ExprCompiler.Compile(updQPlan.EqualityTerm!.Value.ValueExpr, keyRegU, ctx);
                    b.AddOp4Int(Opcode.SeekGE, seekIdxCsrU, scanEndLU2, keyRegU, 1);
                }
                else
                {
                    if (updQPlan.LowerBound != null)
                    {
                        ExprCompiler.Compile(updQPlan.LowerBound.Value.ValueExpr, keyRegU, ctx);
                        var seekOpU = updQPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOpU, seekIdxCsrU, scanEndLU2, keyRegU, 1);
                    }
                    else b.AddOp2(Opcode.Rewind, seekIdxCsrU, scanEndLU2);
                }

                int loopTopU = b.Vdbe.NOp;

                if (updQPlan.Type == QueryPlan.PlanType.IndexEquality)
                    b.AddOp4Int(Opcode.IdxGT, seekIdxCsrU, scanEndLU2, keyRegU, 1);
                else if (updQPlan.UpperBound != null)
                {
                    int ubRegU = ctx.AllocTemp();
                    ExprCompiler.Compile(updQPlan.UpperBound.Value.ValueExpr, ubRegU, ctx);
                    var stopOpU = updQPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                    b.AddOp4Int(stopOpU, seekIdxCsrU, scanEndLU2, ubRegU, 1);
                }

                if (!mutatesSeekIndex)
                {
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
                    EmitLimitCheck(limit, skipLU, scanEndLU2, b);

                    EmitUpdateBody();

                    b.ResolveLabel(skipLU);
                    b.AddOp2(Opcode.Next, seekIdxCsrU, loopTopU);
                    b.ResolveLabel(scanEndLU2);
                }
                else
                {
                    int indexUpdateRowidsReg = ctx.AllocTemp();
                    int collectRowidRegU = ctx.AllocTemp();
                    b.AddOp2(Opcode.IdxRowid, seekIdxCsrU, collectRowidRegU);
                    b.AddOp2(Opcode.RowidListAdd, indexUpdateRowidsReg, collectRowidRegU);
                    b.AddOp2(Opcode.Next, seekIdxCsrU, loopTopU);
                    b.ResolveLabel(scanEndLU2);

                    int drainEndLU2 = b.MakeLabel();
                    int drainTopU = b.Vdbe.NOp;
                    int idxRowRegU = ctx.AllocTemp();
                    b.AddOp3(Opcode.RowidListRead, indexUpdateRowidsReg, drainEndLU2, idxRowRegU);
                    int skipLU = b.MakeLabel();
                    b.AddOp3(Opcode.SeekRowid, cursor, skipLU, idxRowRegU);

                    if (upd.Where != null && updQPlan.RemainingTerms.Count > 0)
                    {
                        int condRegU2 = ctx.AllocTemp();
                        ExprCompiler.Compile(upd.Where, condRegU2, ctx);
                        b.AddOp2(Opcode.IfNot, condRegU2, skipLU);
                    }
                    EmitLimitCheck(limit, skipLU, drainEndLU2, b);

                    EmitUpdateBody();

                    b.ResolveLabel(skipLU);
                    b.AddOp2(Opcode.Goto, 0, drainTopU);
                    b.ResolveLabel(drainEndLU2);
                }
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

                int rowSkipLabel = b.MakeLabel();
                EmitLimitCheck(limit, rowSkipLabel, endLabel, b);

                EmitUpdateBody();

                if (upd.Where != null) b.ResolveLabel(skipLabel);
                b.ResolveLabel(rowSkipLabel);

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

    private static void CompileVirtualTableUpdate(UpdateStmt upd, TableInfo table, VdbeBuilder b, DatabaseSchema schema)
    {
        const int tableCursor = 0;
        const int pendingCursor = 91;
        int columnCount = table.Columns.Count;
        var setColumns = new int[upd.Sets.Count];
        for (int i = 0; i < upd.Sets.Count; i++)
        {
            setColumns[i] = table.ColumnIndex(upd.Sets[i].Col);
            if (setColumns[i] < 0)
                throw new SatsaviException($"no such column: {upd.Sets[i].Col}");
            if (table.IsFts5 && setColumns[i] == 0)
                throw new SatsaviException($"cannot UPDATE the hidden column of {upd.Table}");
        }

        b.AllocCursor(pendingCursor + 1);
        b.AddOp4Str(Opcode.OpenWrite, tableCursor, 0, 0, upd.Table);
        b.AddOp2(Opcode.OpenEphemeral, pendingCursor, columnCount + 1);
        var ctx = new CompileContext { Builder = b, Schema = schema };
        ctx.Tables.Add((upd.Alias ?? upd.Table, table, tableCursor));
        int rowReg = ctx.AllocTemp(columnCount + 1);
        int valuesReg = ctx.AllocTemp(Math.Max(upd.Sets.Count, 1));
        int recordReg = ctx.AllocTemp();
        int pendingRowid = ctx.AllocTemp();

        int scanEnd = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, tableCursor, scanEnd);
        int scanTop = b.Vdbe.NOp;
        int skip = b.MakeLabel();
        if (upd.Where != null)
        {
            int whereReg = ctx.AllocTemp();
            ExprCompiler.Compile(upd.Where, whereReg, ctx);
            b.AddOp2(Opcode.IfNot, whereReg, skip);
        }
        for (int i = 0; i < upd.Sets.Count; i++)
            ExprCompiler.Compile(upd.Sets[i].Val, valuesReg + i, ctx);
        for (int i = 0; i < columnCount; i++)
            b.AddOp3(Opcode.Column, tableCursor, i, rowReg + i);
        for (int i = 0; i < upd.Sets.Count; i++)
            b.AddOp2(Opcode.SCopy, valuesReg + i, rowReg + setColumns[i]);
        b.AddOp2(Opcode.Rowid, tableCursor, rowReg + columnCount);
        b.AddOp3(Opcode.MakeRecord, rowReg, columnCount + 1, recordReg);
        b.AddOp3(Opcode.NewRowid, pendingCursor, pendingRowid, 0);
        b.AddOp3(Opcode.Insert, pendingCursor, recordReg, pendingRowid);
        b.ResolveLabel(skip);
        b.AddOp2(Opcode.Next, tableCursor, scanTop);
        b.ResolveLabel(scanEnd);

        int writeEnd = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, pendingCursor, writeEnd);
        int writeTop = b.Vdbe.NOp;
        for (int i = 0; i <= columnCount; i++)
            b.AddOp3(Opcode.Column, pendingCursor, i, rowReg + i);
        b.AddOp3(Opcode.MakeRecord, rowReg, columnCount, recordReg);
        b.AddOp3(Opcode.Insert, tableCursor, recordReg, rowReg + columnCount);
        b.AddOp2(Opcode.Next, pendingCursor, writeTop);
        b.ResolveLabel(writeEnd);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void EmitRowidFastUpdateBody(UpdateStmt upd, VdbeBuilder b, CompileContext ctx, TableInfo table,
        int cursor, int rowidReg, int newRowBase, int nUpdCols, int recReg)
    {
        b.AddOp2(Opcode.Rowid, cursor, rowidReg);
        var setRegs = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < upd.Sets.Count; i++)
        {
            int setReg = ctx.AllocTemp();
            ExprCompiler.Compile(upd.Sets[i].Val, setReg, ctx);
            setRegs[upd.Sets[i].Col] = setReg;
        }

        for (int ci = 0; ci < nUpdCols; ci++)
        {
            var colName = table.Columns[ci].Name;
            if (setRegs.TryGetValue(colName, out int setReg))
                b.AddOp2(Opcode.SCopy, setReg, newRowBase + ci);
            else if (ci == table.PkColumnIndex)
                b.AddOp2(Opcode.SCopy, rowidReg, newRowBase + ci);
            else
                ExprCompiler.EmitTableColumnRead(b, cursor, ci, table, newRowBase + ci);
        }

        b.AddOp3(Opcode.MakeRecord, newRowBase, nUpdCols, recReg);
        EmitPositionedUpdateInsert(b, cursor, recReg, rowidReg);
    }

    private static void EmitPositionedUpdateInsert(
        VdbeBuilder b,
        int cursor,
        int recordReg,
        int rowidReg)
    {
        int insertAddr = b.AddOp3(Opcode.Insert, cursor, recordReg, rowidReg);
        b.Vdbe.AOp[insertAddr].P5 = VdbeOpFlags.InsertUseCurrentPosition;
    }

    private static bool CanUseRowidUpdateFastPath(UpdateStmt upd, TableInfo table, DatabaseSchema schema, IReadOnlyList<IndexInfo> allIndexes)
    {
        if (upd.Returning is { Count: > 0 } ||
            upd.OrderBy is { Count: > 0 } ||
            upd.Limit != null ||
            upd.From is { Count: > 0 } ||
            upd.Ctes is { Count: > 0 } ||
            table.IsView ||
            table.IsStrict ||
            table.CheckExprs.Count > 0 ||
            table.ForeignKeys.Count > 0 ||
            (schema.ForeignKeysEnabled && IsReferencedByForeignKey(upd.Table, schema)) ||
            allIndexes.Count > 0)
            return false;

        for (int i = 0; i < table.Columns.Count; i++)
            if (table.Columns[i].NotNull)
                return false;

        if (schema.HasTriggerForTable(upd.Table, TriggerEvent.Update))
            return false;

        for (int i = 0; i < upd.Sets.Count; i++)
        {
            var col = upd.Sets[i].Col;
            int colIndex = table.ColumnIndex(col);
            if (colIndex < 0 || colIndex == table.PkColumnIndex ||
                string.Equals(col, "rowid", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(col, "_rowid_", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(col, "oid", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static bool CanUseSingleColumnRecordPatch(
        UpdateStmt upd,
        TableInfo table,
        DatabaseSchema schema,
        IReadOnlyList<IndexInfo> affectedIndexes)
    {
        if (upd.Sets.Count != 1 ||
            upd.Returning is { Count: > 0 } ||
            upd.OrderBy is { Count: > 0 } ||
            upd.Limit != null ||
            upd.From is { Count: > 0 } ||
            upd.Ctes is { Count: > 0 } ||
            table.IsView || table.WithoutRowid || table.IsStrict ||
            table.CheckExprs.Count > 0 || table.ForeignKeys.Count > 0 ||
            (schema.ForeignKeysEnabled && IsReferencedByForeignKey(upd.Table, schema)) ||
            affectedIndexes.Count > 0 ||
            table.Columns.Any(column => column.IsGenerated))
            return false;

        int columnIndex = table.ColumnIndex(upd.Sets[0].Col);
        if (columnIndex < 0 || columnIndex == table.PkColumnIndex ||
            table.Columns[columnIndex].NotNull)
            return false;
        for (int i = 0; i < columnIndex; i++)
        {
            if (table.Columns[i].DefaultExpr != null)
                return false;
        }

        string column = upd.Sets[0].Col;
        if (string.Equals(column, "rowid", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(column, "_rowid_", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(column, "oid", StringComparison.OrdinalIgnoreCase))
            return false;

        return !schema.HasTriggerForTable(upd.Table, TriggerEvent.Update);
    }

    private static bool IsIdentityColumnAssignment(UpdateStmt update, string targetColumn, Expr value)
    {
        if (value.Kind != ExprKind.Column ||
            !string.Equals(value.Name, targetColumn, StringComparison.OrdinalIgnoreCase))
            return false;

        return value.TableName == null ||
               string.Equals(value.TableName, update.Alias, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value.TableName, update.Table, StringComparison.OrdinalIgnoreCase);
    }
}
