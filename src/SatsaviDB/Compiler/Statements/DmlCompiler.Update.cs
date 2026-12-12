using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using VdbeType = SatsaviDB.Execution.Vdbe;
using SatsaviDB.Infrastructure.Common;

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
            if (schema.TriggersForTable(table, TriggerEvent.Update, TriggerTiming.InsteadOf,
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
                var updColToIdx = new System.Collections.Generic.Dictionary<string, int>(SqlIdentifier.Comparer);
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
                    TriggerCompiler.EmitTriggers(table!, TriggerEvent.Update, TriggerTiming.InsteadOf, schema, b,
                        newRowBase: newReg, nCols: nCols2, oldRowBase: oldReg,
                        updatedCols: updatedColNames);
                    b.ResolveLabel(skipLbl);
                }
                else
                {
                    TriggerCompiler.EmitTriggers(table!, TriggerEvent.Update, TriggerTiming.InsteadOf, schema, b,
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
        EnsureTableMayBeModified(table, schema);
        upd.Returning = ExpandReturning(upd.Returning, table);
        if (table.IsFts5 || table.IsRTree)
        {
            CompileVirtualTableUpdate(upd, table, b, schema);
            return;
        }
        if (table.RootPage <= 0)
            throw new SatsaviException($"table {upd.Table} may not be modified");

        bool updIsAttached = !string.IsNullOrEmpty(table.Schema) &&
                             !SqlIdentifier.Equals(table.Schema, "main");
        if (updIsAttached)
            b.AddOp4Str(Opcode.OpenWrite, cursor, rootPage, 0, $"{table.Schema}.{upd.Table}");
        else
            b.AddOp3(Opcode.OpenWrite, cursor, rootPage, 0);

        var ctx = new CompileContext { Builder = b, Schema = schema };
        ctx.Tables.Add((upd.Alias ?? upd.Table, table, cursor));
        var row = new UpdateRowCompilation(upd, table, b, ctx, schema, updatedColNames);
        var allIndexes = schema.IndexesForTable(table);
        var updIndexes = row.MaintainedIndexes;
        row.OpenIndexes();

        if (upd.Ctes != null && upd.Ctes.Count > 0)
            SetupDmlCtes(upd.Ctes, ctx, b, schema, 200);

        int fromCursorBase = 50;
        var fromActualCursors = new List<int>();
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
                SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, fCur, fromRp, fromTi);
                ctx.Tables.Add((fromItem.Alias ?? fromItem.TableName, fromTi, fCur));
                fromActualCursors.Add(fCur);
            }
        }

        bool needsSort = upd.OrderBy != null && upd.OrderBy.Count > 0;
        var limit = EmitLimitSetup(upd.Limit, upd.Offset, ctx, b);
        row.AllocateRegisters();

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
            int skipSorterInsert = b.MakeLabel();
            if (upd.Where != null)
            {
                int cReg = ctx.AllocTemp();
                ExprCompiler.Compile(upd.Where, cReg, ctx);
                b.AddOp2(Opcode.IfNot, cReg, skipSorterInsert);
            }
            int sortKeyBase = ctx.AllocTemp(nSortKeys + 1);
            for (int ki = 0; ki < nSortKeys; ki++)
                ExprCompiler.Compile(upd.OrderBy[ki].Expr, sortKeyBase + ki, ctx);
            b.AddOp2(Opcode.Rowid, cursor, sortKeyBase + nSortKeys);
            b.AddOp3(Opcode.SorterInsert, sorterCur, sortKeyBase, nSortKeys + 1);
            b.ResolveLabel(skipSorterInsert);
            b.AddOp2(Opcode.Next, cursor, scanTop);
            b.ResolveLabel(endLabel1);

            b.AddOp1(Opcode.SorterSort, sorterCur);
            int sortEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, sorterCur, sortEnd);
            int sortLoop = b.Vdbe.NOp;
            int sortSkip = b.MakeLabel();
            int rowidReg = ctx.AllocTemp();
            b.AddOp3(Opcode.SorterData, sorterCur, rowidReg, 1);
            b.AddOp3(Opcode.SeekRowid, cursor, sortSkip, rowidReg);
            EmitLimitCheck(limit, sortSkip, sortEnd, b);
            row.EmitRow(sortSkip);
            b.ResolveLabel(sortSkip);
            b.AddOp2(Opcode.SorterNext, sorterCur, sortLoop);
            b.ResolveLabel(sortEnd);
        }
        else
        {
            int nUpdCols = table.Columns.Count;
            int fastRowidReg = ctx.AllocTemp();
            int fastRecordReg = ctx.AllocTemp();
            int fastValueReg = ctx.AllocTemp();
            int fastRowBase = ctx.AllocTemp(Math.Max(nUpdCols, 1));
            int patchColumnIndex = !row.MovesRows && CanUseSingleColumnRecordPatch(upd, table, schema, updIndexes)
                ? table.ColumnIndex(upd.Sets[0].Col)
                : -1;

            void EmitUpdateBody(int skipLabel)
            {
                if (patchColumnIndex >= 0)
                {
                    b.AddOp2(Opcode.Rowid, cursor, fastRowidReg);
                    ExprCompiler.Compile(upd.Sets[0].Val, fastValueReg, ctx);
                    ExprCompiler.EmitColumnStorageAffinity(b, table, patchColumnIndex, fastValueReg);
                    int patchAddr = b.AddOp4Int(
                        Opcode.PatchRecord, cursor, fastValueReg, fastRecordReg, patchColumnIndex);
                    b.Vdbe.AOp[patchAddr].P5 = VdbeOpFlags.PatchInPlaceAndSkipInsert;
                    EmitPositionedUpdateInsert(b, cursor, fastRecordReg, fastRowidReg);
                    return;
                }
                row.EmitRow(skipLabel);
            }

            bool hasFrom = upd.From != null && upd.From.Count > 0;
            if (!hasFrom)
                ComparisonLiteralAffinity.Apply(upd.Where, upd.Alias ?? upd.Table, table!);
            var updTerms = CollectWhereTerms(upd.Where);
            var updQPlan = (!hasFrom && upd.Where != null)
                ? SelectQueryPlan(updTerms, upd.Alias ?? upd.Table, table, schema)
                : new QueryPlan();
            MarkUntrackedResidualIfNeeded(upd.Where, updQPlan);
            bool canUseRowidFastUpdate =
                updQPlan.Type == QueryPlan.PlanType.RowidEquality &&
                !row.MovesRows &&
                CanUseRowidUpdateFastPath(upd, table, schema, allIndexes);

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
                    EmitRowidFastUpdateBody(upd, b, ctx, table, cursor, fastRowidReg, fastRowBase, nUpdCols, fastRecordReg);
                    b.Vdbe.SkipsStatementJournal = !IsReferencedByForeignKey(upd.Table, schema);
                }
                else
                    EmitUpdateBody(exitLU);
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

                EmitRowidListDrain(rangeUpdateRowidsReg, cursor, limit, ctx, b, EmitUpdateBody);
            }
            else if ((updQPlan.Type == QueryPlan.PlanType.IndexEquality ||
                      updQPlan.Type == QueryPlan.PlanType.IndexRange) &&
                     schema.FindIndex(updQPlan.IndexName!) != null)
            {
                int seekIdxCsrU = UpdateIndexCursorBase + row.OpenIndexCount;
                b.AddOp4Str(Opcode.OpenIndex, seekIdxCsrU, 0, 0, updQPlan.IndexName!);
                bool collectFirst = row.NeedsTwoPass || row.Maintains(updQPlan.IndexName!);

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

                if (!collectFirst)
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

                    EmitUpdateBody(skipLU);

                    b.ResolveLabel(skipLU);
                    b.AddOp2(Opcode.Next, seekIdxCsrU, loopTopU);
                    b.ResolveLabel(scanEndLU2);
                }
                else
                {
                    int indexUpdateRowidsReg = ctx.AllocTemp();
                    int collectRowidRegU = ctx.AllocTemp();
                    int skipCollect = b.MakeLabel();
                    b.AddOp2(Opcode.IdxRowid, seekIdxCsrU, collectRowidRegU);
                    if (upd.Where != null && updQPlan.RemainingTerms.Count > 0)
                    {
                        b.AddOp3(Opcode.NotExists, cursor, skipCollect, collectRowidRegU);
                        int condRegU2 = ctx.AllocTemp();
                        ExprCompiler.Compile(upd.Where, condRegU2, ctx);
                        b.AddOp2(Opcode.IfNot, condRegU2, skipCollect);
                    }
                    b.AddOp2(Opcode.RowidListAdd, indexUpdateRowidsReg, collectRowidRegU);
                    b.ResolveLabel(skipCollect);
                    b.AddOp2(Opcode.Next, seekIdxCsrU, loopTopU);
                    b.ResolveLabel(scanEndLU2);

                    EmitRowidListDrain(indexUpdateRowidsReg, cursor, limit, ctx, b, EmitUpdateBody);
                }
            }
            else if (row.NeedsTwoPass && fromActualCursors.Count == 0)
            {
                int scanRowidsReg = ctx.AllocTemp();
                int endLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, cursor, endLabel);
                int loopTop = b.Vdbe.NOp;
                int skipCollect = b.MakeLabel();
                if (upd.Where != null)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, skipCollect);
                }
                int collectRowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, cursor, collectRowidReg);
                b.AddOp2(Opcode.RowidListAdd, scanRowidsReg, collectRowidReg);
                b.ResolveLabel(skipCollect);
                b.AddOp2(Opcode.Next, cursor, loopTop);
                b.ResolveLabel(endLabel);

                EmitRowidListDrain(scanRowidsReg, cursor, limit, ctx, b, EmitUpdateBody);
            }
            else
            {
                bool collectJoinRows = row.NeedsTwoPass;
                const int joinRowsSorter = 201;
                int joinRowBase = 0;
                int joinRowSequence = 0;
                if (collectJoinRows)
                {
                    b.AddOp4(Opcode.SorterOpen, joinRowsSorter, 1, 0,
                        new P4Union { Ai = new[] { 0 } }, P4Type.IntArray);
                    joinRowSequence = ctx.AllocTemp(2 + row.SetValueCount);
                    joinRowBase = joinRowSequence + 1;
                    b.AddOp2(Opcode.Integer, 0, joinRowSequence);
                }

                bool joinsFrom = fromActualCursors.Count > 0;
                int matchedReg = 0;
                int scratchValues = 0;
                int heldValues = 0;
                if (joinsFrom)
                {
                    matchedReg = ctx.AllocTemp();
                    scratchValues = ctx.AllocTemp(Math.Max(row.SetValueCount, 1));
                    heldValues = ctx.AllocTemp(Math.Max(row.SetValueCount, 1));
                }

                int endLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, cursor, endLabel);
                int loopTop = b.Vdbe.NOp;
                if (joinsFrom)
                    b.AddOp2(Opcode.Integer, 0, matchedReg);

                var fromLoopTops = new List<int>();
                var fromEndLabels = new List<int>();
                for (int fi = 0; fi < fromActualCursors.Count; fi++)
                {
                    int fCur2 = fromActualCursors[fi];
                    int fEnd = b.MakeLabel();
                    fromEndLabels.Add(fEnd);
                    b.AddOp2(Opcode.Rewind, fCur2, fEnd);
                    fromLoopTops.Add(b.Vdbe.NOp);
                }

                void EmitUpdateOrCollect(int skipLabel, int presetValues)
                {
                    if (!collectJoinRows)
                    {
                        if (presetValues > 0)
                            row.EmitRow(skipLabel, presetValues);
                        else
                            EmitUpdateBody(skipLabel);
                        return;
                    }

                    b.AddOp2(Opcode.AddImm, joinRowSequence, 1);
                    b.AddOp2(Opcode.Rowid, cursor, joinRowBase);
                    if (presetValues > 0)
                        b.AddOp3(Opcode.Copy, presetValues, joinRowBase + 1, Math.Max(row.SetValueCount, 1) - 1);
                    else
                        row.EmitSetValues(joinRowBase + 1);
                    b.AddOp3(Opcode.SorterInsert, joinRowsSorter, joinRowSequence, 2 + row.SetValueCount);
                }

                int rowSkipLabel = b.MakeLabel();
                if (upd.Where != null)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(upd.Where, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, rowSkipLabel);
                }

                if (joinsFrom)
                {
                    EmitHeldFromMatch(row, scratchValues, heldValues, matchedReg, b);
                }
                else
                {
                    EmitLimitCheck(limit, rowSkipLabel, endLabel, b);
                    EmitUpdateOrCollect(rowSkipLabel, 0);
                }

                b.ResolveLabel(rowSkipLabel);

                for (int fi = fromActualCursors.Count - 1; fi >= 0; fi--)
                {
                    b.AddOp2(Opcode.Next, fromActualCursors[fi], fromLoopTops[fi]);
                    b.ResolveLabel(fromEndLabels[fi]);
                }

                if (joinsFrom)
                {
                    int targetSkip = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, matchedReg, targetSkip);
                    EmitLimitCheck(limit, targetSkip, endLabel, b);
                    EmitUpdateOrCollect(targetSkip, heldValues);
                    b.ResolveLabel(targetSkip);
                }

                b.AddOp2(Opcode.Next, cursor, loopTop);
                b.ResolveLabel(endLabel);

                if (collectJoinRows)
                {
                    b.AddOp1(Opcode.SorterSort, joinRowsSorter);
                    int drainEnd = b.MakeLabel();
                    b.AddOp2(Opcode.Rewind, joinRowsSorter, drainEnd);
                    int drainTop = b.Vdbe.NOp;
                    int drainSkip = b.MakeLabel();
                    b.AddOp3(Opcode.SorterData, joinRowsSorter, joinRowBase, 1 + row.SetValueCount);
                    b.AddOp3(Opcode.SeekRowid, cursor, drainSkip, joinRowBase);
                    row.EmitRow(drainSkip, joinRowBase + 1);
                    b.ResolveLabel(drainSkip);
                    b.AddOp2(Opcode.SorterNext, joinRowsSorter, drainTop);
                    b.ResolveLabel(drainEnd);
                }
            }
        }
        b.AddOp0(Opcode.Halt);
        SetReturningColumnNames(b, upd.Returning, table);
    }

    private static void EmitHeldFromMatch(UpdateRowCompilation row, int scratchValues, int heldValues, int matchedReg,
        VdbeBuilder b)
    {
        row.EmitSetValues(scratchValues);
        b.AddOp3(Opcode.Copy, scratchValues, heldValues, Math.Max(row.SetValueCount, 1) - 1);
        b.AddOp2(Opcode.Integer, 1, matchedReg);
    }

    private static void EmitRowidListDrain(int listReg, int cursor, DmlLimit limit, CompileContext ctx, VdbeBuilder b,
        Action<int> emitBody)
    {
        int drainEnd = b.MakeLabel();
        int drainTop = b.Vdbe.NOp;
        int rowidReg = ctx.AllocTemp();
        b.AddOp3(Opcode.RowidListRead, listReg, drainEnd, rowidReg);
        int skip = b.MakeLabel();
        b.AddOp3(Opcode.SeekRowid, cursor, skip, rowidReg);
        EmitLimitCheck(limit, skip, drainEnd, b);
        emitBody(skip);
        b.ResolveLabel(skip);
        b.AddOp2(Opcode.Goto, 0, drainTop);
        b.ResolveLabel(drainEnd);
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
        if (table.IsFts5)
            b.AddOp2(Opcode.Null, 0, rowReg);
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
        int rowDone = b.MakeLabel();
        int rowidReg = rowReg + columnCount;
        if (table.IsRTree && Array.IndexOf(setColumns, RowidAliasColumn(table)) >= 0)
        {
            int idReg = rowReg + RowidAliasColumn(table);
            EmitRTreeRowMove(upd.OnConflict, table, tableCursor, idReg, rowidReg, rowDone, b);
            rowidReg = idReg;
        }
        b.AddOp3(Opcode.MakeRecord, rowReg, columnCount, recordReg);
        b.AddOp3(Opcode.Insert, tableCursor, recordReg, rowidReg);
        b.ResolveLabel(rowDone);
        b.AddOp2(Opcode.Next, pendingCursor, writeTop);
        b.ResolveLabel(writeEnd);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(0);
    }

    private static void EmitRTreeRowMove(
        ConflictClause mode, TableInfo table, int cursor, int newRowidReg, int oldRowidReg, int rowDone, VdbeBuilder b)
    {
        int assignRowid = b.MakeLabel();
        int mismatch = b.MakeLabel();
        int unchanged = b.MakeLabel();
        int available = b.MakeLabel();
        b.AddOp2(Opcode.IsNull, newRowidReg, assignRowid);
        b.AddOp2(Opcode.MustBeInt, newRowidReg, mismatch);
        b.AddOp3(Opcode.Eq, newRowidReg, unchanged, oldRowidReg);
        b.AddOp3(Opcode.NotFound, cursor, available, newRowidReg);
        if (mode == ConflictClause.Ignore)
        {
            b.AddOp2(Opcode.Goto, 0, rowDone);
        }
        else if (mode == ConflictClause.Replace)
        {
            b.AddOp2(Opcode.Delete, cursor, 0);
        }
        else
        {
            int action = mode switch
            {
                ConflictClause.Fail => ConstraintAction.Fail,
                ConflictClause.Rollback => ConstraintAction.Rollback,
                _ => ConstraintAction.Abort,
            };
            b.AddOp4Str(Opcode.Halt, RowidConflictCode(table), action, 0,
                $"UNIQUE constraint failed: {table.Name}.{table.Columns[RowidAliasColumn(table)].Name}");
        }

        b.ResolveLabel(available);
        b.AddOp3(Opcode.NotExists, cursor, unchanged, oldRowidReg);
        b.AddOp2(Opcode.Delete, cursor, 0);
        b.AddOp2(Opcode.Goto, 0, unchanged);

        b.ResolveLabel(assignRowid);
        b.AddOp3(Opcode.NotExists, cursor, rowDone, oldRowidReg);
        b.AddOp2(Opcode.Delete, cursor, 0);
        b.AddOp3(Opcode.NewRowid, cursor, newRowidReg, 0);
        b.AddOp2(Opcode.Goto, 0, unchanged);

        b.ResolveLabel(mismatch);
        b.AddOp4Str(Opcode.Halt, (int)ResultCode.Mismatch, 0, 0, "datatype mismatch");
        b.ResolveLabel(unchanged);
    }

    private static void EmitRowidFastUpdateBody(UpdateStmt upd, VdbeBuilder b, CompileContext ctx, TableInfo table,
        int cursor, int rowidReg, int newRowBase, int nUpdCols, int recReg)
    {
        b.AddOp2(Opcode.Rowid, cursor, rowidReg);
        var setRegs = new Dictionary<string, int>(SqlIdentifier.Comparer);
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
            else if (ci == RowidAliasColumn(table))
                b.AddOp2(Opcode.SCopy, rowidReg, newRowBase + ci);
            else
                ExprCompiler.EmitTableColumnRead(b, cursor, ci, table, newRowBase + ci);
        }

        ExprCompiler.EmitStorageAffinity(b, table, newRowBase, nUpdCols);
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
            table.Columns.Exists(static column => column.IsGenerated && column.IsStored) ||
            (schema.ForeignKeysEnabled && IsReferencedByForeignKey(upd.Table, schema)) ||
            allIndexes.Count > 0)
            return false;

        for (int i = 0; i < table.Columns.Count; i++)
            if (table.Columns[i].NotNull)
                return false;

        if (schema.HasTriggerForTable(table, TriggerEvent.Update))
            return false;

        for (int i = 0; i < upd.Sets.Count; i++)
        {
            var col = upd.Sets[i].Col;
            int colIndex = table.ColumnIndex(col);
            if (colIndex < 0 || colIndex == table.PkColumnIndex ||
                SqlIdentifier.Equals(col, "rowid") ||
                SqlIdentifier.Equals(col, "_rowid_") ||
                SqlIdentifier.Equals(col, "oid"))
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
        if (SqlIdentifier.Equals(column, "rowid") ||
            SqlIdentifier.Equals(column, "_rowid_") ||
            SqlIdentifier.Equals(column, "oid"))
            return false;

        return !schema.HasTriggerForTable(table, TriggerEvent.Update);
    }

    private static bool IsIdentityColumnAssignment(UpdateStmt update, string targetColumn, Expr value)
    {
        if (value.Kind != ExprKind.Column ||
            !SqlIdentifier.Equals(value.Name, targetColumn))
            return false;

        return value.TableName == null ||
               SqlIdentifier.Equals(value.TableName, update.Alias) ||
               SqlIdentifier.Equals(value.TableName, update.Table);
    }
}
