using System;
using System.Collections.Generic;
using System.Linq;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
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
        if (amountType == null || amountType.IndexOf("INT", StringComparison.OrdinalIgnoreCase) < 0 ||
            ExprCompiler.HasMissingFieldDefault(table.Columns[amountCol]))
            return false;

        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        int currentCursor = cursorCount++;
        b.AllocCursor(currentCursor + 1);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, currentCursor, rootPage, table);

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

    private static bool TryCompileStreamingLagLeadDiffWindow(
        Select sel,
        List<ResultColumn> resultExprs,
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
        {
            return false;
        }

        var table = ctx.Tables[0].Table;
        if (table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        int rowidResultIndex = -1;
        int lagDiffResultIndex = -1;
        int leadDiffResultIndex = -1;
        string? amountColumn = null;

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

            if (TryGetLagLeadDiffWindow(expr, table, ctx, lag: true, out var lagAmountColumn))
            {
                if (lagDiffResultIndex >= 0)
                    return false;
                amountColumn ??= lagAmountColumn;
                if (!string.Equals(amountColumn, lagAmountColumn, StringComparison.OrdinalIgnoreCase))
                    return false;
                lagDiffResultIndex = i;
                continue;
            }

            if (TryGetLagLeadDiffWindow(expr, table, ctx, lag: false, out var leadAmountColumn))
            {
                if (leadDiffResultIndex >= 0)
                    return false;
                amountColumn ??= leadAmountColumn;
                if (!string.Equals(amountColumn, leadAmountColumn, StringComparison.OrdinalIgnoreCase))
                    return false;
                leadDiffResultIndex = i;
                continue;
            }

            return false;
        }

        if (rowidResultIndex < 0 ||
            lagDiffResultIndex < 0 ||
            leadDiffResultIndex < 0 ||
            amountColumn == null)
        {
            return false;
        }

        int amountCol = table.ColumnIndex(amountColumn);
        if (amountCol < 0)
            return false;
        string? amountType = table.Columns[amountCol].TypeName;
        if (amountType == null || amountType.IndexOf("INT", StringComparison.OrdinalIgnoreCase) < 0 ||
            ExprCompiler.HasMissingFieldDefault(table.Columns[amountCol]))
            return false;

        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        int currentCursor = cursorCount++;
        b.AllocCursor(currentCursor + 1);
        SchemaRouting.EmitOpenTable(b, Opcode.OpenRead, currentCursor, rootPage, table);

        int haltLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, currentCursor, haltLabel);

        int limitReg = -1;
        if (sel.Limit != null)
        {
            limitReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            b.AddOp2(Opcode.IfNot, limitReg, haltLabel);
        }

        int stateReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, stateReg);
        b.AddOp4(Opcode.LagLeadDiffRowsResult, currentCursor, resultExprs.Count, haltLabel,
            new P4Union
            {
                P = new LagLeadDiffRowsSpec
                {
                    AmountColumn = amountCol,
                    LimitReg = limitReg,
                    RowidResultIndex = rowidResultIndex,
                    LagDiffResultIndex = lagDiffResultIndex,
                    LeadDiffResultIndex = leadDiffResultIndex,
                    StateReg = stateReg,
                    ResultColumnCount = resultExprs.Count
                }
            },
            P4Type.LagLeadDiffRowsSpec);
        b.ResolveLabel(haltLabel);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(resultExprs.Count);
        for (int i = 0; i < resultExprs.Count; i++)
        {
            string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
            b.SetColName(i, 0, cn);
        }
        return true;
    }

    private static bool TryGetLagLeadDiffWindow(
        Expr? expr,
        TableInfo table,
        CompileContext ctx,
        bool lag,
        out string amountColumn)
    {
        amountColumn = "";
        if (expr?.Kind != ExprKind.Binary ||
            expr.Name != "-" ||
            expr.Args is not { Count: 2 })
        {
            return false;
        }

        var valueExpr = lag ? expr.Args[0] : expr.Args[1];
        var windowExpr = lag ? expr.Args[1] : expr.Args[0];
        string fn = lag ? "LAG" : "LEAD";

        if (!TryGetSameTableColumn(valueExpr, table, ctx, out amountColumn))
            return false;

        if (windowExpr.Kind != ExprKind.Function ||
            !string.Equals(windowExpr.Name, fn, StringComparison.OrdinalIgnoreCase) ||
            windowExpr.Over == null ||
            windowExpr.Filter != null ||
            windowExpr.Distinct ||
            windowExpr.Args is not { Count: >= 1 })
        {
            return false;
        }

        if (!TryGetSameTableColumn(windowExpr.Args[0], table, ctx, out var windowAmountColumn) ||
            !string.Equals(amountColumn, windowAmountColumn, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (windowExpr.Args.Count >= 2 &&
            (windowExpr.Args[1].Kind != ExprKind.Lit_Int || windowExpr.Args[1].IntVal != 1))
        {
            return false;
        }

        if (windowExpr.Args.Count >= 3 &&
            (!TryGetSameTableColumn(windowExpr.Args[2], table, ctx, out var defaultAmountColumn) ||
             !string.Equals(amountColumn, defaultAmountColumn, StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (windowExpr.Args.Count > 3)
            return false;

        var spec = windowExpr.Over;
        return spec.PartitionBy is not { Count: > 0 } &&
               spec.OrderBy is { Count: 1 } &&
               !spec.OrderBy[0].Desc &&
               IsRowidOrderedExpr(spec.OrderBy[0].Expr, ctx, table);
    }

    private static bool TryGetSameTableColumn(
        Expr expr,
        TableInfo table,
        CompileContext ctx,
        out string columnName)
    {
        columnName = "";
        if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
            return false;
        if (!ColumnRefMatchesTable(expr, table, ctx))
            return false;
        if (table.FindColumn(expr.Name) == null)
            return false;
        columnName = expr.Name;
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
        if (windowFn == "TOTAL" || (windowFn == "SUM" && !WindowArgumentNeverNull(windowArg, ctx)))
            return false;

        var orderBy = windowExpr.Over!.OrderBy!;
        var orderExpr = orderBy[0].Expr;
        bool usesRowidOrder = IsRowidOrderedExpr(orderExpr, ctx, table);
        IndexInfo? orderIndex = null;
        bool reverseIndexScan = false;
        if (!usesRowidOrder)
        {
            foreach (var index in schema.IndexesForTable(table))
            {
                if (index.HasCollatedKeyColumns) continue;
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
        if (skipLabel != -1)
            b.ResolveLabel(skipLabel);
        b.AddOp2(orderIndex != null && reverseIndexScan ? Opcode.Prev : Opcode.Next, scanCursor, loopTop);
        b.ResolveLabel(endLabel);
        if (limitZeroLabel != -1)
            b.ResolveLabel(limitZeroLabel);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(resultExprs.Count);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
    }

    private static bool WindowArgumentNeverNull(Expr? arg, CompileContext ctx)
    {
        if (arg == null)
            return false;
        if (arg.Kind == ExprKind.Rowid)
            return true;
        if (arg.Kind != ExprKind.Column || arg.Name == null)
            return false;
        var info = ctx.ResolveColumnFull(arg.TableName, arg.Name).colInfo;
        return info != null && (info.NotNull || IsIntegerPrimaryKey(info));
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
            return expr.Args == null || expr.Args.Count == 0;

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
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.HasCollatedKeyColumns) continue;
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
            b.AddOp3(Opcode.NeNull, prevPartBase + k, partitionChangedLabel, curPartBase + k);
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
        if (limitZeroLabel != -1)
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
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.HasCollatedKeyColumns) continue;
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
        if (limitZeroLabel != -1)
            b.ResolveLabel(limitZeroLabel);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(3);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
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
}
