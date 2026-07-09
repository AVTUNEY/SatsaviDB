using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Functions;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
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
        {
            return false;
        }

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

    private static bool TryCompileStreamingOrderedRunningWindow(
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
            sel.GroupBy is { Count: > 0 } ||
            sel.Having != null ||
            sel.OrderBy is { Count: > 0 } ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            cursorMap.Count != 1 ||
            ctx.Tables.Count != 1)
            return false;

        var table = ctx.Tables[0].Table;
        if (table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        Expr? windowExpr = null;
        string windowFn = "";
        Expr? windowArg = null;
        int windowResultIndex = -1;
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (!HasWindowFunc(expr))
                continue;
            if (!TryGetStreamingRunningWindow(expr, out var fn, out var arg))
                return false;
            if (windowExpr != null)
                return false;
            windowExpr = expr;
            windowFn = fn;
            windowArg = arg;
            windowResultIndex = i;
        }

        if (windowExpr == null || windowResultIndex < 0)
            return false;

        var orderBy = windowExpr.Over!.OrderBy!;
        var orderExpr = orderBy[0].Expr;
        bool usesRowidOrder = IsRowidOrderedExpr(orderExpr, ctx, table);
        IndexInfo? orderIndex = null;
        bool reverseIndexScan = false;
        if (!usesRowidOrder)
        {
            foreach (var index in schema.IndexesForTable(table.Name))
            {
                if (index.WhereExpr != null)
                    continue;
                if (TryUseIndexForSingleColumnOrder(index, orderBy, withTies: false, distinct: false, out reverseIndexScan))
                {
                    orderIndex = index;
                    break;
                }
            }
        }

        if (!usesRowidOrder && orderIndex == null)
            return false;

        for (int i = 0; i < resultExprs.Count; i++)
        {
            if (i == windowResultIndex)
                continue;
            var expr = resultExprs[i].Expression;
            if (expr == null || HasWindowFunc(expr))
                return false;
            if (expr.Kind != ExprKind.Column && expr.Kind != ExprKind.Rowid)
                return false;
        }

        if (windowArg != null && windowArg.Kind != ExprKind.Column && windowArg.Kind != ExprKind.Rowid)
            return false;

        int cursor = cursorMap[0].cursor;
        int scanCursor = cursor;
        bool indexOnlyWindowResult = false;
        if (orderIndex != null)
        {
            indexOnlyWindowResult = CanUseCoveredIndexWindowResult(orderIndex, table, resultExprs, windowResultIndex, ctx);
            scanCursor = cursorCount++;
            b.AllocCursor(scanCursor + 1);
            b.AddOp4Str(Opcode.OpenIndex, scanCursor, 0, 0, orderIndex.Name);
        }

        int resultBase = ctx.AllocTemp(resultExprs.Count);
        int runningReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, runningReg);

        int limitReg = -1;
        int limitZeroLabel = -1;
        if (sel.Limit != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            limitZeroLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, limitReg, limitZeroLabel);
        }

        int endLabel = b.MakeLabel();
        b.AddOp2(orderIndex != null && reverseIndexScan ? Opcode.Last : Opcode.Rewind, scanCursor, endLabel);
        int loopTop = b.Vdbe.NOp;

        int skipLabel = -1;
        int rowidReg = -1;
        int EnsureScanRowid()
        {
            if (rowidReg < 0)
            {
                rowidReg = ctx.AllocTemp();
                if (orderIndex != null)
                    b.AddOp2(Opcode.IdxRowid, scanCursor, rowidReg);
                else
                    b.AddOp2(Opcode.Rowid, scanCursor, rowidReg);
            }

            return rowidReg;
        }

        if (orderIndex != null)
        {
            if (!indexOnlyWindowResult)
            {
                skipLabel = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursor, skipLabel, EnsureScanRowid());
            }
        }

        if (windowFn == "ROW_NUMBER")
        {
            b.AddOp2(Opcode.AddImm, runningReg, 1);
        }
        else if (windowFn == "COUNT")
        {
            if (windowArg == null)
            {
                b.AddOp2(Opcode.AddImm, runningReg, 1);
            }
            else
            {
                int argReg = ctx.AllocTemp();
                ExprCompiler.Compile(windowArg, argReg, ctx);
                int skipNull = b.MakeLabel();
                b.AddOp2(Opcode.IsNull, argReg, skipNull);
                b.AddOp2(Opcode.AddImm, runningReg, 1);
                b.ResolveLabel(skipNull);
            }
        }
        else
        {
            int argReg = ctx.AllocTemp();
            ExprCompiler.Compile(windowArg!, argReg, ctx);
            int skipNull = b.MakeLabel();
            b.AddOp2(Opcode.IsNull, argReg, skipNull);
            b.AddOp3(Opcode.Add, runningReg, argReg, runningReg);
            b.ResolveLabel(skipNull);
        }

        for (int i = 0; i < resultExprs.Count; i++)
        {
            if (i == windowResultIndex)
            {
                b.AddOp2(Opcode.SCopy, runningReg, resultBase + i);
            }
            else if (orderIndex != null && indexOnlyWindowResult)
            {
                EmitCoveredIndexWindowColumn(orderIndex, table, resultExprs[i].Expression!, scanCursor, EnsureScanRowid(), resultBase + i, ctx, b);
            }
            else
            {
                ExprCompiler.Compile(resultExprs[i].Expression!, resultBase + i, ctx);
            }
        }

        b.AddOp2(Opcode.ResultRow, resultBase, resultExprs.Count);
        if (limitReg >= 0)
            b.AddOp2(Opcode.DecrJumpZero, limitReg, endLabel);
        if (skipLabel >= 0)
            b.ResolveLabel(skipLabel);
        b.AddOp2(orderIndex != null && reverseIndexScan ? Opcode.Prev : Opcode.Next, scanCursor, loopTop);
        b.ResolveLabel(endLabel);
        if (limitZeroLabel >= 0)
            b.ResolveLabel(limitZeroLabel);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(resultExprs.Count);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
    }

    private static bool TryCompileStreamingPartitionedRowNumberWindow(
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
            sel.GroupBy is { Count: > 0 } ||
            sel.Having != null ||
            sel.OrderBy is { Count: > 0 } ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            cursorMap.Count != 1 ||
            ctx.Tables.Count != 1)
            return false;

        var table = ctx.Tables[0].Table;
        if (table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        Expr? windowExpr = null;
        int windowResultIndex = -1;
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (!HasWindowFunc(expr))
                continue;
            if (!TryGetStreamingPartitionedRowNumber(expr))
                return false;
            if (windowExpr != null)
                return false;
            windowExpr = expr;
            windowResultIndex = i;
        }

        if (windowExpr == null || windowResultIndex < 0)
            return false;

        var partitionBy = windowExpr.Over!.PartitionBy!;
        var orderBy = windowExpr.Over!.OrderBy!;
        IndexInfo? orderIndex = null;
        foreach (var index in schema.IndexesForTable(table.Name))
        {
            if (index.WhereExpr != null)
                continue;
            if (TryUseIndexForPartitionedWindowOrder(index, partitionBy, orderBy))
            {
                orderIndex = index;
                break;
            }
        }

        if (orderIndex == null ||
            !CanUseCoveredIndexWindowResult(orderIndex, table, resultExprs, windowResultIndex, ctx))
            return false;

        for (int i = 0; i < resultExprs.Count; i++)
        {
            if (i == windowResultIndex)
                continue;
            var expr = resultExprs[i].Expression;
            if (expr == null || HasWindowFunc(expr))
                return false;
            if (expr.Kind != ExprKind.Column && expr.Kind != ExprKind.Rowid)
                return false;
        }

        int indexCursor = cursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, orderIndex.Name);

        int resultBase = ctx.AllocTemp(resultExprs.Count);
        int rowNumberReg = ctx.AllocTemp();
        int isFirstRowReg = ctx.AllocTemp();
        int curPartBase = ctx.AllocTemp(partitionBy.Count);
        int prevPartBase = ctx.AllocTemp(partitionBy.Count);
        int rowidReg = ctx.AllocTemp();

        b.AddOp2(Opcode.Integer, 0, rowNumberReg);
        b.AddOp2(Opcode.Integer, 1, isFirstRowReg);
        for (int k = 0; k < partitionBy.Count; k++)
            b.AddOp2(Opcode.Null, 0, prevPartBase + k);

        int limitReg = -1;
        int limitZeroLabel = -1;
        if (sel.Limit != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            limitZeroLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, limitReg, limitZeroLabel);
        }

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        int loopTop = b.Vdbe.NOp;

        for (int k = 0; k < partitionBy.Count; k++)
            b.AddOp3(Opcode.Column, indexCursor, k, curPartBase + k);

        int firstRowLabel = b.MakeLabel();
        int partitionChangedLabel = b.MakeLabel();
        int partitionReadyLabel = b.MakeLabel();

        b.AddOp2(Opcode.If, isFirstRowReg, firstRowLabel);
        for (int k = 0; k < partitionBy.Count; k++)
            b.AddOp3(Opcode.Ne, prevPartBase + k, partitionChangedLabel, curPartBase + k);
        b.AddOp2(Opcode.Goto, 0, partitionReadyLabel);

        b.ResolveLabel(firstRowLabel);
        b.AddOp2(Opcode.Integer, 0, isFirstRowReg);
        for (int k = 0; k < partitionBy.Count; k++)
            b.AddOp2(Opcode.SCopy, curPartBase + k, prevPartBase + k);
        b.AddOp2(Opcode.Goto, 0, partitionReadyLabel);

        b.ResolveLabel(partitionChangedLabel);
        b.AddOp2(Opcode.Integer, 0, rowNumberReg);
        for (int k = 0; k < partitionBy.Count; k++)
            b.AddOp2(Opcode.SCopy, curPartBase + k, prevPartBase + k);

        b.ResolveLabel(partitionReadyLabel);
        b.AddOp2(Opcode.AddImm, rowNumberReg, 1);
        b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);

        for (int i = 0; i < resultExprs.Count; i++)
        {
            if (i == windowResultIndex)
                b.AddOp2(Opcode.SCopy, rowNumberReg, resultBase + i);
            else
                EmitCoveredIndexWindowColumn(orderIndex, table, resultExprs[i].Expression!, indexCursor, rowidReg, resultBase + i, ctx, b);
        }

        b.AddOp2(Opcode.ResultRow, resultBase, resultExprs.Count);
        if (limitReg >= 0)
            b.AddOp2(Opcode.DecrJumpZero, limitReg, endLabel);
        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        if (limitZeroLabel >= 0)
            b.ResolveLabel(limitZeroLabel);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(resultExprs.Count);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
    }

    private static bool TryGetRankWindow(Expr? expr, string functionName, out List<OrderByItem>? orderBy)
    {
        orderBy = null;
        if (expr == null ||
            expr.Kind != ExprKind.Function ||
            expr.Over == null ||
            expr.Filter != null ||
            expr.Distinct ||
            !string.Equals(expr.Name, functionName, StringComparison.OrdinalIgnoreCase) ||
            expr.Args is { Count: > 0 })
            return false;

        var spec = expr.Over;
        if (spec.PartitionBy is { Count: > 0 } ||
            spec.OrderBy is not { Count: 1 } ||
            spec.FrameStartOffset != null ||
            spec.FrameEndOffset != null)
            return false;

        orderBy = spec.OrderBy;
        return true;
    }

    private static bool SameSingleOrderBy(List<OrderByItem>? left, List<OrderByItem>? right)
    {
        if (left is not { Count: 1 } || right is not { Count: 1 })
            return false;
        return left[0].Desc == right[0].Desc &&
               string.Equals(StatementSerializer.ExprToSql(left[0].Expr),
                   StatementSerializer.ExprToSql(right[0].Expr),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryCompileStreamingRankDenseRankWindow(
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
            sel.GroupBy is { Count: > 0 } ||
            sel.Having != null ||
            sel.OrderBy is { Count: > 0 } ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            cursorMap.Count != 1 ||
            ctx.Tables.Count != 1 ||
            resultExprs.Count != 3)
            return false;

        var table = ctx.Tables[0].Table;
        if (table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        int idIndex = -1;
        int rankIndex = -1;
        int denseRankIndex = -1;
        List<OrderByItem>? orderBy = null;

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (IsRowidProjection(expr, table))
            {
                if (idIndex >= 0)
                    return false;
                idIndex = i;
                continue;
            }

            if (TryGetRankWindow(expr, "RANK", out var rankOrderBy))
            {
                if (rankIndex >= 0)
                    return false;
                rankIndex = i;
                orderBy ??= rankOrderBy;
                if (!SameSingleOrderBy(orderBy, rankOrderBy))
                    return false;
                continue;
            }

            if (TryGetRankWindow(expr, "DENSE_RANK", out var denseOrderBy))
            {
                if (denseRankIndex >= 0)
                    return false;
                denseRankIndex = i;
                orderBy ??= denseOrderBy;
                if (!SameSingleOrderBy(orderBy, denseOrderBy))
                    return false;
                continue;
            }

            return false;
        }

        if (idIndex < 0 || rankIndex < 0 || denseRankIndex < 0 || orderBy is not { Count: 1 })
            return false;

        IndexInfo? orderIndex = null;
        bool reverseIndexScan = false;
        foreach (var index in schema.IndexesForTable(table.Name))
        {
            if (index.WhereExpr != null)
                continue;
            if (TryUseIndexForSingleColumnOrder(index, orderBy, withTies: false, distinct: false, out reverseIndexScan))
            {
                orderIndex = index;
                break;
            }
        }

        if (orderIndex == null)
            return false;

        int indexCursor = cursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, orderIndex.Name);

        int limitReg = -1;
        int limitZeroLabel = -1;
        if (sel.Limit != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            limitZeroLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, limitReg, limitZeroLabel);
        }

        int endLabel = b.MakeLabel();
        b.AddOp2(reverseIndexScan ? Opcode.Last : Opcode.Rewind, indexCursor, endLabel);

        int resultBase = ctx.AllocTemp(3);
        int rowidReg = ctx.AllocTemp();
        int currentKeyReg = ctx.AllocTemp();
        int previousKeyReg = ctx.AllocTemp();
        int rowNumberReg = ctx.AllocTemp();
        int rankReg = ctx.AllocTemp();
        int denseRankReg = ctx.AllocTemp();
        int firstRowReg = ctx.AllocTemp();

        b.AddOp2(Opcode.Null, 0, previousKeyReg);
        b.AddOp2(Opcode.Integer, 0, rowNumberReg);
        b.AddOp2(Opcode.Integer, 0, rankReg);
        b.AddOp2(Opcode.Integer, 0, denseRankReg);
        b.AddOp2(Opcode.Integer, 1, firstRowReg);

        int loopTop = b.Vdbe.NOp;
        b.AddOp2(Opcode.AddImm, rowNumberReg, 1);
        b.AddOp3(Opcode.Column, indexCursor, 0, currentKeyReg);

        int samePeerLabel = b.MakeLabel();
        int afterPeerLabel = b.MakeLabel();
        b.AddOp2(Opcode.If, firstRowReg, afterPeerLabel);
        b.AddOp3(Opcode.Eq, currentKeyReg, samePeerLabel, previousKeyReg);
        b.ResolveLabel(afterPeerLabel);
        b.AddOp2(Opcode.SCopy, rowNumberReg, rankReg);
        b.AddOp2(Opcode.AddImm, denseRankReg, 1);
        b.AddOp2(Opcode.SCopy, currentKeyReg, previousKeyReg);
        b.AddOp2(Opcode.Integer, 0, firstRowReg);
        b.ResolveLabel(samePeerLabel);

        b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
        b.AddOp2(Opcode.SCopy, rowidReg, resultBase + idIndex);
        b.AddOp2(Opcode.SCopy, rankReg, resultBase + rankIndex);
        b.AddOp2(Opcode.SCopy, denseRankReg, resultBase + denseRankIndex);
        b.AddOp2(Opcode.ResultRow, resultBase, 3);

        if (limitReg >= 0)
            b.AddOp2(Opcode.DecrJumpZero, limitReg, endLabel);

        b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        if (limitZeroLabel >= 0)
            b.ResolveLabel(limitZeroLabel);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(3);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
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
        foreach (var index in schema.IndexesForTable(table.Name))
        {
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

    private static bool CanUseCoveredIndexWindowResult(
        IndexInfo index,
        TableInfo table,
        List<ResultColumn> resultExprs,
        int windowResultIndex,
        CompileContext ctx)
    {
        for (int i = 0; i < resultExprs.Count; i++)
        {
            if (i == windowResultIndex)
                continue;

            var expr = resultExprs[i].Expression;
            if (expr == null)
                return false;
            if (expr.Kind == ExprKind.Rowid)
                continue;
            if (expr.Kind != ExprKind.Column || expr.Name == null)
                return false;
            if (!ColumnRefMatchesTable(expr, table, ctx))
                return false;

            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
                continue;

            if (FindIndexColumn(index, expr.Name) < 0)
                return false;
        }

        return true;
    }

    private static void EmitCoveredIndexWindowColumn(
        IndexInfo index,
        TableInfo table,
        Expr expr,
        int indexCursor,
        int rowidReg,
        int targetReg,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (expr.Kind == ExprKind.Rowid)
        {
            b.AddOp2(Opcode.SCopy, rowidReg, targetReg);
            return;
        }

        var colInfo = table.Columns.FirstOrDefault(c =>
            string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
        if (colInfo != null && IsIntegerPrimaryKey(colInfo))
        {
            b.AddOp2(Opcode.SCopy, rowidReg, targetReg);
            return;
        }

        int indexColumn = FindIndexColumn(index, expr.Name ?? "");
        if (indexColumn >= 0)
            b.AddOp3(Opcode.Column, indexCursor, indexColumn, targetReg);
        else
            ExprCompiler.Compile(expr, targetReg, ctx);
    }

    private static bool ColumnRefMatchesTable(Expr expr, TableInfo table, CompileContext ctx)
    {
        if (expr.TableName == null)
            return true;

        foreach (var (alias, ti, _) in ctx.Tables)
        {
            if (!ReferenceEquals(ti, table))
                continue;
            return string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static int FindIndexColumn(IndexInfo index, string columnName)
    {
        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;
            if (string.Equals(index.Columns[k], columnName, StringComparison.OrdinalIgnoreCase))
                return k;
        }

        return -1;
    }

    private static bool TryGetStreamingRunningWindow(Expr? expr, out string fn, out Expr? arg)
    {
        fn = "";
        arg = null;
        if (expr == null ||
            expr.Kind != ExprKind.Function ||
            expr.Over == null ||
            expr.Filter != null ||
            expr.Distinct)
            return false;

        var spec = expr.Over;
        fn = (expr.Name ?? "").ToUpperInvariant();
        if (spec.PartitionBy is { Count: > 0 } ||
            spec.OrderBy == null ||
            spec.OrderBy.Count != 1 ||
            spec.OrderBy[0].Desc)
            return false;
        if (fn != "ROW_NUMBER" && !IsDefaultFrame(spec))
            return false;

        if (fn == "ROW_NUMBER")
        {
            return expr.Args == null || expr.Args.Count == 0;
        }

        if (fn == "COUNT")
        {
            if (expr.Args == null || expr.Args.Count == 0 || expr.Args[0].Kind == ExprKind.Star)
                return true;
            if (expr.Args.Count == 1)
            {
                arg = expr.Args[0];
                return true;
            }
            return false;
        }

        if (fn is "SUM" or "TOTAL" && expr.Args?.Count == 1)
        {
            arg = expr.Args[0];
            return true;
        }

        return false;
    }

    private static bool TryCompileStreamingBoundedRowsSumWindow(
        Select sel,
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        if (sel.Distinct ||
            sel.Where != null ||
            sel.GroupBy is { Count: > 0 } ||
            sel.Having != null ||
            sel.OrderBy is { Count: > 0 } ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            ctx.Tables.Count != 1 ||
            resultExprs.Count != 2)
        {
            return false;
        }

        var (_, table, _) = ctx.Tables[0];
        if (table.RootPage <= 0 || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        int rowidResultIndex = -1;
        int sumResultIndex = -1;
        Expr? sumArg = null;
        int preceding = 0;
        int following = 0;

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (IsRowidProjection(expr, table))
            {
                if (rowidResultIndex >= 0)
                    return false;
                rowidResultIndex = i;
                continue;
            }

            if (TryGetBoundedRowsSumWindow(expr, table, ctx, out var arg, out preceding, out following))
            {
                if (sumResultIndex >= 0)
                    return false;
                sumResultIndex = i;
                sumArg = arg;
                continue;
            }

            return false;
        }

        if (rowidResultIndex < 0 || sumResultIndex < 0 || sumArg?.Kind != ExprKind.Column || sumArg.Name == null)
            return false;

        int amountCol = table.ColumnIndex(sumArg.Name);
        if (amountCol < 0)
            return false;
        string? amountType = table.Columns[amountCol].TypeName;
        if (amountType == null || amountType.IndexOf("INT", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        int currentCursor = cursorCount++;
        b.AllocCursor(currentCursor + 1);
        b.AddOp3(Opcode.OpenRead, currentCursor, rootPage, 0);

        int haltLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, currentCursor, haltLabel);

        int limitReg = -1;
        if (sel.Limit != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            b.AddOp2(Opcode.IfNot, limitReg, haltLabel);
        }

        int stateReg = ctx.AllocTemp(8);
        b.AddOp2(Opcode.Integer, 0, stateReg);
        b.AddOp4(Opcode.MovingSumRowsResult, currentCursor, 2, haltLabel,
            new P4Union
            {
                P = new MovingSumRowsSpec
                {
                    LeadCursor = -1,
                    TrailCursor = -1,
                    AmountColumn = amountCol,
                    Preceding = preceding,
                    Following = following,
                    LimitReg = limitReg,
                    RowidResultIndex = rowidResultIndex,
                    SumResultIndex = sumResultIndex,
                    StateReg = stateReg
                }
            },
            P4Type.MovingSumRowsSpec);
        b.ResolveLabel(haltLabel);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(2);
        for (int i = 0; i < resultExprs.Count; i++)
        {
            string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
            b.SetColName(i, 0, cn);
        }
        return true;
    }

    private static bool TryGetBoundedRowsSumWindow(
        Expr? expr,
        TableInfo table,
        CompileContext ctx,
        out Expr? arg,
        out int preceding,
        out int following)
    {
        arg = null;
        preceding = 0;
        following = 0;

        if (expr == null ||
            expr.Kind != ExprKind.Function ||
            expr.Over == null ||
            expr.Filter != null ||
            expr.Distinct ||
            !string.Equals(expr.Name, "SUM", StringComparison.OrdinalIgnoreCase) ||
            expr.Args is not { Count: 1 })
        {
            return false;
        }

        var spec = expr.Over;
        if (spec.PartitionBy is { Count: > 0 } ||
            spec.OrderBy is not { Count: 1 } ||
            spec.OrderBy[0].Desc ||
            !IsRowidOrderedExpr(spec.OrderBy[0].Expr, ctx, table) ||
            spec.FrameType != WindowFrameType.Rows ||
            spec.FrameStart != WindowFrameBound.Preceding ||
            spec.FrameEnd != WindowFrameBound.Following ||
            spec.FrameStartOffset is not { Kind: ExprKind.Lit_Int } ||
            spec.FrameEndOffset is not { Kind: ExprKind.Lit_Int } ||
            spec.FrameStartOffset.IntVal < 0 ||
            spec.FrameEndOffset.IntVal < 0 ||
            spec.FrameStartOffset.IntVal > int.MaxValue ||
            spec.FrameEndOffset.IntVal > int.MaxValue)
        {
            return false;
        }

        arg = expr.Args[0];
        if (arg.Kind != ExprKind.Column || arg.Name == null)
            return false;
        var (_, _, colInfo) = ctx.ResolveColumnFull(arg.TableName, arg.Name);
        if (colInfo == null || !ReferenceEquals(colInfo, table.FindColumn(arg.Name)))
            return false;

        preceding = (int)spec.FrameStartOffset.IntVal;
        following = (int)spec.FrameEndOffset.IntVal;
        return true;
    }

    private static void EmitAddFrameValue(
        int cursor,
        int column,
        int valueReg,
        int sumReg,
        int countReg,
        VdbeBuilder b)
    {
        int skipValue = b.MakeLabel();
        b.AddOp3(Opcode.FastColumn, cursor, column, valueReg);
        b.AddOp2(Opcode.IsNull, valueReg, skipValue);
        b.AddOp3(Opcode.Add, sumReg, valueReg, sumReg);
        b.AddOp2(Opcode.AddImm, countReg, 1);
        b.ResolveLabel(skipValue);
    }

    private static void EmitSubtractFrameValue(
        int cursor,
        int column,
        int valueReg,
        int sumReg,
        int countReg,
        VdbeBuilder b)
    {
        int skipValue = b.MakeLabel();
        b.AddOp3(Opcode.FastColumn, cursor, column, valueReg);
        b.AddOp2(Opcode.IsNull, valueReg, skipValue);
        b.AddOp3(Opcode.Subtract, sumReg, valueReg, sumReg);
        b.AddOp2(Opcode.AddImm, countReg, -1);
        b.ResolveLabel(skipValue);
    }

    private static bool TryGetStreamingPartitionedRowNumber(Expr? expr)
    {
        if (expr == null ||
            expr.Kind != ExprKind.Function ||
            expr.Over == null ||
            expr.Filter != null ||
            expr.Distinct ||
            !string.Equals(expr.Name, "ROW_NUMBER", StringComparison.OrdinalIgnoreCase) ||
            (expr.Args != null && expr.Args.Count > 0))
            return false;

        var spec = expr.Over;
        if (spec.PartitionBy is not { Count: > 0 } ||
            spec.OrderBy == null ||
            spec.OrderBy.Count == 0)
            return false;

        foreach (var part in spec.PartitionBy)
        {
            if (part.Kind != ExprKind.Column || string.IsNullOrEmpty(part.Name))
                return false;
        }

        foreach (var item in spec.OrderBy)
        {
            if (item.Desc || item.Expr.Kind != ExprKind.Column || string.IsNullOrEmpty(item.Expr.Name))
                return false;
        }

        return true;
    }

    private static bool TryUseIndexForPartitionedWindowOrder(
        IndexInfo index,
        List<Expr> partitionBy,
        List<OrderByItem> orderBy)
    {
        int keyCount = partitionBy.Count + orderBy.Count;
        if (index.Columns.Count < keyCount)
            return false;

        for (int k = 0; k < keyCount; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                return false;
            if (index.Descending.Count > k && index.Descending[k])
                return false;
        }

        for (int k = 0; k < partitionBy.Count; k++)
        {
            var expr = partitionBy[k];
            if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
                return false;
            if (!string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        for (int k = 0; k < orderBy.Count; k++)
        {
            var item = orderBy[k];
            if (item.Desc || item.Expr.Kind != ExprKind.Column || string.IsNullOrEmpty(item.Expr.Name))
                return false;
            int indexCol = partitionBy.Count + k;
            if (!string.Equals(index.Columns[indexCol], item.Expr.Name, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static bool IsRowidOrderedExpr(Expr expr, CompileContext ctx, TableInfo table)
    {
        if (expr.Kind == ExprKind.Rowid)
            return true;
        if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
            return false;

        var (_, _, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
        return colInfo != null && ReferenceEquals(colInfo, table.FindColumn(expr.Name)) && IsIntegerPrimaryKey(colInfo);
    }

    private static bool TryCompileIndexedCountGroupBy(
        Select sel,
        List<ResultColumn> resultExprs,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        if (sel.Distinct ||
            sel.Where != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            sel.GroupBy is not { Count: 1 } ||
            resultExprs.Count is not (2 or 3) ||
            ctx.Tables.Count != 1)
        {
            return false;
        }

        var groupExpr = sel.GroupBy[0];
        if (groupExpr.Kind != ExprKind.Column || groupExpr.Name == null)
            return false;

        int groupResultIndex = -1;
        int countResultIndex = -1;
        int sumResultIndex = -1;
        string? sumColumnName = null;
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind == ExprKind.Column &&
                string.Equals(expr.Name, groupExpr.Name, StringComparison.OrdinalIgnoreCase))
            {
                groupResultIndex = i;
            }
            else if (IsCountStarExpr(expr))
            {
                countResultIndex = i;
            }
            else if (TryGetSimpleSumColumn(expr, out var colName))
            {
                sumResultIndex = i;
                sumColumnName = colName;
            }
        }

        bool countOnly = resultExprs.Count == 2 && groupResultIndex == 0 && countResultIndex == 1;
        bool countAndSum = resultExprs.Count == 3 && groupResultIndex == 0 && countResultIndex == 1 &&
            sumResultIndex == 2 && sumColumnName != null;
        if (!countOnly && !countAndSum)
            return false;

        if (sel.Having != null && !CanEvaluateIndexedGroupHaving(sel.Having, groupExpr, resultExprs))
            return false;

        if (sel.OrderBy is { Count: > 0 })
        {
            if (countAndSum)
                return false;
            if (sel.OrderBy.Count != 1 || !sel.OrderBy[0].Desc || !IsCountStarExpr(sel.OrderBy[0].Expr))
                return false;
        }

        var table = ctx.Tables[0].Table;
        if (table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        IndexInfo? index = null;
        int sumIndexColumn = -1;
        foreach (var candidate in schema.IndexesForTable(table.Name))
        {
            if (candidate.WhereExpr != null ||
                candidate.Columns.Count == 0 ||
                (candidate.ColumnExprs.Count > 0 && candidate.ColumnExprs[0] != null))
            {
                continue;
            }

            if (string.Equals(candidate.Columns[0], groupExpr.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (countAndSum)
                {
                    sumIndexColumn = -1;
                    for (int i = 1; i < candidate.Columns.Count; i++)
                    {
                        if (candidate.ColumnExprs.Count > i && candidate.ColumnExprs[i] != null)
                            continue;
                        if (string.Equals(candidate.Columns[i], sumColumnName, StringComparison.OrdinalIgnoreCase))
                        {
                            sumIndexColumn = i;
                            break;
                        }
                    }

                    if (sumIndexColumn < 0)
                        continue;
                }

                index = candidate;
                break;
            }
        }

        if (index == null)
            return false;

        int sorterCursor = cursorCount++;
        b.AllocCursor(sorterCursor + 1);
        b.AddOp4(Opcode.SorterOpen, sorterCursor, 1, 0,
            new P4Union { Ai = new[] { sel.OrderBy?[0].Desc == true ? 1 : 0 } }, P4Type.IntArray);

        int indexCursor = cursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, index.Name);

        int tempBase = ctx.AllocTemp(countAndSum ? 4 : 3);
        if (countAndSum)
            b.AddOp4Int(Opcode.GroupIndexCountSum, indexCursor, sorterCursor, tempBase, sumIndexColumn);
        else
            b.AddOp3(Opcode.GroupIndexCount, indexCursor, sorterCursor, tempBase);
        b.AddOp1(Opcode.SorterSort, sorterCursor);

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, sorterCursor, endLabel);
        int loopTop = b.Vdbe.NOp;

        int resultColumnCount = countAndSum ? 3 : 2;
        int resultBase = ctx.AllocTemp(resultColumnCount);
        var havingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var havingExprMap = new Dictionary<Expr, int>();
        for (int i = 0; i < resultColumnCount; i++)
        {
            AddHavingResultMapping(havingMap, havingExprMap, resultExprs[i].Expression, resultBase + i);
            if (!string.IsNullOrEmpty(resultExprs[i].Alias))
                havingMap[resultExprs[i].Alias!] = resultBase + i;
        }
        if (groupExpr.Name != null)
            havingMap[groupExpr.Name] = resultBase + groupResultIndex;

        b.AddOp3(Opcode.SorterData, sorterCursor, resultBase, resultColumnCount);
        EmitHavingAndResult(sel, resultBase, resultColumnCount, endLabel, ctx, b, havingMap,
            -1, 0, -1, null, -1, -1, havingExprMap);
        b.AddOp2(Opcode.SorterNext, sorterCursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(resultColumnCount);
        for (int i = 0; i < resultColumnCount; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"column{i}");
        return true;
    }

    private static bool CanEvaluateIndexedGroupHaving(
        Expr expr,
        Expr groupExpr,
        List<ResultColumn> resultExprs)
    {
        switch (expr.Kind)
        {
            case ExprKind.Lit_Null:
            case ExprKind.Lit_Int:
            case ExprKind.Lit_Float:
            case ExprKind.Lit_String:
            case ExprKind.Lit_Blob:
                return true;

            case ExprKind.Column:
                if (expr.Name == null)
                    return false;
                if (groupExpr.Kind == ExprKind.Column &&
                    string.Equals(groupExpr.Name, expr.Name, StringComparison.OrdinalIgnoreCase))
                    return true;
                return resultExprs.Any(rc => rc.Expression?.Kind == ExprKind.Column &&
                                             string.Equals(rc.Expression.Name, expr.Name, StringComparison.OrdinalIgnoreCase));

            case ExprKind.Function:
                if (!IsCountStarExpr(expr) && !TryGetSimpleSumColumn(expr, out _))
                    return false;
                return resultExprs.Any(rc =>
                    string.Equals(StatementSerializer.ExprToSql(rc.Expression), StatementSerializer.ExprToSql(expr),
                        StringComparison.OrdinalIgnoreCase));

            case ExprKind.Unary:
                return expr.Args?.Count == 1 && CanEvaluateIndexedGroupHaving(expr.Args[0], groupExpr, resultExprs);

            case ExprKind.Binary:
                if (expr.Args == null || expr.Args.Count != 2)
                    return false;
                string op = expr.Name ?? "";
                if (!IsCoveredPredicateBinaryOp(op))
                    return false;
                return CanEvaluateIndexedGroupHaving(expr.Args[0], groupExpr, resultExprs) &&
                       CanEvaluateIndexedGroupHaving(expr.Args[1], groupExpr, resultExprs);

            default:
                return false;
        }
    }

    private static bool TryGetSimpleSumColumn(Expr? expr, out string? columnName)
    {
        columnName = null;
        if (expr?.Kind != ExprKind.Function ||
            !string.Equals(expr.Name, "sum", StringComparison.OrdinalIgnoreCase) ||
            expr.Over != null ||
            expr.Filter != null ||
            expr.Distinct ||
            expr.Args?.Count != 1 ||
            expr.Args[0].Kind != ExprKind.Column ||
            expr.Args[0].Name == null)
        {
            return false;
        }

        columnName = expr.Args[0].Name;
        return true;
    }

    private static bool IsCountStarExpr(Expr? expr)
    {
        return expr?.Kind == ExprKind.Function &&
            string.Equals(expr.Name, "count", StringComparison.OrdinalIgnoreCase) &&
            expr.Over == null &&
            expr.Filter == null &&
            !expr.Distinct &&
            expr.Args?.Count == 1 &&
            expr.Args[0].Kind == ExprKind.Star;
    }

    private static bool TryEmitCoveredIndexResult(
        IndexInfo index,
        TableInfo table,
        List<ResultColumn> resultExprs,
        int indexCursor,
        int rowidReg,
        int resultBase,
        CompileContext ctx,
        VdbeBuilder b)
    {
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column || expr.Name == null)
                return false;

            if (expr.TableName != null)
            {
                bool tableMatches = false;
                foreach (var (alias, ti, _) in ctx.Tables)
                {
                    if (!ReferenceEquals(ti, table))
                        continue;
                    tableMatches =
                        string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                    break;
                }
                if (!tableMatches)
                    return false;
            }

            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
                continue;

            int indexColumn = -1;
            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    indexColumn = k;
                    break;
                }
            }
            if (indexColumn < 0)
                return false;
        }

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression!;
            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
            {
                b.AddOp2(Opcode.SCopy, rowidReg, resultBase + i);
                continue;
            }

            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    b.AddOp3(Opcode.Column, indexCursor, k, resultBase + i);
                    break;
                }
            }
        }

        return true;
    }

    private static bool CanUseCoveredIndexResult(
        IndexInfo index,
        TableInfo table,
        List<ResultColumn> resultExprs,
        CompileContext ctx)
    {
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column || expr.Name == null)
                return false;

            if (expr.TableName != null)
            {
                bool tableMatches = false;
                foreach (var (alias, ti, _) in ctx.Tables)
                {
                    if (!ReferenceEquals(ti, table))
                        continue;
                    tableMatches =
                        string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                    break;
                }
                if (!tableMatches)
                    return false;
            }

            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
                continue;

            bool found = false;
            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                return false;
        }

        return true;
    }

    private static Dictionary<(int Cursor, int Column), int> EmitCoveredIndexColumnCache(
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        int indexCursor,
        int rowidReg,
        CompileContext ctx,
        VdbeBuilder b,
        HashSet<int>? requiredTableColumns = null,
        Dictionary<(int Cursor, int Column), int>? existingColumnRegs = null)
    {
        var columnRegs = existingColumnRegs != null
            ? new Dictionary<(int Cursor, int Column), int>(existingColumnRegs)
            : new Dictionary<(int Cursor, int Column), int>(index.Columns.Count + 1);

        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (IsIntegerPrimaryKey(table.Columns[i]))
            {
                if (requiredTableColumns == null || requiredTableColumns.Contains(i))
                    columnRegs[(tableCursor, i)] = rowidReg;
                break;
            }
        }

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;

            int tableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (tableColumn < 0)
                continue;
            if (requiredTableColumns != null && !requiredTableColumns.Contains(tableColumn))
                continue;
            if (columnRegs.ContainsKey((tableCursor, tableColumn)))
                continue;

            int reg = ctx.AllocTemp();
            b.AddOp3(Opcode.Column, indexCursor, k, reg);
            columnRegs[(tableCursor, tableColumn)] = reg;
        }

        return columnRegs;
    }

    private static bool TryGetContiguousCachedProjectionBase(
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs,
        out int baseReg)
    {
        baseReg = -1;
        if (columnRegs == null || resultExprs.Count == 0)
            return false;

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column)
                return false;

            var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
            if (colInfo?.IsGenerated == true && !colInfo.IsStored)
                return false;
            if (!columnRegs.TryGetValue((cursor, col), out int reg))
                return false;

            if (i == 0)
                baseReg = reg;
            else if (reg != baseReg + i)
                return false;
        }

        return true;
    }

    private static bool TryGetTwoCachedProjectionRegs(
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs,
        out int firstReg,
        out int secondReg)
    {
        firstReg = -1;
        secondReg = -1;
        if (columnRegs == null || resultExprs.Count != 2)
            return false;

        if (!TryGetCachedProjectionReg(resultExprs[0].Expression, ctx, columnRegs, out firstReg))
            return false;

        return TryGetCachedProjectionReg(resultExprs[1].Expression, ctx, columnRegs, out secondReg);
    }

    private static bool TryGetCachedProjectionReg(
        Expr? expr,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        out int reg)
    {
        reg = -1;
        if (expr?.Kind != ExprKind.Column)
            return false;

        var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
        if (colInfo?.IsGenerated == true && !colInfo.IsStored)
            return false;

        return columnRegs.TryGetValue((cursor, col), out reg);
    }

    private static Dictionary<(int Cursor, int Column), int>? BuildIndexPrefixColumnCache(
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        QueryPlan plan,
        int keyReg)
    {
        if (keyReg < 0)
            return null;

        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        if (prefixCount == 0 && plan.Type == QueryPlan.PlanType.IndexEquality && plan.EqualityTerm != null)
            prefixCount = 1;
        if (prefixCount <= 0)
            return null;

        Dictionary<(int Cursor, int Column), int>? columnRegs = null;
        int usablePrefix = Math.Min(prefixCount, index.Columns.Count);
        for (int k = 0; k < usablePrefix; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;

            int tableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (tableColumn < 0)
                continue;

            columnRegs ??= new Dictionary<(int Cursor, int Column), int>(usablePrefix);
            columnRegs[(tableCursor, tableColumn)] = keyReg + k;
        }

        return columnRegs;
    }

    private static Dictionary<string, int>? HoistStringLiteralRegs(Expr? expr, CompileContext ctx, VdbeBuilder b)
    {
        Dictionary<string, int>? literalRegs = null;

        void Visit(Expr? e)
        {
            if (e == null)
                return;

            if (e.Kind == ExprKind.Lit_String)
            {
                string value = e.StrVal ?? "";
                literalRegs ??= new Dictionary<string, int>(StringComparer.Ordinal);
                if (!literalRegs.ContainsKey(value))
                {
                    int reg = ctx.AllocTemp();
                    b.AddOp4Str(Opcode.String8, 0, reg, 0, value);
                    literalRegs[value] = reg;
                }
                return;
            }

            if (e.Args == null)
                return;
            for (int i = 0; i < e.Args.Count; i++)
                Visit(e.Args[i]);
        }

        Visit(expr);
        return literalRegs;
    }

    private static bool TryEmitJumpIfFalseWithHoistedStringLiterals(
        Expr expr,
        int falseLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        Dictionary<string, int>? literalRegs)
    {
        if (literalRegs == null || expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return TryEmitJumpIfFalseWithHoistedStringLiterals(expr.Args[0], falseLabel, ctx, columnRegs, literalRegs) &&
                   TryEmitJumpIfFalseWithHoistedStringLiterals(expr.Args[1], falseLabel, ctx, columnRegs, literalRegs);
        }

        if (!TryGetCachedStringComparison(expr.Args[0], expr.Args[1], op, ctx, columnRegs, literalRegs,
                out int columnReg, out int literalReg, out var falseOp) &&
            !TryGetCachedStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), ctx, columnRegs, literalRegs,
                out columnReg, out literalReg, out falseOp))
        {
            return false;
        }

        int addr = ctx.Builder.AddOp3(falseOp, columnReg, falseLabel, literalReg);
        ctx.Builder.Vdbe.AOp[addr].P5 = 0x10;
        return true;
    }

    private static bool TryEmitCoveredIndexStringJumpIfFalse(
        Expr expr,
        int falseLabel,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        int indexCursor,
        CompileContext ctx)
    {
        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return TryEmitCoveredIndexStringJumpIfFalse(expr.Args[0], falseLabel, index, table, tableCursor, indexCursor, ctx) &&
                   TryEmitCoveredIndexStringJumpIfFalse(expr.Args[1], falseLabel, index, table, tableCursor, indexCursor, ctx);
        }

        if (!TryGetCoveredIndexStringComparison(expr.Args[0], expr.Args[1], op, index, table, tableCursor, ctx,
                out int indexColumn, out var literalValue) &&
            !TryGetCoveredIndexStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), index, table, tableCursor, ctx,
                out indexColumn, out literalValue))
        {
            return false;
        }

        ctx.Builder.AddOp4(Opcode.IndexColumnStringNe, indexCursor, falseLabel, indexColumn,
            new P4Union { Blob = Encoding.UTF8.GetBytes(literalValue) }, P4Type.Blob);
        return true;
    }

    private static bool CanEmitCoveredIndexStringJumpIfFalse(
        Expr expr,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        CompileContext ctx)
    {
        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return CanEmitCoveredIndexStringJumpIfFalse(expr.Args[0], index, table, tableCursor, ctx) &&
                   CanEmitCoveredIndexStringJumpIfFalse(expr.Args[1], index, table, tableCursor, ctx);
        }

        return TryGetCoveredIndexStringComparison(expr.Args[0], expr.Args[1], op, index, table, tableCursor, ctx,
                   out _, out _) ||
               TryGetCoveredIndexStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), index, table, tableCursor, ctx,
                   out _, out _);
    }

    private static bool TryGetCoveredIndexStringComparison(
        Expr columnExpr,
        Expr literalExpr,
        string op,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        out int indexColumn,
        out string literalValue)
    {
        indexColumn = -1;
        literalValue = "";
        if (op is not ("=" or "==") ||
            columnExpr.Kind != ExprKind.Column ||
            columnExpr.Collation != null ||
            literalExpr.Kind != ExprKind.Lit_String ||
            literalExpr.Collation != null)
            return false;

        var (cursor, _, columnInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (cursor != tableCursor || columnInfo == null || columnInfo.Collation != null)
            return false;

        int tableColumn = table.Columns.IndexOf(columnInfo);
        if (tableColumn < 0)
            return false;

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;
            int candidateTableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (candidateTableColumn == tableColumn)
            {
                indexColumn = k;
                break;
            }
        }

        literalValue = literalExpr.StrVal ?? "";
        return indexColumn >= 0;
    }

    private static bool TryGetCachedStringComparison(
        Expr columnExpr,
        Expr literalExpr,
        string op,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        Dictionary<string, int> literalRegs,
        out int columnReg,
        out int literalReg,
        out Opcode falseOp)
    {
        columnReg = -1;
        literalReg = -1;
        falseOp = (Opcode)0;

        if (columnExpr.Kind != ExprKind.Column ||
            columnExpr.Collation != null ||
            literalExpr.Kind != ExprKind.Lit_String ||
            literalExpr.Collation != null)
            return false;

        var (cursor, column, columnInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (columnInfo == null || columnInfo.Collation != null)
            return false;
        if (!columnRegs.TryGetValue((cursor, column), out columnReg))
            return false;
        if (!literalRegs.TryGetValue(literalExpr.StrVal ?? "", out literalReg))
            return false;

        falseOp = op switch
        {
            "=" or "==" => Opcode.Ne,
            "!=" or "<>" => Opcode.Eq,
            _ => (Opcode)0
        };
        return falseOp != 0;
    }

    private static string FlipPredicateComparisonOp(string op) => op switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => op
    };

    private static HashSet<int>? CollectReferencedTableColumnsForCache(
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        IEnumerable<Expr?> expressions)
    {
        HashSet<int>? columns = null;

        void Visit(Expr? expr)
        {
            if (expr == null)
                return;

            if (expr.Kind == ExprKind.Column && expr.Name != null)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }
            else if (expr.Kind == ExprKind.Rowid)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, "rowid");
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }

            if (expr.Args != null)
            {
                for (int i = 0; i < expr.Args.Count; i++)
                    Visit(expr.Args[i]);
            }
            Visit(expr.Filter);
            Visit(expr.LeftExpr);
        }

        foreach (var expression in expressions)
            Visit(expression);

        return columns;
    }

    private static HashSet<int>? CollectReferencedTableColumnsForCache(
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        List<OrderByItem>? orderBy,
        Expr? extra1 = null,
        Expr? extra2 = null,
        Expr? extra3 = null,
        List<Expr>? groupBy = null)
    {
        HashSet<int>? columns = null;

        void Visit(Expr? expr)
        {
            if (expr == null)
                return;

            if (expr.Kind == ExprKind.Column && expr.Name != null)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }
            else if (expr.Kind == ExprKind.Rowid)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, "rowid");
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }

            if (expr.Args != null)
            {
                for (int i = 0; i < expr.Args.Count; i++)
                    Visit(expr.Args[i]);
            }
            Visit(expr.Filter);
            Visit(expr.LeftExpr);
        }

        for (int i = 0; i < resultExprs.Count; i++)
            Visit(resultExprs[i].Expression);
        if (groupBy != null)
            for (int i = 0; i < groupBy.Count; i++)
                Visit(groupBy[i]);
        if (orderBy != null)
            for (int i = 0; i < orderBy.Count; i++)
                Visit(orderBy[i].Expr);
        Visit(extra1);
        Visit(extra2);
        Visit(extra3);

        return columns;
    }

    private static bool CanEvaluatePredicateFromCoveredIndex(
        IndexInfo index,
        TableInfo table,
        Expr? expr,
        CompileContext ctx)
    {
        if (expr == null)
            return true;

        switch (expr.Kind)
        {
            case ExprKind.Column:
                return IsCoveredColumnRef(index, table, expr, ctx);

            case ExprKind.Lit_Int:
            case ExprKind.Lit_Float:
            case ExprKind.Lit_String:
            case ExprKind.Lit_Blob:
            case ExprKind.Lit_Null:
            case ExprKind.Variable:
                return true;

            case ExprKind.Binary:
                if (expr.Args == null || expr.Args.Count != 2)
                    return false;
                string op = expr.Name ?? "";
                if (!IsCoveredPredicateBinaryOp(op))
                    return false;
                return CanEvaluatePredicateFromCoveredIndex(index, table, expr.Args[0], ctx) &&
                       CanEvaluatePredicateFromCoveredIndex(index, table, expr.Args[1], ctx);

            default:
                return false;
        }
    }

    private static bool IsCoveredPredicateBinaryOp(string op)
        => string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(op, "OR", StringComparison.OrdinalIgnoreCase) ||
           op is "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">=";

    private static bool IsCoveredColumnRef(IndexInfo index, TableInfo table, Expr expr, CompileContext ctx)
    {
        if (expr.Name == null)
            return false;

        if (expr.TableName != null)
        {
            bool tableMatches = false;
            foreach (var (alias, ti, _) in ctx.Tables)
            {
                if (!ReferenceEquals(ti, table))
                    continue;
                tableMatches =
                    string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                break;
            }
            if (!tableMatches)
                return false;
        }

        var colInfo = table.Columns.FirstOrDefault(c =>
            string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
        if (colInfo != null && IsIntegerPrimaryKey(colInfo))
            return true;

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;
            if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void EmitHavingAndResult(Select sel, int resultBase, int nCols,
                                             int skipTarget, CompileContext ctx, VdbeBuilder b,
                                             Dictionary<string, int>? havingMap = null,
                                             int aggOutSorterCur = -1, int nAggOrderBy = 0,
                                             int aggOutSortBase = -1,
                                             List<OrderByItem>? orderBy = null,
                                             int limitReg = -1,
                                             int offsetReg = -1,
                                             Dictionary<Expr, int>? havingExprMap = null)
    {
        void EmitOutput()
        {
            if (aggOutSorterCur >= 0)
            {
                var savedMap = ctx.HavingResultMap;
                var savedExprMap = ctx.HavingResultExprMap;
                ctx.HavingResultMap = havingMap;
                ctx.HavingResultExprMap = havingExprMap;
                for (int k = 0; k < nAggOrderBy; k++)
                    ExprCompiler.Compile(orderBy![k].Expr, aggOutSortBase + k, ctx);
                ctx.HavingResultMap = savedMap;
                ctx.HavingResultExprMap = savedExprMap;
                for (int k = 0; k < nCols; k++)
                    b.AddOp2(Opcode.SCopy, resultBase + k, aggOutSortBase + nAggOrderBy + k);
                b.AddOp3(Opcode.SorterInsert, aggOutSorterCur, aggOutSortBase, nAggOrderBy + nCols);
            }
            else
            {
                if (limitReg >= 0)
                    b.AddOp2(Opcode.IfNot, limitReg, skipTarget);
                if (offsetReg >= 0)
                {
                    int dontSkip = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, skipTarget);
                    b.ResolveLabel(dontSkip);
                }
                b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                if (limitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, skipTarget);
            }
        }

        if (sel.Having != null)
        {
            var savedMap = ctx.HavingResultMap;
            var savedExprMap = ctx.HavingResultExprMap;
            ctx.HavingResultMap = havingMap;
            ctx.HavingResultExprMap = havingExprMap;
            int hav = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Having, hav, ctx);
            ctx.HavingResultMap = savedMap;
            ctx.HavingResultExprMap = savedExprMap;

            int skipEmit = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, hav, skipEmit);
            EmitOutput();
            b.ResolveLabel(skipEmit);
        }
        else
        {
            EmitOutput();
        }
    }

    private static void AddHavingResultMapping(
        Dictionary<string, int> map,
        Dictionary<Expr, int>? exprMap,
        Expr? expr,
        int register)
    {
        if (expr == null)
            return;

        map[StatementSerializer.ExprToSql(expr)] = register;
        if (exprMap != null)
            exprMap[expr] = register;
    }

    private static void BuildGroupedHavingResultMaps(
        Select sel,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns,
        int resultBase,
        Dictionary<string, int> havingMap,
        Dictionary<Expr, int> havingExprMap)
    {
        foreach (var (ci, _, _, _, _) in aggInfoList)
        {
            AddHavingResultMapping(havingMap, havingExprMap, resultExprs[ci].Expression, resultBase + ci);
            string? alias = resultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = resultBase + ci;
        }

        if (sel.GroupBy == null)
            return;

        for (int k = 0; k < sel.GroupBy.Count; k++)
        {
            int resultCol = k < groupKeyResultColumns.Length ? groupKeyResultColumns[k] : -1;
            if (resultCol < 0)
                continue;

            AddHavingResultMapping(havingMap, havingExprMap, sel.GroupBy[k], resultBase + resultCol);
            string? alias = resultExprs[resultCol].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = resultBase + resultCol;
            if (sel.GroupBy[k].Kind == ExprKind.Column && !string.IsNullOrEmpty(sel.GroupBy[k].Name))
                havingMap[sel.GroupBy[k].Name!] = resultBase + resultCol;
        }
    }

    private sealed class GroupedSorterDrainContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public int GroupSorterCur;
        public int NGroupBy;
        public int TotalDataCols;
        public int TotalAggSlots;
        public int TotalStoredNonAggSlots;
        public int HiddenWrappedArgSlots;
        public int ResultBase;
        public int NCols;
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> NonAggInfoList = [];
        public List<(int ci, int slot)> GroupedStoredNonAggInfoList = [];
        public Dictionary<int, int> GroupedNonAggGroupKeyMap = [];
        public List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> HiddenWrappedAggs = [];
        public Dictionary<string, int> HiddenWrappedAggKeyMap = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<int> WrappedAggColSet = [];
        public Dictionary<int, int> FilterSlotMap = [];
        public int AggOutSorterCur;
        public int NAggOrderBy;
        public int AggOutSortBase;
        public int AggLimitReg;
        public int AggOffsetReg;
        public int GroupEndLabel;
        public int PrevKeyBase;
        public int CurKeyBase;
        public int FirstRowFlagReg;
        public int DataRegBase;
        public Dictionary<string, int> HavingMap = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<Expr, int> HavingExprMap = [];
        public List<(string fn, int hidReg)> HiddenHavingAggs = [];
    }

    private sealed class LegacyDirectJoinTailContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public List<(int cursor, int endLabel)> CursorMap = [];
        public List<int> LoopTops = [];
        public int[] MatchedRegs = [];
        public int[] HashJoinHtId = [];
        public int[] HashJoinMatchReg = [];
        public int[] HashJoinMatchTop = [];
        public int[] HashJoinNoMatchLabel = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] IdxProbeCursor = [];
        public int[] DeferredIndexProbeLoopTop = [];
        public int BaseReg;
        public int NCols;
        public int OffsetReg;
        public int LimitReg;
        public int LimitHitLabel;
        public int OuterAdvanceLabel;
        public int OuterIndexCursor;
        public int OuterInValueCursor;
        public int OuterInValueAdvanceLabel;
        public int OuterInValueLoopTop;
    }

    private sealed class LegacyOrderedJoinTailContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public List<(int cursor, int endLabel)> CursorMap = [];
        public List<int> LoopTops = [];
        public int[] MatchedRegs = [];
        public Expr?[] JoinOnConds = [];
        public int[] HashJoinHtId = [];
        public int[] HashJoinMatchReg = [];
        public int[] HashJoinMatchTop = [];
        public int[] HashJoinNoMatchLabel = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] IdxProbeCursor = [];
        public int SorterCursor;
        public int SortBase;
        public int NOrderBy;
        public int NCols;
        public int OuterAdvanceLabel;
        public int OuterIndexCursor;
        public int OuterInValueCursor;
        public int OuterInValueAdvanceLabel;
        public int OuterInValueLoopTop;
    }

    private sealed class LegacyAggregateJoinTailContext
    {
        public Select Sel = null!;
        public VdbeBuilder Builder = null!;
        public CompileContext CompileCtx = null!;
        public List<ResultColumn> ResultExprs = [];
        public List<(int cursor, int endLabel)> CursorMap = [];
        public List<int> LoopTops = [];
        public int[] MatchedRegs = [];
        public int[] HashJoinHtId = [];
        public int[] HashJoinMatchReg = [];
        public int[] HashJoinMatchTop = [];
        public int[] HashJoinNoMatchLabel = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] IdxProbeCursor = [];
        public bool HasOuterIndexPlan;
        public int OuterIndexCursor;
        public int OuterInValueCursor;
        public int OuterInValueAdvanceLabel;
        public int OuterInValueLoopTop;
        public bool IsOuterKeyStreamingGroupBy;
        public Expr? LateWhere;
        public Dictionary<(int Cursor, int Column), int>? AggregateJoinColumnRegs;
        public bool UseJoinHashAgg;
        public int NGroupBy;
        public int GroupKeyBase;
        public int GroupArgBase;
        public int GroupAggStateId;
        public GroupAggSpec? GroupAggSpec;
        public int GroupSortBase;
        public int GroupSorterCursor;
        public int TotalSorterCols;
        public int TotalAggSlots;
        public int TotalStoredNonAggSlots;
        public int HiddenWrappedArgSlots;
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> NonAggInfoList = [];
        public List<(int ci, int slot)> GroupedStoredNonAggInfoList = [];
        public List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> HiddenWrappedAggs = [];
        public Dictionary<int, int> FilterSlotMap = [];
        public int ResultBase;
        public int NCols;
        public int AggOutSorterCur;
        public int NAggOrderBy;
        public int AggOutSortBase;
        public int AggLimitReg;
        public int AggOffsetReg;
    }

    private static void PrepareGroupedSorterDrainState(GroupedSorterDrainContext drain)
    {
        var sel = drain.Sel;
        var b = drain.Builder;
        var ctx = drain.CompileCtx;
        var resultExprs = drain.ResultExprs;
        var havingMap = drain.HavingMap;
        var havingExprMap = drain.HavingExprMap;

        havingMap.Clear();
        havingExprMap.Clear();
        drain.HiddenHavingAggs.Clear();

        for (int h = 0; h < drain.HiddenWrappedAggs.Count; h++)
        {
            int register = ctx.AllocTemp();
            b.AddOp2(Opcode.Null, 0, register);
            var (fn, argCount, star, argSlot, _, aggExpr) = drain.HiddenWrappedAggs[h];
            drain.HiddenWrappedAggs[h] = (fn, argCount, star, argSlot, register, aggExpr);
        }

        foreach (var (ci, _, _, _, _) in drain.AggInfoList)
        {
            AddHavingResultMapping(havingMap, havingExprMap, resultExprs[ci].Expression, drain.ResultBase + ci);

            string? alias = resultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = drain.ResultBase + ci;
        }

        for (int k = 0; k < drain.NGroupBy; k++)
            AddHavingResultMapping(havingMap, havingExprMap, sel.GroupBy![k], drain.PrevKeyBase + k);

        foreach (var (_, _, _, _, register, aggExpr) in drain.HiddenWrappedAggs)
            AddHavingResultMapping(havingMap, havingExprMap, aggExpr, register);

        foreach (var (key, index) in drain.HiddenWrappedAggKeyMap)
        {
            if (index != -1)
                continue;

            foreach (var (ci, _, _, _, _) in drain.AggInfoList)
            {
                if (!string.Equals(StatementSerializer.ExprToSql(resultExprs[ci].Expression),
                        key, StringComparison.OrdinalIgnoreCase))
                    continue;

                havingMap[key] = drain.ResultBase + ci;
                break;
            }
        }

        foreach (var (ci, _) in drain.NonAggInfoList)
        {
            if (!drain.WrappedAggColSet.Contains(ci))
                continue;

            string? alias = resultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = drain.ResultBase + ci;
        }

        if (sel.Having != null)
        {
            var havingAggExprs = new List<Expr>();
            CollectAggCalls(sel.Having, havingAggExprs);
            var inSelectKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ci, _, _, _, _) in drain.AggInfoList)
                inSelectKeys.Add(StatementSerializer.ExprToSql(resultExprs[ci].Expression));

            foreach (var aggExpr in havingAggExprs)
            {
                string key = StatementSerializer.ExprToSql(aggExpr);
                if (inSelectKeys.Contains(key))
                    continue;

                string fn = aggExpr.Name ?? "count";
                bool countStar = fn.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                 && aggExpr.Args?.Count == 1
                                 && aggExpr.Args[0].Kind == ExprKind.Star;
                if (!countStar)
                    continue;

                int register = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, register);
                havingMap[key] = register;
                havingExprMap[aggExpr] = register;
                drain.HiddenHavingAggs.Add((fn, register));
            }
        }
    }

    private static void EmitLegacyDirectJoinLoopTail(LegacyDirectJoinTailContext tail)
    {
        var b = tail.Builder;

        for (int i = tail.CursorMap.Count - 1; i >= 0; i--)
        {
            var (cursor, endLabel) = tail.CursorMap[i];
            if (i > 0 && tail.LoopTops[i] == -2)
            {
                b.AddOp2(Opcode.NextHashMatch, tail.HashJoinHtId[i], tail.HashJoinMatchReg[i]);
                b.AddOp2(Opcode.If, tail.HashJoinMatchReg[i], tail.HashJoinMatchTop[i]);
                if (tail.MatchedRegs[i] >= 0)
                {
                    EmitLegacyDirectOuterNullResult(tail.ResultExprs, tail.Sel.Where, tail.MatchedRegs[i],
                        cursor, tail.BaseReg, tail.NCols, tail.OffsetReg, tail.LimitReg, tail.LimitHitLabel,
                        tail.CompileCtx, b, tail.HashJoinNoMatchLabel[i]);
                }
                b.ResolveLabel(endLabel);
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -1)
            {
                b.ResolveLabel(endLabel);
                if (tail.MatchedRegs[i] >= 0)
                {
                    EmitLegacyDirectOuterNullResult(tail.ResultExprs, tail.Sel.Where, tail.MatchedRegs[i],
                        cursor, tail.BaseReg, tail.NCols, tail.OffsetReg, tail.LimitReg, tail.LimitHitLabel,
                        tail.CompileCtx, b);
                }
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -3)
            {
                b.AddOp2(Opcode.Next, tail.IdxProbeCursor[i], tail.DeferredIndexProbeLoopTop[i]);
                b.ResolveLabel(endLabel);
                continue;
            }

            if (i == 0)
                b.ResolveLabel(tail.OuterAdvanceLabel);

            int nextCursor = i == 0 && tail.OuterIndexCursor >= 0
                ? tail.OuterIndexCursor
                : (i > 0 && tail.IndexProbe[i] != null) ? tail.IdxProbeCursor[i] : cursor;
            b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[i]);

            if (i == 0 && tail.OuterInValueCursor >= 0)
            {
                b.ResolveLabel(tail.OuterInValueAdvanceLabel);
                b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
            }

            b.ResolveLabel(endLabel);

            if (i > 0 && tail.MatchedRegs[i] >= 0 && tail.LoopTops[i] != -2)
            {
                EmitLegacyDirectOuterNullResult(tail.ResultExprs, tail.Sel.Where, tail.MatchedRegs[i],
                    cursor, tail.BaseReg, tail.NCols, tail.OffsetReg, tail.LimitReg, tail.LimitHitLabel,
                    tail.CompileCtx, b);
            }
        }
    }

    private static void EmitLegacyOrderedSorterRow(LegacyOrderedJoinTailContext tail)
    {
        for (int k = 0; k < tail.NOrderBy; k++)
            ExprCompiler.Compile(tail.Sel.OrderBy![k].Expr, tail.SortBase + k, tail.CompileCtx);
        for (int k = 0; k < tail.NCols; k++)
            ExprCompiler.Compile(tail.ResultExprs[k].Expression!, tail.SortBase + tail.NOrderBy + k, tail.CompileCtx);
        tail.Builder.AddOp3(Opcode.SorterInsert, tail.SorterCursor, tail.SortBase, tail.NOrderBy + tail.NCols);
    }

    private static void EmitLegacyOrderedOuterNullSorterRow(
        LegacyOrderedJoinTailContext tail,
        int cursor,
        int matchedReg,
        int? noMatchLabel = null)
    {
        var b = tail.Builder;
        int afterNull = b.MakeLabel();
        b.AddOp2(Opcode.If, matchedReg, afterNull);
        if (noMatchLabel.HasValue)
            b.ResolveLabel(noMatchLabel.Value);
        b.AddOp2(Opcode.NullRow, cursor, 0);
        if (tail.Sel.Where != null)
        {
            int nullCondReg = tail.CompileCtx.AllocTemp();
            ExprCompiler.Compile(tail.Sel.Where, nullCondReg, tail.CompileCtx);
            b.AddOp2(Opcode.IfNot, nullCondReg, afterNull);
        }
        EmitLegacyOrderedSorterRow(tail);
        b.ResolveLabel(afterNull);
    }

    private static void EmitLegacyOrderedJoinLoopTail(LegacyOrderedJoinTailContext tail)
    {
        var b = tail.Builder;

        for (int i = tail.CursorMap.Count - 1; i >= 0; i--)
        {
            var (cursor, endLabel) = tail.CursorMap[i];
            if (i > 0 && tail.LoopTops[i] == -2)
            {
                b.AddOp2(Opcode.NextHashMatch, tail.HashJoinHtId[i], tail.HashJoinMatchReg[i]);
                b.AddOp2(Opcode.If, tail.HashJoinMatchReg[i], tail.HashJoinMatchTop[i]);
                if (tail.MatchedRegs[i] >= 0)
                    EmitLegacyOrderedOuterNullSorterRow(tail, cursor, tail.MatchedRegs[i], tail.HashJoinNoMatchLabel[i]);
                b.ResolveLabel(endLabel);
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -1)
            {
                b.ResolveLabel(endLabel);
                if (tail.MatchedRegs[i] >= 0)
                    EmitLegacyOrderedOuterNullSorterRow(tail, cursor, tail.MatchedRegs[i]);
                continue;
            }

            if (i == 0)
                b.ResolveLabel(tail.OuterAdvanceLabel);

            int nextCursor = i == 0 && tail.OuterIndexCursor >= 0
                ? tail.OuterIndexCursor
                : (i > 0 && tail.IndexProbe[i] != null) ? tail.IdxProbeCursor[i] : cursor;
            b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[i]);

            if (i == 0 && tail.OuterInValueCursor >= 0)
            {
                b.ResolveLabel(tail.OuterInValueAdvanceLabel);
                b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
            }

            b.ResolveLabel(endLabel);

            if (i > 0 && tail.MatchedRegs[i] >= 0 && tail.LoopTops[i] != -2)
                EmitLegacyOrderedOuterNullSorterRow(tail, cursor, tail.MatchedRegs[i]);
        }

        for (int i = 1; i < tail.CursorMap.Count; i++)
        {
            var fromItem = tail.Sel.From[i];
            if ((fromItem.Join & JoinType.Full) == 0)
                continue;

            int leftCursor = tail.CursorMap[i - 1].cursor;
            int rightCursor = tail.CursorMap[i].cursor;
            EmitLegacyFullOuterUnmatchedRows(leftCursor, rightCursor, tail.JoinOnConds[i], tail.CompileCtx, b,
                () => EmitLegacyOrderedSorterRow(tail));
        }
    }

    private static void EmitGroupAggStep(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int nGroupBy,
        int groupKeyBase,
        int groupArgBase,
        int groupAggStateId,
        GroupAggSpec groupAggSpec,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int k = 0; k < nGroupBy; k++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(sel.GroupBy![k], groupKeyBase + k, ctx, columnRegs);
            else
                ExprCompiler.Compile(sel.GroupBy![k], groupKeyBase + k, ctx);
        }

        var emittedArgSlots = groupAggSpec.ArgSlotCount > 0 ? new bool[groupAggSpec.ArgSlotCount] : [];
        foreach (var fn in groupAggSpec.Functions)
        {
            if (fn.ArgCount <= 0)
                continue;

            var args = resultExprs[fn.ResultColumnIndex].Expression!.Args!;
            for (int j = 0; j < fn.ArgCount; j++)
            {
                int slot = fn.ArgOffset + j;
                if ((uint)slot >= (uint)emittedArgSlots.Length || emittedArgSlots[slot])
                    continue;
                emittedArgSlots[slot] = true;
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(args[j], groupArgBase + slot, ctx, columnRegs);
                else
                    ExprCompiler.Compile(args[j], groupArgBase + slot, ctx);
            }
        }

        b.AddOp4(Opcode.GroupAggStep, groupAggStateId, groupKeyBase, groupArgBase,
            new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
    }

    private static void EmitGroupedSorterInsertRow(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int nGroupBy,
        int grpSortBase,
        int groupSorterCur,
        int totalSorterCols,
        int totalAggSlots,
        int totalStoredNonAggSlots,
        int hiddenWrappedArgSlots,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> groupedStoredNonAggInfoList,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        Dictionary<int, int> filterSlotMap,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int k = 0; k < nGroupBy; k++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(sel.GroupBy![k], grpSortBase + k, ctx, columnRegs);
            else
                ExprCompiler.Compile(sel.GroupBy![k], grpSortBase + k, ctx);
        }

        foreach (var (ci, _, na, star, slot) in aggInfoList)
        {
            int actualArgCount = star ? 0 : na;
            for (int j = 0; j < actualArgCount; j++)
            {
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!.Args![j],
                        grpSortBase + nGroupBy + slot + j, ctx, columnRegs);
                else
                    ExprCompiler.Compile(resultExprs[ci].Expression!.Args![j],
                        grpSortBase + nGroupBy + slot + j, ctx);
            }
        }

        foreach (var (ci, slot) in groupedStoredNonAggInfoList)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!,
                    grpSortBase + nGroupBy + totalAggSlots + slot, ctx, columnRegs);
            else
                ExprCompiler.Compile(resultExprs[ci].Expression!,
                    grpSortBase + nGroupBy + totalAggSlots + slot, ctx);
        }

        foreach (var (_, argCount, star, argSlot, _, aggExpr) in hiddenWrappedAggs)
        {
            if (star || aggExpr.Args == null)
                continue;

            for (int j = 0; j < argCount && j < aggExpr.Args.Count; j++)
            {
                int targetReg = grpSortBase + nGroupBy + totalAggSlots + totalStoredNonAggSlots + argSlot + j;
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(aggExpr.Args[j], targetReg, ctx, columnRegs);
                else
                    ExprCompiler.Compile(aggExpr.Args[j], targetReg, ctx);
            }
        }

        int filterBaseOffset = nGroupBy + totalAggSlots + totalStoredNonAggSlots + hiddenWrappedArgSlots;
        foreach (var (ci, filterSlot) in filterSlotMap)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!.Filter!,
                    grpSortBase + filterBaseOffset + filterSlot, ctx, columnRegs);
            else
                ExprCompiler.Compile(resultExprs[ci].Expression!.Filter!,
                    grpSortBase + filterBaseOffset + filterSlot, ctx);
        }

        b.AddOp3(Opcode.SorterInsert, groupSorterCur, grpSortBase, totalSorterCols);
    }

    private static void EmitLegacyAggregateOuterNullRow(
        LegacyAggregateJoinTailContext tail,
        int cursor,
        int matchedReg,
        int? noMatchLabel = null)
    {
        var b = tail.Builder;
        var ctx = tail.CompileCtx;

        int afterNull = b.MakeLabel();
        b.AddOp2(Opcode.If, matchedReg, afterNull);
        if (noMatchLabel.HasValue)
            b.ResolveLabel(noMatchLabel.Value);

        b.AddOp2(Opcode.NullRow, cursor, 0);
        if (tail.LateWhere != null)
        {
            int nullCondReg = ctx.AllocTemp();
            ExprCompiler.Compile(tail.LateWhere, nullCondReg, ctx);
            b.AddOp2(Opcode.IfNot, nullCondReg, afterNull);
        }

        if (tail.UseJoinHashAgg)
        {
            EmitGroupAggStep(tail.Sel, b, ctx, tail.ResultExprs, tail.NGroupBy,
                tail.GroupKeyBase, tail.GroupArgBase, tail.GroupAggStateId, tail.GroupAggSpec!);
        }
        else
        {
            EmitGroupedSorterInsertRow(
                tail.Sel,
                b,
                ctx,
                tail.ResultExprs,
                tail.NGroupBy,
                tail.GroupSortBase,
                tail.GroupSorterCursor,
                tail.TotalSorterCols,
                tail.TotalAggSlots,
                tail.TotalStoredNonAggSlots,
                tail.HiddenWrappedArgSlots,
                tail.AggInfoList,
                tail.GroupedStoredNonAggInfoList,
                tail.HiddenWrappedAggs,
                tail.FilterSlotMap);
        }

        b.ResolveLabel(afterNull);
    }

    private static void EmitLegacyOuterKeyStreamingAggregateResult(
        LegacyAggregateJoinTailContext tail,
        int endLabel)
    {
        var b = tail.Builder;
        var ctx = tail.CompileCtx;

        var havingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var havingExprMap = new Dictionary<Expr, int>();
        foreach (var (ci, _, _, _, _) in tail.AggInfoList)
        {
            AddHavingResultMapping(havingMap, havingExprMap, tail.ResultExprs[ci].Expression, tail.ResultBase + ci);
            string? alias = tail.ResultExprs[ci].Alias;
            if (!string.IsNullOrEmpty(alias))
                havingMap[alias] = tail.ResultBase + ci;
        }

        if (tail.MatchedRegs[1] >= 0)
        {
            int afterNull = b.MakeLabel();
            b.AddOp2(Opcode.If, tail.MatchedRegs[1], afterNull);
            foreach (var (ci, fn, na, star, _) in tail.AggInfoList)
                if (star || na == 0)
                    b.AddOp4Str(Opcode.AggStep, 0, 0, tail.ResultBase + ci, fn);
            b.ResolveLabel(afterNull);
        }

        foreach (var (ci, fn, _, _, _) in tail.AggInfoList)
            b.AddOp4Str(Opcode.AggFinal, tail.ResultBase + ci, tail.ResultBase + ci, 0, fn);

        foreach (var (ci, _) in tail.NonAggInfoList)
        {
            if (tail.AggregateJoinColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(tail.ResultExprs[ci].Expression!, tail.ResultBase + ci,
                    ctx, tail.AggregateJoinColumnRegs);
            else
                ExprCompiler.Compile(tail.ResultExprs[ci].Expression!, tail.ResultBase + ci, ctx);
        }

        EmitHavingAndResult(tail.Sel, tail.ResultBase, tail.NCols, endLabel, ctx, b, havingMap,
            tail.AggOutSorterCur, tail.NAggOrderBy, tail.AggOutSortBase, tail.Sel.OrderBy,
            tail.AggLimitReg, tail.AggOffsetReg, havingExprMap);
    }

    private static void EmitLegacyAggregateJoinLoopTail(LegacyAggregateJoinTailContext tail)
    {
        var b = tail.Builder;

        for (int i = tail.CursorMap.Count - 1; i >= 0; i--)
        {
            var (cursor, endLabel) = tail.CursorMap[i];
            if (i > 0 && tail.LoopTops[i] == -2)
            {
                b.AddOp2(Opcode.NextHashMatch, tail.HashJoinHtId[i], tail.HashJoinMatchReg[i]);
                b.AddOp2(Opcode.If, tail.HashJoinMatchReg[i], tail.HashJoinMatchTop[i]);
                if (tail.MatchedRegs[i] >= 0)
                {
                    if (!tail.IsOuterKeyStreamingGroupBy)
                    {
                        EmitLegacyAggregateOuterNullRow(
                            tail,
                            cursor,
                            tail.MatchedRegs[i],
                            tail.HashJoinNoMatchLabel[i]);
                    }
                    else
                    {
                        b.ResolveLabel(tail.HashJoinNoMatchLabel[i]); // OKS: no action; accumulators stay null
                    }
                }

                b.ResolveLabel(endLabel);
                continue;
            }

            if (i > 0 && tail.LoopTops[i] == -1)
            {
                b.ResolveLabel(endLabel);
                continue;
            }

            int nextCursor = i == 0 && tail.HasOuterIndexPlan
                ? tail.OuterIndexCursor
                : (i > 0 && tail.IndexProbe[i] != null) ? tail.IdxProbeCursor[i] : cursor;

            if (tail.IsOuterKeyStreamingGroupBy && i == 0)
                EmitLegacyOuterKeyStreamingAggregateResult(tail, endLabel);

            b.AddOp2(Opcode.Next, nextCursor, tail.LoopTops[i]);
            if (i == 0 && tail.OuterInValueCursor >= 0)
            {
                b.ResolveLabel(tail.OuterInValueAdvanceLabel);
                b.AddOp2(Opcode.Next, tail.OuterInValueCursor, tail.OuterInValueLoopTop);
            }

            b.ResolveLabel(endLabel);

            if (i > 0 && tail.MatchedRegs[i] >= 0 && !tail.IsOuterKeyStreamingGroupBy)
                EmitLegacyAggregateOuterNullRow(tail, cursor, tail.MatchedRegs[i]);
        }
    }

    private static void EmitGroupedSorterFinalResult(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;
        var ctx = drain.CompileCtx;

        foreach (var (ci, fn, _, _, _) in drain.AggInfoList)
            b.AddOp4Str(Opcode.AggFinal, drain.ResultBase + ci, drain.ResultBase + ci, 0, fn);

        foreach (var (fn, register) in drain.HiddenHavingAggs)
            b.AddOp4Str(Opcode.AggFinal, register, register, 0, fn);

        foreach (var (fn, _, _, _, register, _) in drain.HiddenWrappedAggs)
            b.AddOp4Str(Opcode.AggFinal, register, register, 0, fn);

        if (drain.WrappedAggColSet.Count > 0)
        {
            var savedMap = ctx.HavingResultMap;
            var savedExprMap = ctx.HavingResultExprMap;
            ctx.HavingResultMap = drain.HavingMap;
            ctx.HavingResultExprMap = drain.HavingExprMap;
            foreach (var (ci, _) in drain.NonAggInfoList)
            {
                if (drain.WrappedAggColSet.Contains(ci))
                    ExprCompiler.Compile(drain.ResultExprs[ci].Expression!, drain.ResultBase + ci, ctx);
            }
            ctx.HavingResultMap = savedMap;
            ctx.HavingResultExprMap = savedExprMap;
        }

        EmitHavingAndResult(drain.Sel, drain.ResultBase, drain.NCols, drain.GroupEndLabel, ctx, b, drain.HavingMap,
            drain.AggOutSorterCur, drain.NAggOrderBy, drain.AggOutSortBase, drain.Sel.OrderBy,
            drain.AggLimitReg, drain.AggOffsetReg, drain.HavingExprMap);
    }

    private static void EmitGroupedSorterAccumulateRow(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;

        foreach (var (ci, fn, na, star, slot) in drain.AggInfoList)
        {
            int actualArgCount = star ? 0 : na;
            int? filterSkip = null;
            if (drain.FilterSlotMap.TryGetValue(ci, out int filterSlot))
            {
                int filterReg = drain.DataRegBase + drain.TotalAggSlots + drain.TotalStoredNonAggSlots
                                + drain.HiddenWrappedArgSlots + filterSlot;
                filterSkip = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, filterReg, filterSkip.Value);
            }

            b.AddOp4Str(Opcode.AggStep, actualArgCount,
                actualArgCount > 0 ? drain.DataRegBase + slot : 0,
                drain.ResultBase + ci, fn);

            if (filterSkip.HasValue)
                b.ResolveLabel(filterSkip.Value);
        }

        foreach (var (ci, slot) in drain.GroupedStoredNonAggInfoList)
            b.AddOp2(Opcode.SCopy, drain.DataRegBase + drain.TotalAggSlots + slot, drain.ResultBase + ci);

        foreach (var (ci, groupKeySlot) in drain.GroupedNonAggGroupKeyMap)
            b.AddOp2(Opcode.SCopy, drain.CurKeyBase + groupKeySlot, drain.ResultBase + ci);

        foreach (var (fn, register) in drain.HiddenHavingAggs)
            b.AddOp4Str(Opcode.AggStep, 0, 0, register, fn);

        foreach (var (fn, argCount, star, argSlot, register, _) in drain.HiddenWrappedAggs)
        {
            int argBase = star
                ? 0
                : drain.DataRegBase + drain.TotalAggSlots + drain.TotalStoredNonAggSlots + argSlot;
            b.AddOp4Str(Opcode.AggStep, argCount, argBase, register, fn);
        }
    }

    private static void EmitGroupedSorterDrain(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;
        var ctx = drain.CompileCtx;

        b.AddOp1(Opcode.SorterSort, drain.GroupSorterCur);
        drain.GroupEndLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, drain.GroupSorterCur, drain.GroupEndLabel);

        drain.PrevKeyBase = ctx.AllocTemp(drain.NGroupBy);
        drain.CurKeyBase = ctx.AllocTemp(drain.NGroupBy);
        drain.FirstRowFlagReg = ctx.AllocTemp();
        drain.DataRegBase = ctx.AllocTemp(Math.Max(drain.TotalDataCols, 1));
        for (int k = 0; k < drain.NGroupBy; k++)
            b.AddOp2(Opcode.Null, 0, drain.PrevKeyBase + k);
        b.AddOp2(Opcode.Integer, 1, drain.FirstRowFlagReg);

        PrepareGroupedSorterDrainState(drain);

        EmitGroupedSorterDrainLoop(drain);

        b.ResolveLabel(drain.GroupEndLabel);
    }

    private static void EmitGroupedSorterDrainLoop(GroupedSorterDrainContext drain)
    {
        var b = drain.Builder;
        var ctx = drain.CompileCtx;

        int grpReadTop = b.Vdbe.NOp;
        b.AddOp3(Opcode.SorterKeys, drain.GroupSorterCur, drain.CurKeyBase, drain.NGroupBy);

        int grpAccLabel = b.MakeLabel();
        b.AddOp2(Opcode.If, drain.FirstRowFlagReg, grpAccLabel);

        int grpChangedLabel = b.MakeLabel();
        for (int k = 0; k < drain.NGroupBy; k++)
            b.AddOp3(Opcode.Ne, drain.CurKeyBase + k, grpChangedLabel, drain.PrevKeyBase + k);
        b.AddOp2(Opcode.Goto, 0, grpAccLabel);

        b.ResolveLabel(grpChangedLabel);
        EmitGroupedSorterFinalResult(drain);

        for (int i = 0; i < drain.NCols; i++)
            b.AddOp2(Opcode.Null, 0, drain.ResultBase + i);

        b.ResolveLabel(grpAccLabel);
        b.AddOp2(Opcode.Integer, 0, drain.FirstRowFlagReg);
        for (int k = 0; k < drain.NGroupBy; k++)
            b.AddOp2(Opcode.SCopy, drain.CurKeyBase + k, drain.PrevKeyBase + k);

        if (drain.TotalDataCols > 0)
            b.AddOp3(Opcode.SorterData, drain.GroupSorterCur, drain.DataRegBase, drain.TotalDataCols);

        EmitGroupedSorterAccumulateRow(drain);

        b.AddOp2(Opcode.SorterNext, drain.GroupSorterCur, grpReadTop);

        EmitGroupedSorterFinalResult(drain);
    }

    private static void EmitAggStepForExpression(
        Expr expr,
        int resultReg,
        CompileContext ctx,
        VdbeBuilder b,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        string funcName = expr.Name ?? "count";
        bool isCountStar = funcName.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                           && expr.Args?.Count == 1
                           && expr.Args[0].Kind == ExprKind.Star;
        int argCount = isCountStar ? 0 : (expr.Args?.Count ?? 0);
        int argBase = argCount > 0 ? ctx.AllocTemp(argCount) : 0;

        for (int i = 0; i < argCount; i++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(expr.Args![i], argBase + i, ctx, columnRegs);
            else
                ExprCompiler.Compile(expr.Args![i], argBase + i, ctx);
        }

        int? filterSkip = null;
        if (expr.Filter != null)
        {
            int filterReg = ctx.AllocTemp();
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(expr.Filter, filterReg, ctx, columnRegs);
            else
                ExprCompiler.Compile(expr.Filter, filterReg, ctx);
            filterSkip = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, filterReg, filterSkip.Value);
        }

        b.AddOp4Str(Opcode.AggStep, argCount, argBase, resultReg, funcName);
        if (filterSkip.HasValue)
            b.ResolveLabel(filterSkip.Value);
    }

    private static void EmitNoGroupAggregateFinalResult(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        int[] noGrpHidRegs,
        HashSet<int> wrappedAggColSet,
        int aggOutSorterCur,
        int nAggOrderBy,
        int aggOutSortBase,
        int aggLimitReg,
        int aggOffsetReg)
    {
        foreach (var (ci, fn, _, _, _) in aggInfoList)
            b.AddOp4Str(Opcode.AggFinal, resultBase + ci, resultBase + ci, 0, fn);

        var noGrpHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var noGrpHavingExprMap = new Dictionary<Expr, int>();
        foreach (var (ciH, _, _, _, _) in aggInfoList)
        {
            AddHavingResultMapping(noGrpHavingMap, noGrpHavingExprMap, resultExprs[ciH].Expression, resultBase + ciH);
            string? alias = resultExprs[ciH].Alias;
            if (!string.IsNullOrEmpty(alias))
                noGrpHavingMap[alias] = resultBase + ciH;
        }

        foreach (var (ciN, _) in nonAggInfoList)
        {
            string? alias = resultExprs[ciN].Alias;
            if (!string.IsNullOrEmpty(alias))
                noGrpHavingMap[alias] = resultBase + ciN;
        }

        if (hiddenWrappedAggs.Count > 0)
        {
            for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
            {
                var (wfn, _, _, _, _, wAggExpr) = hiddenWrappedAggs[wh];
                b.AddOp4Str(Opcode.AggFinal, noGrpHidRegs[wh], noGrpHidRegs[wh], 0, wfn);
                AddHavingResultMapping(noGrpHavingMap, noGrpHavingExprMap, wAggExpr, noGrpHidRegs[wh]);
            }

            var savedMap = ctx.HavingResultMap;
            var savedExprMap = ctx.HavingResultExprMap;
            ctx.HavingResultMap = noGrpHavingMap;
            ctx.HavingResultExprMap = noGrpHavingExprMap;
            foreach (var (ci, _) in nonAggInfoList)
            {
                if (wrappedAggColSet.Contains(ci))
                    ExprCompiler.Compile(resultExprs[ci].Expression!, resultBase + ci, ctx);
            }
            ctx.HavingResultMap = savedMap;
            ctx.HavingResultExprMap = savedExprMap;
        }

        int endLabel = b.MakeLabel();
        EmitHavingAndResult(sel, resultBase, nCols, endLabel, ctx, b, noGrpHavingMap,
            aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy, aggLimitReg, aggOffsetReg, noGrpHavingExprMap);
        b.ResolveLabel(endLabel);
    }

    private static void EmitNoGroupAggregateRowSteps(
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        HashSet<int> wrappedAggColSet,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        int[] noGrpHidRegs,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int i = 0; i < nCols; i++)
        {
            var expr = resultExprs[i].Expression;
            if (IsAggCall(expr))
            {
                EmitAggStepForExpression(expr!, resultBase + i, ctx, b, columnRegs);
            }
            else if (!wrappedAggColSet.Contains(i))
            {
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(expr!, resultBase + i, ctx, columnRegs);
                else
                    ExprCompiler.Compile(expr!, resultBase + i, ctx);
            }
        }

        for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
        {
            var (wfn, wArgCount, wStar, _, _, wAggExpr) = hiddenWrappedAggs[wh];
            int argReg = wStar ? 0 : ctx.AllocTemp(Math.Max(wArgCount, 1));
            if (!wStar && wAggExpr.Args != null)
            {
                for (int j = 0; j < wArgCount && j < wAggExpr.Args.Count; j++)
                {
                    if (columnRegs != null)
                        ExprCompiler.CompileWithColumnCache(wAggExpr.Args[j], argReg + j, ctx, columnRegs);
                    else
                        ExprCompiler.Compile(wAggExpr.Args[j], argReg + j, ctx);
                }
            }
            b.AddOp4Str(Opcode.AggStep, wArgCount, argReg, noGrpHidRegs[wh], wfn);
        }
    }

    private static void EmitNoGroupAggregateVisibleAggSteps(
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int i = 0; i < nCols; i++)
        {
            var expr = resultExprs[i].Expression;
            if (IsAggCall(expr))
                EmitAggStepForExpression(expr!, resultBase + i, ctx, b, columnRegs);
        }
    }

    private sealed class NoGroupAggregateScanContext
    {
        public Expr? EarlyWhere;
        public Expr? SplitLateWhere;
        public Expr? LateWhere;
        public QueryPlan? OuterRowidPlan;
        public int OuterRowidKeyReg = -1;
        public int OuterRowidUpperReg = -1;
        public TableInfo? OuterTableInfo;
        public Dictionary<(int Cursor, int Column), int>? ColumnRegs;
        public readonly List<int> LoopTops = [];
    }

    private sealed class NoGroupAggregateJoinSetupContext
    {
        public NoGroupAggregateScanContext Scan = null!;
        public List<(int cursor, int endLabel)> CursorMap = [];
        public int[] MatchedRegs = [];
        public Expr?[] RowidProbeExpr = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] IdxProbeCursor = [];
        public int[] IdxProbeKeyReg = [];
        public int[] IdxProbeKeyCols = [];
        public Dictionary<int, (string funcName, List<Expr> args, int argReg)> TvfJoinInfo = [];
    }

    private static NoGroupAggregateScanContext CreateNoGroupAggregateScanContext(
        Select sel,
        DatabaseSchema schema,
        CompileContext ctx,
        bool caseSensitiveLike,
        List<(int cursor, int endLabel)> cursorMap,
        int[] matchedRegs)
    {
        var scan = new NoGroupAggregateScanContext
        {
            SplitLateWhere = sel.Where,
            LateWhere = sel.Where
        };

        if (sel.Where != null && cursorMap.Count > 1)
            SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out scan.EarlyWhere, out scan.SplitLateWhere);

        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            if (ctx.Tables[i].Cursor == cursorMap[0].cursor)
            {
                scan.OuterTableInfo = ctx.Tables[i].Table;
                break;
            }
        }

        if (cursorMap.Count > 1 &&
            matchedRegs.All(r => r < 0) &&
            TryPlanOuterRowidScan(scan.EarlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterRowidScan))
        {
            scan.OuterRowidPlan = plannedOuterRowidScan;
            scan.EarlyWhere = RemovePlannedAccessTerms(scan.EarlyWhere, scan.OuterRowidPlan);
            scan.LateWhere = RemovePlannedAccessTerms(scan.SplitLateWhere, scan.OuterRowidPlan);
            scan.OuterRowidKeyReg = ctx.AllocTemp();
            if (scan.OuterRowidPlan.Type == QueryPlan.PlanType.RowidRange && scan.OuterRowidPlan.UpperBound != null)
                scan.OuterRowidUpperReg = ctx.AllocTemp();
        }

        return scan;
    }

    private static void EmitNoGroupAggregateOuterScanStart(
        NoGroupAggregateScanContext scan,
        List<(int cursor, int endLabel)> cursorMap,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (scan.OuterRowidPlan != null)
        {
            if (scan.OuterRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
            {
                ExprCompiler.Compile(scan.OuterRowidPlan.EqualityTerm!.Value.ValueExpr, scan.OuterRowidKeyReg, ctx);
                b.AddOp2(Opcode.IsNull, scan.OuterRowidKeyReg, cursorMap[0].endLabel);
                b.AddOp4Int(Opcode.SeekGE, cursorMap[0].cursor, cursorMap[0].endLabel, scan.OuterRowidKeyReg, 1);
            }
            else
            {
                if (scan.OuterRowidPlan.LowerBound != null)
                {
                    ExprCompiler.Compile(scan.OuterRowidPlan.LowerBound.Value.ValueExpr, scan.OuterRowidKeyReg, ctx);
                    b.AddOp2(Opcode.IsNull, scan.OuterRowidKeyReg, cursorMap[0].endLabel);
                    var seekOp = scan.OuterRowidPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                    b.AddOp4Int(seekOp, cursorMap[0].cursor, cursorMap[0].endLabel, scan.OuterRowidKeyReg, 1);
                }
                else
                {
                    b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                }

                if (scan.OuterRowidPlan.UpperBound != null)
                {
                    ExprCompiler.Compile(scan.OuterRowidPlan.UpperBound.Value.ValueExpr, scan.OuterRowidUpperReg, ctx);
                    b.AddOp2(Opcode.IsNull, scan.OuterRowidUpperReg, cursorMap[0].endLabel);
                }
            }
        }
        else
        {
            b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
        }

        scan.LoopTops.Add(b.Vdbe.NOp);
        if (scan.OuterRowidPlan != null)
        {
            int currentOuterRowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Rowid, cursorMap[0].cursor, currentOuterRowidReg);
            scan.ColumnRegs ??= new Dictionary<(int Cursor, int Column), int>(1);
            SeedRowidColumnCache(scan.ColumnRegs, scan.OuterTableInfo, cursorMap[0].cursor, currentOuterRowidReg);
            if (scan.OuterRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
            {
                b.AddOp3(Opcode.Gt, currentOuterRowidReg, cursorMap[0].endLabel, scan.OuterRowidKeyReg);
            }
            else if (scan.OuterRowidPlan.UpperBound != null)
            {
                var stopOp = scan.OuterRowidPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                b.AddOp3(stopOp, currentOuterRowidReg, cursorMap[0].endLabel, scan.OuterRowidUpperReg);
            }
        }
    }

    private static void PrepareNoGroupAggregateJoinInputs(
        NoGroupAggregateJoinSetupContext setup,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        var cursorMap = setup.CursorMap;
        if (cursorMap.Count == 0)
            return;

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (setup.IndexProbe[i] == null)
                continue;

            setup.IdxProbeCursor[i] = cursorCount++;
            b.AllocCursor(setup.IdxProbeCursor[i] + 1);
            b.AddOp4Str(Opcode.OpenIndex, setup.IdxProbeCursor[i], 0, 0, setup.IndexProbe[i]!.Value.IndexName);
            setup.IdxProbeKeyCols[i] = Math.Max(1, setup.IndexProbe[i]!.Value.KeyColumnCount);
            setup.IdxProbeKeyReg[i] = ctx.AllocTemp(setup.IdxProbeKeyCols[i]);
        }

        EmitNoGroupAggregateOuterScanStart(setup.Scan, cursorMap, ctx, b);

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (setup.MatchedRegs[i] >= 0)
                b.AddOp2(Opcode.Integer, 0, setup.MatchedRegs[i]);

            if (setup.TvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvfJoin))
            {
                for (int argIndex = 0; argIndex < tvfJoin.args.Count; argIndex++)
                    ExprCompiler.Compile(tvfJoin.args[argIndex], tvfJoin.argReg + argIndex, ctx);
                if (tvfJoin.args.Count == 0)
                    b.AddOp2(Opcode.Null, 0, tvfJoin.argReg);
                b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvfJoin.argReg, tvfJoin.args.Count, tvfJoin.funcName);
            }

            if (setup.RowidProbeExpr[i] != null)
            {
                setup.Scan.LoopTops.Add(-1);
            }
            else if (setup.IndexProbe[i] != null)
            {
                CompileIndexProbeKey(setup.IndexProbe[i]!.Value, setup.IdxProbeKeyReg[i], ctx, setup.Scan.ColumnRegs);
                if (setup.MatchedRegs[i] >= 0)
                {
                    for (int keyCol = 0; keyCol < setup.IdxProbeKeyCols[i]; keyCol++)
                        b.AddOp2(Opcode.IsNull, setup.IdxProbeKeyReg[i] + keyCol, cursorMap[i].endLabel);
                }

                b.AddOp4Int(Opcode.SeekGE, setup.IdxProbeCursor[i], cursorMap[i].endLabel,
                    setup.IdxProbeKeyReg[i], setup.IdxProbeKeyCols[i]);
                setup.Scan.LoopTops.Add(b.Vdbe.NOp);
            }
            else
            {
                b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                setup.Scan.LoopTops.Add(b.Vdbe.NOp);
            }
        }
    }

    private static void EmitNoGroupAggregatePredicates(
        Select sel,
        NoGroupAggregateScanContext scan,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        List<(int cursor, int endLabel)> cursorMap,
        Expr?[] joinOnConds,
        Expr?[] rowidProbeExpr,
        IndexJoinProbe?[] indexProbe,
        int[] matchedRegs,
        int[] idxProbeCursor,
        int[] idxProbeKeyReg,
        int[] idxProbeKeyCols,
        TableInfo?[] innerTableInfo,
        IndexInfo?[] innerIndexInfo,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b)
    {
        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (joinOnConds[i] == null)
            {
                if (matchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                continue;
            }

            if (rowidProbeExpr[i] != null)
            {
                int rowidReg = ctx.AllocTemp();
                if (scan.ColumnRegs != null)
                    ExprCompiler.CompileWithColumnCache(rowidProbeExpr[i]!, rowidReg, ctx, scan.ColumnRegs);
                else
                    ExprCompiler.Compile(rowidProbeExpr[i]!, rowidReg, ctx);

                b.AddOp2(Opcode.MustBeInt, rowidReg, skipLabel);
                int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidReg);
                if (InnerCursorUnusedAfterPlanning(scan.LateWhere, sel.GroupBy, sel.Having, sel.OrderBy,
                        resultExprs, aggInfoList, nonAggInfoList, cursorMap[i].cursor, ctx))
                    b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
                else
                    b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfo[i]);
                continue;
            }

            if (indexProbe[i] != null)
            {
                b.AddOp4Int(Opcode.IdxGT, idxProbeCursor[i], cursorMap[i].endLabel, idxProbeKeyReg[i], idxProbeKeyCols[i]);
                int rowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, idxProbeCursor[i], rowidReg);
                int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidReg);
                b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfo[i], innerIndexInfo[i]);

                if (indexProbe[i]!.Value.Residual != null)
                {
                    int residualReg = ctx.AllocTemp();
                    if (scan.ColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(indexProbe[i]!.Value.Residual!, residualReg, ctx, scan.ColumnRegs);
                    else
                        ExprCompiler.Compile(indexProbe[i]!.Value.Residual!, residualReg, ctx);
                    b.AddOp2(Opcode.IfNot, residualReg, skipLabel);
                }

                if (matchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                continue;
            }

            int condReg = ctx.AllocTemp();
            if (scan.ColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(joinOnConds[i]!, condReg, ctx, scan.ColumnRegs);
            else
                ExprCompiler.Compile(joinOnConds[i]!, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipLabel);
            if (matchedRegs[i] >= 0)
                b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
        }

        if (scan.LateWhere != null)
        {
            int condReg = ctx.AllocTemp();
            if (scan.ColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(scan.LateWhere, condReg, ctx, scan.ColumnRegs);
            else
                ExprCompiler.Compile(scan.LateWhere, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipLabel);
        }
    }

    private static void EmitNoGroupAggregateLoopAdvance(
        NoGroupAggregateScanContext scan,
        Select sel,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        List<(int cursor, int endLabel)> cursorMap,
        Expr?[] joinOnConds,
        int[] matchedRegs,
        IndexJoinProbe?[] indexProbe,
        int[] idxProbeCursor,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b)
    {
        b.ResolveLabel(skipLabel);

        for (int i = cursorMap.Count - 1; i >= 0; i--)
        {
            var (cursor, endLabel) = cursorMap[i];
            if (i > 0 && scan.LoopTops[i] < 0)
            {
                b.ResolveLabel(endLabel);
                continue;
            }

            int nextCursor = (i > 0 && indexProbe[i] != null) ? idxProbeCursor[i] : cursor;
            b.AddOp2(Opcode.Next, nextCursor, scan.LoopTops[i]);
            b.ResolveLabel(endLabel);

            if (i > 0 && matchedRegs[i] >= 0)
            {
                int afterNull = b.MakeLabel();
                b.AddOp2(Opcode.If, matchedRegs[i], afterNull);
                b.AddOp2(Opcode.NullRow, cursor, 0);
                EmitNoGroupAggregateVisibleAggSteps(b, ctx, resultExprs, resultBase, nCols);
                b.ResolveLabel(afterNull);
            }
        }

        for (int i = 1; i < cursorMap.Count; i++)
        {
            var fi = sel.From[i];
            if ((fi.Join & JoinType.Full) == 0)
                continue;

            int leftCursor = cursorMap[i - 1].cursor;
            int rightCursor = cursorMap[i].cursor;
            EmitLegacyFullOuterUnmatchedRows(leftCursor, rightCursor, joinOnConds[i], ctx, b, () =>
            {
                EmitNoGroupAggregateVisibleAggSteps(b, ctx, resultExprs, resultBase, nCols);
            });
        }
    }

    private static GroupAggSpec BuildGroupAggSpec(
        int stateId,
        int nGroupBy,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns)
    {
        var argSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        int nextArgSlot = 0;
        var funcs = new GroupAggFuncSpec[aggInfoList.Count];

        for (int i = 0; i < aggInfoList.Count; i++)
        {
            var ai = aggInfoList[i];
            int actualNA = ai.star ? 0 : ai.na;
            int argOffset = 0;
            if (actualNA == 1)
            {
                string argKey = StatementSerializer.ExprToSql(resultExprs[ai.ci].Expression!.Args![0]);
                if (!argSlots.TryGetValue(argKey, out argOffset))
                {
                    argOffset = nextArgSlot++;
                    argSlots[argKey] = argOffset;
                }
            }
            else if (actualNA > 1)
            {
                argOffset = nextArgSlot;
                nextArgSlot += actualNA;
            }

            funcs[i] = new GroupAggFuncSpec
            {
                FunctionName = ai.fn,
                ArgCount = actualNA,
                ArgOffset = argOffset,
                ResultColumnIndex = ai.ci
            };
        }

        return new GroupAggSpec
        {
            StateId = stateId,
            KeyCount = nGroupBy,
            ArgSlotCount = nextArgSlot,
            Functions = funcs,
            GroupKeyResultColumns = groupKeyResultColumns
        };
    }

    private static void EmitGroupAggResults(
        Select sel,
        int resultBase,
        int nCols,
        int groupAggStateId,
        CompileContext ctx,
        VdbeBuilder b,
        GroupAggSpec groupAggSpec,
        Dictionary<string, int> havingMap,
        int aggOutSorterCur = -1,
        int nAggOrderBy = 0,
        int aggOutSortBase = -1,
        List<OrderByItem>? orderBy = null,
        int limitReg = -1,
        int offsetReg = -1,
        Dictionary<Expr, int>? havingExprMap = null)
    {
        int hashEndLabel = b.MakeLabel();
        b.AddOp2(Opcode.GroupAggRewind, groupAggStateId, hashEndLabel);
        int hashReadTop = b.Vdbe.NOp;
        for (int i = 0; i < nCols; i++)
            b.AddOp2(Opcode.Null, 0, resultBase + i);
        b.AddOp4(Opcode.GroupAggLoad, groupAggStateId, resultBase, 0,
            new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
        EmitHavingAndResult(sel, resultBase, nCols, hashEndLabel, ctx, b, havingMap,
            aggOutSorterCur, nAggOrderBy, aggOutSortBase, orderBy, limitReg, offsetReg, havingExprMap);
        b.AddOp2(Opcode.GroupAggNext, groupAggStateId, hashReadTop);
        b.ResolveLabel(hashEndLabel);
    }

    internal static string? ExprLiteralString(Expr e)
    {
        if (e.Kind == ExprKind.Lit_String) return e.StrVal;
        if (e.Kind == ExprKind.Column) return e.Name;
        if (e.Kind == ExprKind.Lit_Int) return e.IntVal.ToString();
        return null;
    }

    internal static long? ExprLiteralInt(Expr e)
    {
        if (e.Kind == ExprKind.Lit_Int) return e.IntVal;
        if (e.Kind == ExprKind.Lit_String && long.TryParse(e.StrVal, out var v)) return v;
        if (e.Kind == ExprKind.Column && long.TryParse(e.Name, out var v2)) return v2;
        return null;
    }

    internal static List<ResultColumn> ExpandResultColumns(
        List<ResultColumn> cols, CompileContext ctx)
    {
        var result = new List<ResultColumn>();
        foreach (var rc in cols)
        {
            if (rc.IsStar)
            {

                foreach (var (_, table, _) in ctx.Tables)
                    foreach (var col in table.Columns)
                        result.Add(new ResultColumn
                        {
                            Expression = new Expr { Kind = ExprKind.Column, Name = col.Name },
                            Alias = col.Name,
                        });

                if (ctx.Tables.Count == 0)
                    result.Add(rc);
            }
            else if (rc.TableStar != null)
            {
                var entry = ctx.Tables.Find(t =>
                    string.Equals(t.Alias, rc.TableStar, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.Table.Name, rc.TableStar, StringComparison.OrdinalIgnoreCase));
                if (entry != default)
                    foreach (var col in entry.Table.Columns)
                        result.Add(new ResultColumn
                        {
                            Expression = new Expr { Kind = ExprKind.Column, TableName = rc.TableStar, Name = col.Name },
                            Alias = col.Name,
                        });
                else
                    result.Add(rc);
            }
            else
            {
                result.Add(rc);
            }
        }

        if (result.Count == 0)
            result.Add(new ResultColumn { Expression = new Expr { Kind = ExprKind.Lit_Null } });
        return result;
    }

    private static string? ExprToName(Expr? e)
    {
        if (e == null) return null;
        return e.Kind switch
        {
            ExprKind.Column => e.Name,
            ExprKind.Function => e.Name,
            ExprKind.Rowid => "rowid",
            ExprKind.Variable => e.VarName ?? $"?{e.VarNumber}",
            _ => null,
        };
    }


    private static void ResolveOrderByAliases(List<OrderByItem>? orderBy, List<ResultColumn> resultExprs)
    {
        if (orderBy == null) return;
        for (int k = 0; k < orderBy.Count; k++)
        {
            var oi = orderBy[k];
            if (oi.Expr.Kind == ExprKind.Lit_Int)
            {
                long ordinal = oi.Expr.IntVal;
                if (ordinal >= 1 && ordinal <= resultExprs.Count && resultExprs[(int)ordinal - 1].Expression != null)
                    oi.Expr = resultExprs[(int)ordinal - 1].Expression!;
                continue;
            }

            if (oi.Expr.Kind != ExprKind.Column || oi.Expr.TableName != null) continue;
            string name = oi.Expr.Name ?? "";
            for (int i = 0; i < resultExprs.Count; i++)
            {
                var rc = resultExprs[i];
                if (rc.Alias != null && string.Equals(rc.Alias, name, StringComparison.OrdinalIgnoreCase)
                    && rc.Expression != null)
                {
                    oi.Expr = rc.Expression;
                    break;
                }
            }
        }
    }

    private static bool AggregateOrderByMatchesGroupBy(List<Expr>? groupBy, List<OrderByItem>? orderBy)
    {
        if (groupBy == null || orderBy == null || groupBy.Count == 0 || orderBy.Count == 0 || orderBy.Count > groupBy.Count)
            return false;

        for (int i = 0; i < orderBy.Count; i++)
        {
            if (orderBy[i].Desc)
                return false;

            if (!string.Equals(
                    StatementSerializer.ExprToSql(orderBy[i].Expr),
                    StatementSerializer.ExprToSql(groupBy[i]),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void ResolveGroupByOrdinals(List<Expr>? groupBy, List<ResultColumn> resultExprs)
    {
        if (groupBy == null) return;
        for (int i = 0; i < groupBy.Count; i++)
        {
            var expr = groupBy[i];
            if (expr.Kind != ExprKind.Lit_Int)
                continue;

            long ordinal = expr.IntVal;
            if (ordinal < 1 || ordinal > resultExprs.Count)
                continue;

            var resultExpr = resultExprs[(int)ordinal - 1].Expression;
            if (resultExpr != null)
                groupBy[i] = resultExpr;
        }
    }



    internal static void EmitReturningFromRegs(
        List<ResultColumn> returning,
        int baseReg, int nCols,
        int rowidReg,
        TableInfo? table,
        CompileContext ctx,
        VdbeBuilder b)
    {
        int nRet = returning.Count;
        int retBase = ctx.AllocTemp(nRet);
        for (int ri = 0; ri < nRet; ri++)
        {
            var rc = returning[ri];
            if (rc.IsStar)
            {

                for (int ci = 0; ci < nCols && ri + ci < nRet; ci++)
                    b.AddOp2(Opcode.SCopy, baseReg + ci, retBase + ri + ci);
                break;
            }
            else if (rc.Expression != null)
            {

                bool placed = false;
                if (rc.Expression.Kind == ExprKind.Column && table != null)
                {
                    int colIdx = table.ColumnIndex(rc.Expression.Name ?? "");
                    if (colIdx >= 0 && colIdx < nCols)
                    {
                        b.AddOp2(Opcode.SCopy, baseReg + colIdx, retBase + ri);
                        placed = true;
                    }
                }
                if (!placed)
                    ExprCompiler.Compile(rc.Expression, retBase + ri, ctx);
            }
        }
        b.AddOp3(Opcode.ResultRow, retBase, nRet, 0);
    }


    internal static bool ExprReferencesColumn(Expr? e, string colName)
    {
        if (e == null) return false;
        if (e.Kind == ExprKind.Column &&
            string.Equals(e.Name, colName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (e.LeftExpr != null && ExprReferencesColumn(e.LeftExpr, colName)) return true;
        if (e.Args != null)
            foreach (var a in e.Args)
                if (ExprReferencesColumn(a, colName)) return true;
        return false;
    }




    internal static List<WhereTerm> CollectWhereTerms(Expr? where) => QueryPlanningHelpers.CollectWhereTerms(where);
    private static bool IsLiteralOrParam(Expr e) => QueryPlanningHelpers.IsLiteralOrParam(e);
    internal static bool IsIntegerPrimaryKey(ColumnInfo col) => QueryPlanningHelpers.IsIntegerPrimaryKey(col);
    private static bool ExprRefsOnlyOuterCursors(Expr? e, int innerCursor, CompileContext ctx) => QueryPlanningHelpers.ExprRefsOnlyOuterCursors(e, innerCursor, ctx);
    private static Expr? TryGetRowidJoinProbe(Expr? joinOn, int innerCursor, TableInfo? innerTable, CompileContext ctx) => QueryPlanningHelpers.TryGetRowidJoinProbe(joinOn, innerCursor, innerTable, ctx);

    internal static WhereTerm? TryExtractOrAsInList(Expr? where)
    {
        if (where == null) return null;
        var leaves = new List<Expr>();
        CollectOrLeaves(where, leaves);
        if (leaves.Count < 2) return null;

        string? colName = null;
        string tableAlias = "";
        var values = new List<Expr>();
        foreach (var leaf in leaves)
        {
            if (leaf.Kind != ExprKind.Binary || leaf.Name != "=") return null;
            var lhs2 = leaf.Args?.Count > 0 ? leaf.Args[0] : null;
            var rhs2 = leaf.Args?.Count > 1 ? leaf.Args[1] : null;
            if (lhs2 == null || rhs2 == null) return null;

            Expr colExpr; Expr valExpr;
            if (lhs2.Kind == ExprKind.Column && IsLiteralOrParam(rhs2)) { colExpr = lhs2; valExpr = rhs2; }
            else if (rhs2.Kind == ExprKind.Column && IsLiteralOrParam(lhs2)) { colExpr = rhs2; valExpr = lhs2; }
            else return null;

            var cname = colExpr.Name ?? "";
            var calias = colExpr.TableName ?? "";
            if (colName == null) { colName = cname; tableAlias = calias; }
            else if (!string.Equals(colName, cname, StringComparison.OrdinalIgnoreCase)
                  || !string.Equals(tableAlias, calias, StringComparison.OrdinalIgnoreCase)) return null;
            values.Add(valExpr);
        }
        if (colName == null || values.Count < 2) return null;

        var colRef = new Expr { Kind = ExprKind.Column, Name = colName, TableName = tableAlias == "" ? null : tableAlias };
        var inArgs = new List<Expr> { colRef };
        inArgs.AddRange(values);
        var inExpr = new Expr { Kind = ExprKind.In_List, Args = inArgs };
        return new WhereTerm { ColName = colName, TableAlias = tableAlias, Op = "IN", ValueExpr = inExpr };
    }

    private static void CollectOrLeaves(Expr e, List<Expr> result)
    {
        if (e.Kind == ExprKind.Binary && string.Equals(e.Name, "OR", StringComparison.OrdinalIgnoreCase))
        {
            if (e.Args?.Count > 0) CollectOrLeaves(e.Args[0], result);
            if (e.Args?.Count > 1) CollectOrLeaves(e.Args[1], result);
        }
        else
        {
            result.Add(e);
        }
    }




    private static IndexJoinProbe? TryGetIndexJoinProbe(
        Expr? joinOn, int innerCursor, TableInfo? innerTable,
        CompileContext ctx, DatabaseSchema schema)
    {
        if (joinOn == null) return null;
        if (innerTable == null) return null;
        if (innerTable.RootPage <= 0) return null;
        if (innerTable.IsFts5 || innerTable.IsRTree || innerTable.IsFts5Vocab) return null;

        var conjuncts = new List<Expr>();
        void Flatten(Expr e)
        {
            if (e.Kind == ExprKind.Binary && string.Equals(e.Name, "AND", StringComparison.OrdinalIgnoreCase)
                && e.Args != null && e.Args.Count == 2)
            {
                Flatten(e.Args[0]);
                Flatten(e.Args[1]);
            }
            else conjuncts.Add(e);
        }
        Flatten(joinOn);

        bool TryInnerCol(Expr e, out string? colName)
        {
            colName = null;
            if (e.Kind != ExprKind.Column) return false;
            var (cur, _, ci) = ctx.ResolveColumnFull(e.TableName, e.Name ?? "");
            if (cur != innerCursor) return false;
            if (ci == null) return false;
            if (IsIntegerPrimaryKey(ci)) return false;
            colName = ci.Name;
            return true;
        }


        var eqMap = new Dictionary<string, (int ConjunctIdx, Expr OuterExpr)>(StringComparer.OrdinalIgnoreCase);
        var usedConjuncts = new HashSet<int>();

        for (int ci = 0; ci < conjuncts.Count; ci++)
        {
            var cj = conjuncts[ci];
            if (cj.Kind != ExprKind.Binary || cj.Name != "="
                || cj.Args == null || cj.Args.Count != 2) continue;

            var L = cj.Args[0];
            var R = cj.Args[1];
            string? innerColName;
            Expr? outerExpr = null;
            if (TryInnerCol(L, out innerColName) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx))
                outerExpr = R;
            else if (TryInnerCol(R, out innerColName) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx))
                outerExpr = L;
            else
                continue;

            eqMap[innerColName!] = (ci, outerExpr);
        }

        if (eqMap.Count == 0) return null;


        IndexJoinProbe? bestProbe = null;
        int bestMatchCount = 0;

        foreach (var idx in schema.IndexesForTable(innerTable.Name))
        {
            if (idx.Columns.Count == 0) continue;
            if (idx.WhereExpr != null) continue;
            if (idx.ColumnExprs.Count > 0 && idx.ColumnExprs[0] != null) continue;


            int matchCount = 0;
            var matchedConjuncts = new List<int>();
            var matchedExprs = new List<Expr>();

            for (int i = 0; i < idx.Columns.Count; i++)
            {
                if (eqMap.TryGetValue(idx.Columns[i], out var entry))
                {
                    var (conjIdx, outerExpr) = entry;
                    matchCount++;
                    matchedConjuncts.Add(conjIdx);
                    matchedExprs.Add(outerExpr);
                }
                else
                {
                    break;
                }
            }

            if (matchCount > 0 && matchCount > bestMatchCount)
            {

                Expr? residual = null;
                for (int rj = 0; rj < conjuncts.Count; rj++)
                {
                    if (!matchedConjuncts.Contains(rj))
                    {
                        var cc = conjuncts[rj];
                        residual = residual == null ? cc : new Expr
                        {
                            Kind = ExprKind.Binary,
                            Name = "AND",
                            Args = new List<Expr> { residual, cc }
                        };
                    }
                }

                bestProbe = new IndexJoinProbe
                {
                    IndexName = idx.Name,
                    OuterKeyExpr = matchedExprs[0],
                    OuterKeyExprs = matchedExprs,
                    KeyColumnCount = matchCount,
                    Residual = residual
                };
                bestMatchCount = matchCount;
            }
        }

        return bestProbe;
    }

    private static (Expr InnerKey, Expr OuterKey)? TryGetHashJoinKey(
        Expr? joinOn, int innerCursor, CompileContext ctx)
    {
        if (joinOn == null) return null;

        var conjuncts = new List<Expr>();
        void Flatten(Expr e)
        {
            if (e.Kind == ExprKind.Binary && string.Equals(e.Name, "AND", StringComparison.OrdinalIgnoreCase)
                && e.Args != null && e.Args.Count == 2)
            { Flatten(e.Args[0]); Flatten(e.Args[1]); }
            else conjuncts.Add(e);
        }
        Flatten(joinOn);

        bool TryInnerCol(Expr e, out Expr? col)
        {
            col = null;
            if (e.Kind != ExprKind.Column) return false;
            var (cur, _, ci) = ctx.ResolveColumnFull(e.TableName, e.Name ?? "");
            if (cur != innerCursor) return false;
            if (ci == null) return false;
            if (IsIntegerPrimaryKey(ci)) return false; // rowid probe is better
            col = e;
            return true;
        }

        foreach (var cj in conjuncts)
        {
            if (cj.Kind != ExprKind.Binary || cj.Name != "="
                || cj.Args == null || cj.Args.Count != 2) continue;
            var L = cj.Args[0];
            var R = cj.Args[1];
            if (TryInnerCol(L, out var innerExpr) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx))
                return (innerExpr!, R);
            if (TryInnerCol(R, out innerExpr) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx))
                return (innerExpr!, L);
        }
        return null;
    }

    private static bool ShouldUseRowidPayloadCache(IndexInfo? innerIndex)
        => innerIndex?.Statistics?.RowCount is > 0 and <= 512;

    private static bool ShouldUseRowidPayloadCache(TableInfo? innerTable)
        => innerTable != null &&
           GlobalConfig.Instance.Statistics.GetTableStatistics(innerTable.Name)?.RowCount is > 0 and <= 512;

    private static ushort RowidPayloadCacheMode(TableInfo? innerTable, IndexInfo? innerIndex = null)
        => ShouldUseRowidPayloadCache(innerTable) || ShouldUseRowidPayloadCache(innerIndex)
            ? NotExistsPayloadCache
            : NotExistsPayloadCacheOnRepeat;

    private static void SeedRowidColumnCache(
        Dictionary<(int Cursor, int Column), int> columnRegs,
        TableInfo? table,
        int cursor,
        int rowidReg)
    {
        if (table == null || rowidReg < 0)
            return;

        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (IsIntegerPrimaryKey(table.Columns[i]))
            {
                columnRegs[(cursor, i)] = rowidReg;
                return;
            }
        }
    }

    private static bool TryGetSimpleColumnIndex(
        Expr? expr,
        int cursor,
        TableInfo? table,
        CompileContext ctx,
        out int columnIndex)
    {
        columnIndex = -1;
        if (expr?.Kind != ExprKind.Column || expr.Name == null || table == null)
            return false;

        var (resolvedCursor, _, column) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
        if (resolvedCursor != cursor || column == null)
            return false;

        columnIndex = table.Columns.IndexOf(column);
        return columnIndex >= 0;
    }

    private static bool TryGetFastRowidJoinSumColumns(
        List<ResultColumn> resultExprs,
        Expr? rowidProbeExpr,
        int outerCursor,
        TableInfo? outerTable,
        int innerCursor,
        Expr? lateWhere,
        Expr? having,
        List<(int ColIndex, string Func, int NArg, bool Star, int Slot)> aggInfoList,
        int nonAggCount,
        CompileContext ctx,
        out int joinColumn,
        out int sumColumn)
    {
        joinColumn = -1;
        sumColumn = -1;
        if (lateWhere != null || having != null || resultExprs.Count != 1 ||
            aggInfoList.Count != 1 || nonAggCount != 0)
            return false;

        var (resultColumn, funcName, nArg, star, _) = aggInfoList[0];
        if (resultColumn != 0 || star || nArg != 1 ||
            !string.Equals(funcName, "sum", StringComparison.OrdinalIgnoreCase))
            return false;

        var sumExpr = resultExprs[0].Expression;
        if (sumExpr?.Args == null || sumExpr.Args.Count != 1 || sumExpr.Filter != null)
            return false;

        if (!TryGetSimpleColumnIndex(rowidProbeExpr, outerCursor, outerTable, ctx, out joinColumn))
            return false;
        if (!TryGetSimpleColumnIndex(sumExpr.Args[0], outerCursor, outerTable, ctx, out sumColumn))
            return false;

        return joinColumn != sumColumn || joinColumn >= 0;
    }

    private static bool TryGetFastRowidJoinGroupLabelCountSumColumns(
        List<ResultColumn> resultExprs,
        List<Expr>? groupBy,
        Expr? rowidProbeExpr,
        int outerCursor,
        TableInfo? outerTable,
        int innerCursor,
        TableInfo? innerTable,
        Expr? lateWhere,
        Expr? having,
        List<(int ColIndex, string Func, int NArg, bool Star, int Slot)> aggInfoList,
        int nonAggCount,
        CompileContext ctx,
        out int joinColumn,
        out int sumColumn,
        out int labelColumn)
    {
        joinColumn = -1;
        sumColumn = -1;
        labelColumn = -1;

        if (lateWhere != null ||
            having != null ||
            resultExprs.Count != 3 ||
            groupBy == null ||
            groupBy.Count != 1 ||
            aggInfoList.Count != 2 ||
            nonAggCount != 1)
        {
            return false;
        }

        var groupResultExpr = resultExprs[0].Expression;
        if (groupResultExpr?.Kind != ExprKind.Column ||
            groupBy[0].Kind != ExprKind.Column ||
            !string.Equals(groupResultExpr.Name, groupBy[0].Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool hasCount = false;
        bool hasSum = false;
        foreach (var (resultColumn, funcName, nArg, star, _) in aggInfoList)
        {
            if (resultColumn == 1 &&
                star &&
                nArg == 0 &&
                string.Equals(funcName, "count", StringComparison.OrdinalIgnoreCase))
            {
                hasCount = true;
                continue;
            }

            if (resultColumn == 2 &&
                !star &&
                nArg == 1 &&
                string.Equals(funcName, "sum", StringComparison.OrdinalIgnoreCase))
            {
                var sumExpr = resultExprs[2].Expression;
                if (sumExpr?.Args == null || sumExpr.Args.Count != 1 || sumExpr.Filter != null)
                    return false;
                if (!TryGetSimpleColumnIndex(sumExpr.Args[0], outerCursor, outerTable, ctx, out sumColumn))
                    return false;
                hasSum = true;
                continue;
            }

            return false;
        }

        if (!hasCount || !hasSum)
            return false;

        if (!TryGetSimpleColumnIndex(rowidProbeExpr, outerCursor, outerTable, ctx, out joinColumn))
            return false;
        if (!TryGetSimpleColumnIndex(groupBy[0], innerCursor, innerTable, ctx, out labelColumn))
            return false;

        return true;
    }

    internal static QueryPlan SelectQueryPlan(
        List<WhereTerm> terms,
        string alias,
        TableInfo ti,
        DatabaseSchema schema,
        bool caseSensitiveLike = false)
        => AccessPathPlanner.Plan(terms, alias, ti, schema, caseSensitiveLike);

    private static string? IncrementString(string s)
    {
        if (s.Length == 0) return null;
        var chars = s.ToCharArray();
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i]++;
                return new string(chars, 0, i + 1);
            }
        }
        return null;
    }

    private static Expr? BuildJoinCondExpr(FromItem fi)
    {
        Expr? result = fi.JoinOn;
        if (fi.JoinUsing != null)
        {
            foreach (var col in fi.JoinUsing)
            {
                var lhs = new Expr { Kind = ExprKind.Column, Name = col };
                var rhs = new Expr { Kind = ExprKind.Column, Name = col };
                var eq = new Expr { Kind = ExprKind.Binary, Name = "=", Args = new List<Expr> { lhs, rhs } };
                result = result == null ? eq
                    : new Expr { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { result, eq } };
            }
        }
        return result;
    }



    internal static int ResolveCompoundOrderByCol(Expr obExpr, List<ResultColumn> cols)
    {
        if (obExpr.Kind == ExprKind.Lit_Int)
            return (int)obExpr.IntVal - 1;
        if (obExpr.Kind == ExprKind.Column)
        {
            for (int ci = 0; ci < cols.Count; ci++)
            {
                var rc = cols[ci];
                if (rc.Alias != null && string.Equals(rc.Alias, obExpr.Name, StringComparison.OrdinalIgnoreCase))
                    return ci;
                if (rc.Expression?.Kind == ExprKind.Column &&
                    string.Equals(rc.Expression.Name, obExpr.Name, StringComparison.OrdinalIgnoreCase))
                    return ci;
            }
        }
        return -1;
    }

    internal static bool TryUseIndexForSingleColumnOrder(
        IndexInfo index,
        List<OrderByItem>? orderBy,
        bool withTies,
        bool distinct,
        out bool reverseScan)
    {
        reverseScan = false;
        if (withTies || distinct)
            return false;
        if (orderBy == null || orderBy.Count != 1)
            return false;
        if (index.Columns.Count == 0)
            return false;
        if (index.ColumnExprs.Count > 0 && index.ColumnExprs[0] != null)
            return false;

        var expr = orderBy[0].Expr;
        if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
            return false;
        if (!string.Equals(index.Columns[0], expr.Name, StringComparison.OrdinalIgnoreCase))
            return false;

        bool indexDesc = index.Descending.Count > 0 && index.Descending[0];
        reverseScan = indexDesc != orderBy[0].Desc;
        return true;
    }

    internal static bool TryUseIndexForEqualityPrefixOrder(
        IndexInfo index,
        QueryPlan plan,
        List<OrderByItem>? orderBy,
        bool withTies,
        bool distinct,
        out bool reverseScan)
    {
        reverseScan = false;
        if (withTies || distinct || orderBy == null || orderBy.Count == 0)
            return false;
        if (plan.Type != QueryPlan.PlanType.IndexEquality || plan.IndexPrefixTerms == null)
            return false;

        int prefixCount = plan.IndexPrefixTerms.Count;
        if (prefixCount <= 0 || index.Columns.Count < prefixCount + orderBy.Count)
            return false;

        bool? reverse = null;
        for (int i = 0; i < orderBy.Count; i++)
        {
            var expr = orderBy[i].Expr;
            if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
                return false;

            int indexCol = prefixCount + i;
            if (index.ColumnExprs.Count > indexCol && index.ColumnExprs[indexCol] != null)
                return false;
            if (!string.Equals(index.Columns[indexCol], expr.Name, StringComparison.OrdinalIgnoreCase))
                return false;

            bool indexDesc = index.Descending.Count > indexCol && index.Descending[indexCol];
            bool columnNeedsReverse = indexDesc != orderBy[i].Desc;
            if (reverse == null)
                reverse = columnNeedsReverse;
            else if (reverse.Value != columnNeedsReverse)
                return false;
        }

        reverseScan = reverse == true;
        return true;
    }

    internal static bool TryOrderLiteralInValuesForIndexOrder(
        IndexInfo index,
        TableInfo table,
        List<OrderByItem>? orderBy,
        List<Expr>? inValues,
        bool withTies,
        bool distinct,
        out List<Expr>? orderedValues)
    {
        orderedValues = null;
        if (withTies || distinct || orderBy == null || inValues == null || inValues.Count == 0)
            return false;
        if (index.Columns.Count == 0 || (index.Descending.Count > 0 && index.Descending[0]))
            return false;
        if (orderBy.Count is < 1 or > 2)
            return false;

        var first = orderBy[0];
        if (first.Desc || first.Expr.Kind != ExprKind.Column || first.Expr.Name == null)
            return false;
        if (!string.Equals(first.Expr.Name, index.Columns[0], StringComparison.OrdinalIgnoreCase))
            return false;

        if (orderBy.Count == 2)
        {
            var second = orderBy[1];
            if (second.Desc || second.Expr.Kind != ExprKind.Column || second.Expr.Name == null)
                return false;
            int secondColIdx = table.ColumnIndex(second.Expr.Name);
            bool rowidOrder = string.Equals(second.Expr.Name, "rowid", StringComparison.OrdinalIgnoreCase)
                || (table.PkColumnIndex >= 0 &&
                    string.Equals(second.Expr.Name, table.Columns[table.PkColumnIndex].Name, StringComparison.OrdinalIgnoreCase))
                || (secondColIdx >= 0 && table.Columns[secondColIdx].PrimaryKey);
            if (!rowidOrder)
                return false;
        }

        foreach (var value in inValues)
        {
            if (value.Kind is not (ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String))
                return false;
        }

        orderedValues = inValues
            .OrderBy(v => v, LiteralExprComparer.Instance)
            .ToList();
        return true;
    }

    private sealed class LiteralExprComparer : IComparer<Expr>
    {
        internal static readonly LiteralExprComparer Instance = new();

        public int Compare(Expr? x, Expr? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            bool xNum = x.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float;
            bool yNum = y.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float;
            if (xNum && yNum)
            {
                double xd = x.Kind == ExprKind.Lit_Int ? x.IntVal : x.FloatVal;
                double yd = y.Kind == ExprKind.Lit_Int ? y.IntVal : y.FloatVal;
                return xd.CompareTo(yd);
            }

            if (x.Kind == ExprKind.Lit_String && y.Kind == ExprKind.Lit_String)
                return string.CompareOrdinal(x.StrVal, y.StrVal);

            return x.Kind.CompareTo(y.Kind);
        }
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
