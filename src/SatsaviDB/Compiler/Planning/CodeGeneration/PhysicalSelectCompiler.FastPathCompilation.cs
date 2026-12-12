using System;
using System.Collections.Generic;
using SatsaviDB.Functions;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool TryCompilePhysicalFastPath(
        Select sel,
        PhysicalResultShape resultShape,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        var resultExprs = resultShape.ResultExprs;

        if (TryCompileSimpleCountStar(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
            return true;

        if (TryCompileSimpleTableAggregates(sel, resultExprs, ctx, b, cursorMap))
            return true;

        if (TryCompileThreeBucketCaseCount(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
            return true;

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingBoundedRowsSumWindow(sel, resultExprs, ctx, b, ref cursorCount))
        {
            return true;
        }

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingLagLeadDiffWindow(sel, resultExprs, ctx, b, ref cursorCount, cursorMap))
        {
            return true;
        }

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingRankDenseRankWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return true;
        }

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingPartitionedRowNumberWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return true;
        }

        if (resultShape.HasWindowFunctions
            && TryCompileStreamingOrderedRunningWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return true;
        }

        return TryCompileIndexedCountGroupBy(sel, resultExprs, schema, ctx, b, ref cursorCount);
    }

    private static bool TryCompileSimpleCountStar(
        Select sel,
        List<ResultColumn> resultExprs,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        if (resultExprs.Count != 1 ||
            sel.Distinct ||
            sel.GroupBy is { Count: > 0 } ||
            sel.Having != null ||
            sel.OrderBy is { Count: > 0 } ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            cursorMap.Count != 1 ||
            ctx.Tables.Count != 1)
        {
            return false;
        }

        var expr = resultExprs[0].Expression;
        if (!IsCountStarExpr(expr))
            return false;

        if (sel.Where != null)
            return TryCompileIndexedFilteredCountStar(sel, resultExprs, schema, ctx, b, ref cursorCount);

        int countCursor = cursorMap[0].cursor;
        var table = ctx.Tables[0].Table;
        if (!table.IsFts5 && !table.IsRTree && !table.IsFts5Vocab)
        {
            IndexInfo? fullIndex = null;
            foreach (var index in schema.IndexesForTable(table))
            {
                if (index.HasCollatedKeyColumns) continue;
                if (index.WhereExpr == null)
                {
                    fullIndex = index;
                    break;
                }
            }

            if (fullIndex != null)
            {
                countCursor = cursorCount++;
                b.AllocCursor(countCursor + 1);
                b.AddOp4Str(Opcode.OpenIndex, countCursor, 0, 0, fullIndex.Name);
            }
        }

        int resultReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Count, countCursor, resultReg);
        b.AddOp2(Opcode.ResultRow, resultReg, 1);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        b.SetColName(0, 0, resultExprs[0].Alias ?? "COUNT(*)");
        return true;
    }

    private static bool TryCompileIndexedFilteredCountStar(
        Select sel,
        List<ResultColumn> resultExprs,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        var (alias, table, _) = ctx.Tables[0];
        if (string.IsNullOrEmpty(alias))
            return false;
        if (table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        var terms = CollectWhereTerms(sel.Where);
        if (terms.Count == 0)
            return false;

        var qplan = SelectQueryPlan(terms, alias, table, schema);
        if (qplan.RemainingTerms.Count != 0 ||
            qplan.Type is not (QueryPlan.PlanType.IndexEquality or
                QueryPlan.PlanType.IndexRange or
                QueryPlan.PlanType.IndexIsNull))
        {
            return false;
        }

        var index = schema.FindIndex(qplan.IndexName!);
        if (index == null)
            return false;

        int indexCursor = cursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, index.Name);

        int countReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, countReg);

        int prefixKeyCols = qplan.IndexPrefixTerms?.Count ?? 0;
        int keyCols = qplan.Type == QueryPlan.PlanType.IndexEquality && prefixKeyCols > 0
            ? prefixKeyCols
            : prefixKeyCols + 1;
        int keyReg = ctx.AllocTemp(keyCols);
        int exitLabel = b.MakeLabel();

        void CompileIndexPrefix(int destReg)
        {
            if (qplan.IndexPrefixTerms == null)
                return;
            for (int i = 0; i < qplan.IndexPrefixTerms.Count; i++)
                ExprCompiler.Compile(qplan.IndexPrefixTerms[i].ValueExpr, destReg + i, ctx);
        }

        if (qplan.Type == QueryPlan.PlanType.IndexEquality)
        {
            if (prefixKeyCols > 0)
                CompileIndexPrefix(keyReg);
            else
                ExprCompiler.Compile(qplan.EqualityTerm!.Value.ValueExpr, keyReg, ctx);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, exitLabel, keyReg, keyCols);
        }
        else if (qplan.Type == QueryPlan.PlanType.IndexIsNull)
        {
            b.AddOp2(Opcode.Null, 0, keyReg);
            b.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
        }
        else if (qplan.LowerBound != null)
        {
            CompileIndexPrefix(keyReg);
            ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
            var seekOp = qplan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
            b.AddOp4Int(seekOp, indexCursor, exitLabel, keyReg, keyCols);
        }
        else if (prefixKeyCols > 0)
        {
            CompileIndexPrefix(keyReg);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, exitLabel, keyReg, prefixKeyCols);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
        }

        int stopReg = -1;
        int stopCols = 0;
        int stopMode = 0;

        if (qplan.Type == QueryPlan.PlanType.IndexEquality ||
            qplan.Type == QueryPlan.PlanType.IndexIsNull)
        {
            stopReg = keyReg;
            stopCols = keyCols;
            stopMode = 1;
        }
        else if (qplan.UpperBound != null)
        {
            int upperReg = ctx.AllocTemp(keyCols);
            CompileIndexPrefix(upperReg);
            ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, upperReg + prefixKeyCols, ctx);
            stopReg = upperReg;
            stopCols = keyCols;
            stopMode = qplan.UpperOp == "<=" ? 1 : 2;
        }
        else if (prefixKeyCols > 0)
        {
            int prefixStopReg = ctx.AllocTemp(prefixKeyCols);
            CompileIndexPrefix(prefixStopReg);
            stopReg = prefixStopReg;
            stopCols = prefixKeyCols;
            stopMode = 1;
        }

        b.AddOp4(Opcode.IndexCountRange, indexCursor, countReg, 0,
            new P4Union { Ai = new[] { stopReg, stopCols, stopMode } },
            P4Type.IntArray);

        b.ResolveLabel(exitLabel);
        b.AddOp2(Opcode.ResultRow, countReg, 1);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        b.SetColName(0, 0, resultExprs[0].Alias ?? "COUNT(*)");
        return true;
    }

    private static bool TryCompileSimpleTableAggregates(
        Select sel,
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap)
    {
        if (resultExprs.Count == 0 ||
            sel.Distinct ||
            sel.Where != null ||
            sel.GroupBy is { Count: > 0 } ||
            sel.Having != null ||
            sel.OrderBy is { Count: > 0 } ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            cursorMap.Count != 1 ||
            ctx.Tables.Count != 1)
        {
            return false;
        }

        var table = ctx.Tables[0].Table;
        if (table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        var funcs = new TableAggFuncSpec[resultExprs.Count];
        var columnSlots = new Dictionary<int, int>();
        var columnIndexes = new List<int>();
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Function ||
                expr.Over != null ||
                expr.Filter != null ||
                expr.Distinct ||
                AggregateCollationSuffix(expr, ctx) != null)
            {
                return false;
            }

            string fn = expr.Name ?? "";
            var kind = fn.ToLowerInvariant() switch
            {
                "count" => SatsaviAggFastKind.Count,
                "sum" => SatsaviAggFastKind.Sum,
                "total" => SatsaviAggFastKind.Total,
                "avg" => SatsaviAggFastKind.Avg,
                "min" => SatsaviAggFastKind.Min,
                "max" => SatsaviAggFastKind.Max,
                _ => SatsaviAggFastKind.None
            };

            if (kind == SatsaviAggFastKind.None)
                return false;

            int argCount;
            int columnIndex;
            if (kind == SatsaviAggFastKind.Count &&
                expr.Args?.Count == 1 &&
                expr.Args[0].Kind == ExprKind.Star)
            {
                argCount = 0;
                columnIndex = -1;
            }
            else
            {
                if (expr.Args?.Count != 1 || expr.Args[0].Kind != ExprKind.Column)
                    return false;

                var colExpr = expr.Args[0];
                if (!string.IsNullOrEmpty(colExpr.TableName) &&
                    !string.Equals(colExpr.TableName, ctx.Tables[0].Alias, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(colExpr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                columnIndex = -1;
                foreach (var col in table.Columns)
                {
                    if (string.Equals(col.Name, colExpr.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        if (ExprCompiler.HasMissingFieldDefault(col) ||
                            (QueryPlanningHelpers.IsIntegerPrimaryKey(col) && !table.WithoutRowid))
                            return false;
                        columnIndex = col.Index;
                        break;
                    }
                }

                if (columnIndex < 0)
                    return false;

                argCount = 1;
            }

            int argSlot = -1;
            if (argCount > 0)
            {
                if (!columnSlots.TryGetValue(columnIndex, out argSlot))
                {
                    argSlot = columnIndexes.Count;
                    columnSlots[columnIndex] = argSlot;
                    columnIndexes.Add(columnIndex);
                }
            }

            funcs[i] = new TableAggFuncSpec
            {
                FastKind = kind,
                ArgCount = argCount,
                ColumnIndex = columnIndex,
                ArgSlot = argSlot,
                ResultColumnIndex = i
            };
        }

        int resultBase = ctx.AllocTemp(resultExprs.Count);
        b.AddOp4(Opcode.TableAgg, cursorMap[0].cursor, resultBase, resultExprs.Count,
            new P4Union { P = new TableAggSpec { Functions = funcs, ColumnIndexes = columnIndexes.ToArray() } }, P4Type.TableAggSpec);
        b.AddOp2(Opcode.ResultRow, resultBase, resultExprs.Count);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(resultExprs.Count);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
    }

    private readonly record struct IndexedOrProbe(IndexInfo Index, Expr Value);

    private static bool TryCompileIndexedOrRowidUnion(
        Select sel,
        List<ResultColumn> resultExprs,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        int limitReg,
        int offsetReg,
        int limitZeroLabel)
    {
        if (sel.Distinct ||
            sel.GroupBy is { Count: > 0 } ||
            sel.Having != null ||
            sel.OrderBy is { Count: > 0 } ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            sel.Where == null ||
            offsetReg >= 0 ||
            resultExprs.Count != 1)
        {
            return false;
        }

        var (_, table, _) = ctx.Tables[0];
        if (table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        var projection = resultExprs[0].Expression;
        if (!IsRowidProjection(projection, table))
            return false;

        var leaves = new List<Expr>();
        CollectOrLeaves(sel.Where, leaves);
        if (leaves.Count < 2 || leaves.Count > 8)
            return false;

        var probes = new List<IndexedOrProbe>(leaves.Count);
        foreach (var leaf in leaves)
        {
            if (!TryGetIndexedOrEqualityProbe(leaf, table, schema, ctx, out var probe))
                return false;
            probes.Add(probe);
        }

        int seenSetReg = ctx.AllocTemp();
        int keyReg = ctx.AllocTemp();
        int rowidReg = ctx.AllocTemp();
        int doneLabel = b.MakeLabel();

        foreach (var probe in probes)
        {
            int idxCursor = cursorCount++;
            b.AllocCursor(idxCursor + 1);
            b.AddOp4Str(Opcode.OpenIndex, idxCursor, 0, 0, probe.Index.Name);
            ExprCompiler.Compile(probe.Value, keyReg, ctx);

            int nextProbe = b.MakeLabel();
            b.AddOp4Int(Opcode.SeekGE, idxCursor, nextProbe, keyReg, 1);

            int loopTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGT, idxCursor, nextProbe, keyReg, 1);
            b.AddOp2(Opcode.IdxRowid, idxCursor, rowidReg);

            int duplicateLabel = b.MakeLabel();
            b.AddOp3(Opcode.IntSetTest, seenSetReg, duplicateLabel, rowidReg);
            b.AddOp2(Opcode.ResultRow, rowidReg, 1);
            if (limitReg >= 0)
                b.AddOp2(Opcode.DecrJumpZero, limitReg, doneLabel);
            b.ResolveLabel(duplicateLabel);

            b.AddOp2(Opcode.Next, idxCursor, loopTop);
            b.ResolveLabel(nextProbe);
        }

        b.ResolveLabel(doneLabel);
        if (limitReg >= 0 && limitZeroLabel != -1)
            b.ResolveLabel(limitZeroLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        b.SetColName(0, 0, resultExprs[0].Alias ?? ExprToName(projection) ?? "id");
        return true;
    }

    private static bool TryGetIndexedOrEqualityProbe(
        Expr leaf,
        TableInfo table,
        DatabaseSchema schema,
        CompileContext ctx,
        out IndexedOrProbe probe)
    {
        probe = default;
        if (leaf.Kind != ExprKind.Binary ||
            !string.Equals(leaf.Name, "=", StringComparison.OrdinalIgnoreCase) ||
            leaf.Args == null ||
            leaf.Args.Count != 2)
        {
            return false;
        }

        Expr? columnExpr = null;
        Expr? valueExpr = null;
        if (leaf.Args[0].Kind == ExprKind.Column && IsLiteralOrParam(leaf.Args[1]))
        {
            columnExpr = leaf.Args[0];
            valueExpr = leaf.Args[1];
        }
        else if (leaf.Args[1].Kind == ExprKind.Column && IsLiteralOrParam(leaf.Args[0]))
        {
            columnExpr = leaf.Args[1];
            valueExpr = leaf.Args[0];
        }
        else
        {
            return false;
        }

        var (cursor, _, colInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (colInfo == null || ctx.Tables.Count != 1 || cursor != ctx.Tables[0].Cursor)
            return false;
        if (IsIntegerPrimaryKey(colInfo))
            return false;

        foreach (var idx in schema.IndexesForTable(table))
        {
            if (idx.HasCollatedKeyColumns) continue;
            if (idx.Columns.Count == 0 || idx.WhereExpr != null)
                continue;
            if (idx.ColumnExprs.Count > 0 && idx.ColumnExprs[0] != null)
                continue;
            if (string.Equals(idx.Columns[0], colInfo.Name, StringComparison.OrdinalIgnoreCase))
            {
                probe = new IndexedOrProbe(idx, valueExpr);
                return true;
            }
        }

        return false;
    }

    private static bool IsRowidProjection(Expr? expr, TableInfo table)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Rowid)
            return true;
        if (expr.Kind != ExprKind.Column || expr.Name == null)
            return false;
        if (string.Equals(expr.Name, "rowid", StringComparison.OrdinalIgnoreCase))
            return true;
        var col = table.FindColumn(expr.Name);
        return col != null && IsIntegerPrimaryKey(col);
    }

    private sealed class CaseBucket
    {
        public string Label = "";
        public int CountReg;
    }

    private static bool TryCompileThreeBucketCaseCount(
        Select sel,
        List<ResultColumn> resultExprs,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        if (sel.Distinct ||
            sel.Where != null ||
            sel.Having != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            cursorMap.Count != 1 ||
            ctx.Tables.Count != 1 ||
            resultExprs.Count != 2 ||
            sel.GroupBy is not { Count: 1 } ||
            sel.OrderBy is not { Count: 1 } ||
            sel.OrderBy[0].Desc)
            return false;

        int caseIndex = -1;
        int countIndex = -1;
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (TryGetThreeBucketCase(expr, ctx.Tables[0].Table, out _, out _, out _, out _, out _, out _))
            {
                if (caseIndex >= 0)
                    return false;
                caseIndex = i;
                continue;
            }

            if (IsCountStar(expr))
            {
                if (countIndex >= 0)
                    return false;
                countIndex = i;
                continue;
            }

            return false;
        }

        if (caseIndex < 0 || countIndex < 0)
            return false;

        var caseExpr = resultExprs[caseIndex].Expression;
        if (!TryGetThreeBucketCase(caseExpr, ctx.Tables[0].Table,
                out int columnIndex, out long firstCut, out long secondCut,
                out string firstLabel, out string secondLabel, out string elseLabel))
            return false;

        string caseSql = StatementSerializer.ExprToSql(caseExpr);
        if (!string.Equals(StatementSerializer.ExprToSql(sel.GroupBy[0]), caseSql, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(StatementSerializer.ExprToSql(sel.OrderBy[0].Expr), caseSql, StringComparison.OrdinalIgnoreCase))
            return false;

        var table = ctx.Tables[0].Table;
        IndexInfo? countIndexInfo = null;
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.HasCollatedKeyColumns) continue;
            if (index.WhereExpr == null &&
                index.Columns.Count == 1 &&
                (index.ColumnExprs.Count == 0 || index.ColumnExprs[0] == null) &&
                (index.Descending.Count == 0 || !index.Descending[0]) &&
                string.Equals(index.Columns[0], table.Columns[columnIndex].Name, StringComparison.OrdinalIgnoreCase))
            {
                countIndexInfo = index;
                break;
            }
        }

        if (countIndexInfo != null)
            return CompileThreeBucketCaseCountUsingIndex(
                resultExprs, b, ctx, ref cursorCount, countIndexInfo,
                firstCut, secondCut, firstLabel, secondLabel, elseLabel,
                caseIndex, countIndex);

        int cursor = cursorMap[0].cursor;
        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cursor, endLabel);

        int valueReg = ctx.AllocTemp();
        int firstCountReg = ctx.AllocTemp();
        int secondCountReg = ctx.AllocTemp();
        int elseCountReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, firstCountReg);
        b.AddOp2(Opcode.Integer, 0, secondCountReg);
        b.AddOp2(Opcode.Integer, 0, elseCountReg);

        int loopTop = b.Vdbe.NOp;
        int firstBucketLabel = b.MakeLabel();
        int secondBucketLabel = b.MakeLabel();
        int advanceLabel = b.MakeLabel();

        b.AddOp3(Opcode.Column, cursor, columnIndex, valueReg);
        b.AddOp3(Opcode.LtInt, valueReg, firstBucketLabel, checked((int)firstCut));
        b.AddOp3(Opcode.LtInt, valueReg, secondBucketLabel, checked((int)secondCut));
        b.AddOp2(Opcode.AddImm, elseCountReg, 1);
        b.AddOp2(Opcode.Goto, 0, advanceLabel);
        b.ResolveLabel(firstBucketLabel);
        b.AddOp2(Opcode.AddImm, firstCountReg, 1);
        b.AddOp2(Opcode.Goto, 0, advanceLabel);
        b.ResolveLabel(secondBucketLabel);
        b.AddOp2(Opcode.AddImm, secondCountReg, 1);
        b.ResolveLabel(advanceLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);

        b.ResolveLabel(endLabel);
        int resultBase = ctx.AllocTemp(2);
        var buckets = new[]
        {
            new CaseBucket { Label = firstLabel, CountReg = firstCountReg },
            new CaseBucket { Label = secondLabel, CountReg = secondCountReg },
            new CaseBucket { Label = elseLabel, CountReg = elseCountReg }
        };
        Array.Sort(buckets, (left, right) => string.CompareOrdinal(left.Label, right.Label));

        for (int i = 0; i < buckets.Length; i++)
        {
            int skipBucket = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, buckets[i].CountReg, skipBucket);
            b.AddOp4Str(Opcode.String8, 0, resultBase + caseIndex, 0, buckets[i].Label);
            b.AddOp2(Opcode.SCopy, buckets[i].CountReg, resultBase + countIndex);
            b.AddOp2(Opcode.ResultRow, resultBase, 2);
            b.ResolveLabel(skipBucket);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(2);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
    }

    private static bool CompileThreeBucketCaseCountUsingIndex(
        List<ResultColumn> resultExprs,
        VdbeBuilder b,
        CompileContext ctx,
        ref int cursorCount,
        IndexInfo index,
        long firstCut,
        long secondCut,
        string firstLabel,
        string secondLabel,
        string elseLabel,
        int caseIndex,
        int countIndex)
    {
        int indexCursor = cursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, index.Name);

        int firstCutReg = ctx.AllocTemp();
        int secondCutReg = ctx.AllocTemp();
        int firstCountReg = ctx.AllocTemp();
        int secondCountReg = ctx.AllocTemp();
        int elseCountReg = ctx.AllocTemp();
        b.AddOp4(Opcode.Int64, 0, firstCutReg, 0, new P4Union { I64 = firstCut }, P4Type.Int64);
        b.AddOp4(Opcode.Int64, 0, secondCutReg, 0, new P4Union { I64 = secondCut }, P4Type.Int64);

        int emptyLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, indexCursor, emptyLabel);
        b.AddOp4(Opcode.IndexCountRange, indexCursor, firstCountReg, 0,
            new P4Union { Ai = new[] { firstCutReg, 1, 2 } },
            P4Type.IntArray);

        b.AddOp4Int(Opcode.SeekGE, indexCursor, emptyLabel, firstCutReg, 1);
        b.AddOp4(Opcode.IndexCountRange, indexCursor, secondCountReg, 0,
            new P4Union { Ai = new[] { secondCutReg, 1, 2 } },
            P4Type.IntArray);

        b.AddOp4Int(Opcode.SeekGE, indexCursor, emptyLabel, secondCutReg, 1);
        b.AddOp4(Opcode.IndexCountRange, indexCursor, elseCountReg, 0,
            new P4Union { Ai = new[] { -1, 0, 0 } },
            P4Type.IntArray);
        b.ResolveLabel(emptyLabel);

        int resultBase = ctx.AllocTemp(2);
        var buckets = new[]
        {
            new CaseBucket { Label = firstLabel, CountReg = firstCountReg },
            new CaseBucket { Label = secondLabel, CountReg = secondCountReg },
            new CaseBucket { Label = elseLabel, CountReg = elseCountReg }
        };
        Array.Sort(buckets, (left, right) => string.CompareOrdinal(left.Label, right.Label));

        for (int i = 0; i < buckets.Length; i++)
        {
            int skipBucket = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, buckets[i].CountReg, skipBucket);
            b.AddOp4Str(Opcode.String8, 0, resultBase + caseIndex, 0, buckets[i].Label);
            b.AddOp2(Opcode.SCopy, buckets[i].CountReg, resultBase + countIndex);
            b.AddOp2(Opcode.ResultRow, resultBase, 2);
            b.ResolveLabel(skipBucket);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(2);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
    }

    private static bool IsCountStar(Expr? expr)
        => expr is
        {
            Kind: ExprKind.Function,
            Args.Count: 1
        } &&
           string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase) &&
           expr.Args![0].Kind == ExprKind.Star &&
           expr.Filter == null &&
           !expr.Distinct;

    private static bool TryGetThreeBucketCase(
        Expr? expr,
        TableInfo table,
        out int columnIndex,
        out long firstCut,
        out long secondCut,
        out string firstLabel,
        out string secondLabel,
        out string elseLabel)
    {
        columnIndex = -1;
        firstCut = 0;
        secondCut = 0;
        firstLabel = "";
        secondLabel = "";
        elseLabel = "";

        if (expr is not { Kind: ExprKind.Case, LeftExpr: null, Args.Count: 5 })
            return false;

        if (!TryGetColumnLessThanInt(expr.Args![0], table, out string? columnName, out firstCut) ||
            expr.Args[1].Kind != ExprKind.Lit_String ||
            !TryGetColumnLessThanInt(expr.Args[2], table, out string? secondColumnName, out secondCut) ||
            expr.Args[3].Kind != ExprKind.Lit_String ||
            expr.Args[4].Kind != ExprKind.Lit_String ||
            !string.Equals(columnName, secondColumnName, StringComparison.OrdinalIgnoreCase) ||
            firstCut >= secondCut)
            return false;

        columnIndex = table.ColumnIndex(columnName);
        if (columnIndex < 0)
            return false;

        string? typeName = table.Columns[columnIndex].TypeName;
        if (typeName == null || typeName.IndexOf("INT", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        firstLabel = expr.Args[1].StrVal ?? "";
        secondLabel = expr.Args[3].StrVal ?? "";
        elseLabel = expr.Args[4].StrVal ?? "";
        return true;
    }

    private static bool TryGetColumnLessThanInt(
        Expr expr,
        TableInfo table,
        out string columnName,
        out long value)
    {
        columnName = "";
        value = 0;
        if (expr.Kind != ExprKind.Binary ||
            !string.Equals(expr.Name, "<", StringComparison.OrdinalIgnoreCase) ||
            expr.Args is not { Count: 2 })
            return false;

        var left = expr.Args[0];
        var right = expr.Args[1];
        if (left.Kind != ExprKind.Column ||
            left.Name == null ||
            right.Kind != ExprKind.Lit_Int)
            return false;

        if (left.TableName != null &&
            !string.Equals(left.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
            return false;

        columnName = left.Name;
        value = right.IntVal;
        return value >= int.MinValue && value <= int.MaxValue;
    }
}
