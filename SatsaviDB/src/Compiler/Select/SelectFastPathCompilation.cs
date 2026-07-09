using System;
using System.Collections.Generic;
using SatsaviDB.Functions;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static bool TryCompileLegacyFastPath(
        Select sel,
        LegacyResultShape resultShape,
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
            foreach (var index in schema.IndexesForTable(table.Name))
            {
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
                expr.Distinct)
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
        if (limitReg >= 0 && limitZeroLabel >= 0)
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

        foreach (var idx in schema.IndexesForTable(table.Name))
        {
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
}
