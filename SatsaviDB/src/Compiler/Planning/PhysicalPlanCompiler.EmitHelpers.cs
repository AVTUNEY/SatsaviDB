using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private readonly struct LimitState
    {
        public readonly int LimitReg;
        public readonly int OffsetReg;

        public LimitState(int limitReg, int offsetReg)
        {
            LimitReg = limitReg;
            OffsetReg = offsetReg;
        }

        public bool HasLimit => LimitReg >= 0;
        public bool HasOffset => OffsetReg >= 0;
    }

    private readonly struct SortState
    {
        public readonly int Cursor;
        public readonly int SortBase;
        public readonly int OrderByCount;

        public SortState(int cursor, int sortBase, int orderByCount)
        {
            Cursor = cursor;
            SortBase = sortBase;
            OrderByCount = orderByCount;
        }

        public bool HasSort => Cursor >= 0;
    }

    private static LimitState EmitLimitSetup(
        Select select,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel)
    {
        if (select.Limit == null)
            return new LimitState(-1, -1);

        int limitReg = ctx.AllocTemp();
        ExprCompiler.Compile(select.Limit, limitReg, ctx);
        b.AddOp2(Opcode.IfNot, limitReg, endLabel);

        int offsetReg = -1;
        if (select.Offset != null)
        {
            offsetReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Offset, offsetReg, ctx);
        }

        return new LimitState(limitReg, offsetReg);
    }

    private static void EmitLimitBeforeRow(LimitState limit, SortState sort, VdbeBuilder b, int skipRowLabel)
    {
        if (sort.HasSort)
            return;

        if (limit.HasOffset)
            b.AddOp3(Opcode.IfPos, limit.OffsetReg, skipRowLabel, 1);
    }

    private static void EmitLimitAfterRow(LimitState limit, SortState sort, VdbeBuilder b, int endLabel)
    {
        if (sort.HasSort)
            return;

        if (limit.HasLimit)
            b.AddOp2(Opcode.DecrJumpZero, limit.LimitReg, endLabel);
    }

    private static SortState EmitSortSetup(
        Select select,
        int resultColumnCount,
        bool needsSort,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (!needsSort)
            return new SortState(-1, -1, 0);

        int orderByCount = select.OrderBy?.Count ?? 0;
        if (orderByCount == 0)
            return new SortState(-1, -1, 0);

        const int sorterCursor = 2;
        b.AllocCursor(sorterCursor + 1);

        var descFlags = new int[orderByCount];
        var collFlags = new string?[orderByCount];
        for (int i = 0; i < orderByCount; i++)
        {
            descFlags[i] = select.OrderBy![i].Desc ? 1 : 0;
            collFlags[i] = ExprCompiler.GetOrderByCollation(select.OrderBy[i].Expr, ctx);
        }

        b.AddOp4(Opcode.SorterOpen, sorterCursor, orderByCount, 0,
            new P4Union { Ai = descFlags, P = collFlags }, P4Type.IntArray);

        if (select.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 and <= int.MaxValue } &&
            select.Offset == null &&
            !select.WithTies)
        {
            b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
            b.Vdbe.SortMetadata[sorterCursor] = new SortMetadata
            {
                SorterCursor = sorterCursor,
                UseExternalSort = true,
                Limit = (int)select.Limit.IntVal,
                SortColumnCount = orderByCount,
                SortDescending = descFlags.Length > 0 && descFlags[0] == 1
            };
        }

        int sortBase = ctx.AllocTemp(orderByCount + resultColumnCount);
        return new SortState(sorterCursor, sortBase, orderByCount);
    }

    private static void EmitOutputColumns(
        Select select,
        IReadOnlyList<ColumnInfo> projectedColumns,
        int cursor,
        SortState sort,
        VdbeBuilder b,
        CompileContext ctx,
        int skipRowLabel)
    {
        if (!sort.HasSort)
        {
            EmitProjectedColumns(select, projectedColumns, cursor, b, ctx);
            return;
        }

        for (int i = 0; i < sort.OrderByCount; i++)
            ExprCompiler.Compile(select.OrderBy![i].Expr, sort.SortBase + i, ctx);

        if (CanUseSorterCheck(select))
            b.AddOp3(Opcode.SorterCheck, sort.Cursor, skipRowLabel, sort.SortBase);

        int resultBase = sort.SortBase + sort.OrderByCount;
        for (int i = 0; i < projectedColumns.Count; i++)
        {
            int sortKeyIndex = FindSortKeyIndex(select, projectedColumns[i], ctx);
            if (sortKeyIndex >= 0)
                b.AddOp2(Opcode.SCopy, sort.SortBase + sortKeyIndex, resultBase + i);
            else
                EmitProjectedColumnValue(select, projectedColumns, i, cursor, resultBase + i, b, ctx);
        }

        b.AddOp3(Opcode.SorterInsert, sort.Cursor, sort.SortBase, sort.OrderByCount + projectedColumns.Count);
    }

    private static bool CanUseSorterCheck(Select select)
    {
        return select.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 and <= int.MaxValue } &&
            select.Offset == null &&
            !select.WithTies;
    }

    private static int FindSortKeyIndex(Select select, ColumnInfo projectedColumn, CompileContext ctx)
    {
        if (select.OrderBy == null)
            return -1;

        for (int i = 0; i < select.OrderBy.Count; i++)
        {
            var expr = select.OrderBy[i].Expr;
            if (expr.Kind != ExprKind.Column || expr.Name == null)
                continue;

            if (!string.Equals(expr.Name, projectedColumn.Name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (!string.IsNullOrEmpty(expr.TableName))
            {
                bool matchesTable = false;
                foreach (var (alias, table, _) in ctx.Tables)
                {
                    if (table.Columns.Count <= projectedColumn.Index || table.Columns[projectedColumn.Index] != projectedColumn)
                        continue;

                    if (string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        matchesTable = true;
                        break;
                    }
                }

                if (!matchesTable)
                    continue;
            }

            return i;
        }

        return -1;
    }

    private static void EmitSortDrain(SortState sort, int resultColumnCount, LimitState limit, VdbeBuilder b)
    {
        if (!sort.HasSort)
            return;

        int sortEndLabel = b.MakeLabel();
        b.AddOp1(Opcode.SorterSort, sort.Cursor);
        b.AddOp2(Opcode.Rewind, sort.Cursor, sortEndLabel);

        int drainTop = b.Vdbe.NOp;
        int nextRowLabel = b.MakeLabel();
        if (limit.HasOffset)
            b.AddOp3(Opcode.IfPos, limit.OffsetReg, nextRowLabel, 1);

        int dataBase = b.AllocReg(resultColumnCount);
        b.AddOp3(Opcode.SorterData, sort.Cursor, dataBase, resultColumnCount);
        b.AddOp2(Opcode.ResultRow, dataBase, resultColumnCount);
        if (limit.HasLimit)
            b.AddOp2(Opcode.DecrJumpZero, limit.LimitReg, sortEndLabel);

        b.ResolveLabel(nextRowLabel);
        b.AddOp2(Opcode.SorterNext, sort.Cursor, drainTop);
        b.ResolveLabel(sortEndLabel);
    }

    private static CompileContext CreateSingleTableContext(
        Select select,
        TableInfo table,
        int cursor,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        var ctx = new CompileContext
        {
            Builder = b,
            Schema = schema
        };
        ctx.Tables.Add((select.From[0].Alias ?? select.From[0].TableName, table, cursor));
        return ctx;
    }

    private static void OpenReadTable(TableInfo table, int cursor, VdbeBuilder b)
    {
        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        b.AllocCursor(cursor + 1);
        bool isAttached = !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
        if (isAttached)
            b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{table.Schema}.{table.Name}");
        else
            b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);
    }

    private static void OpenReadIndex(string indexName, int cursor, VdbeBuilder b)
    {
        b.AllocCursor(cursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, cursor, 0, 0, indexName);
    }

    private static void OpenReadTableAndIndex(
        TableInfo table,
        string indexName,
        int tableCursor,
        int indexCursor,
        VdbeBuilder b)
    {
        OpenReadTable(table, tableCursor, b);
        OpenReadIndex(indexName, indexCursor, b);
    }

    private static void EmitProjectedColumns(
        Select select,
        IReadOnlyList<ColumnInfo> projectedColumns,
        int cursor,
        VdbeBuilder b,
        CompileContext? ctx = null)
    {
        int resultBase = b.AllocReg(projectedColumns.Count);
        for (int i = 0; i < projectedColumns.Count; i++)
            EmitProjectedColumnValue(select, projectedColumns, i, cursor, resultBase + i, b, ctx);
        b.AddOp2(Opcode.ResultRow, resultBase, projectedColumns.Count);
    }

    private static void EmitProjectedColumnValue(
        Select select,
        IReadOnlyList<ColumnInfo> projectedColumns,
        int projectionIndex,
        int cursor,
        int targetReg,
        VdbeBuilder b,
        CompileContext? ctx)
    {
        var column = projectedColumns[projectionIndex];
        if (NeedsExpressionProjection(column) && ctx != null)
        {
            ExprCompiler.Compile(select.Columns[projectionIndex].Expression!, targetReg, ctx);
        }
        else if (ctx?.ColumnReadOverrides != null &&
            ctx.ColumnReadOverrides.TryGetValue((cursor, column.Index), out var mapped))
        {
            if (mapped.IsRowid)
                b.AddOp2(Opcode.IdxRowid, mapped.Cursor, targetReg);
            else
                b.AddOp3(Opcode.Column, mapped.Cursor, mapped.Column, targetReg);
        }
        else if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
        {
            b.AddOp2(Opcode.Rowid, cursor, targetReg);
        }
        else
        {
            b.AddOp3(Opcode.Column, cursor, column.Index, targetReg);
        }
    }

    private static bool NeedsExpressionProjection(ColumnInfo column)
        => (column.DefaultExpr != null && !column.IsGenerated) ||
           (column.IsGenerated && !column.IsStored);

    private static void SetColumnNames(
        Select select,
        IReadOnlyList<ColumnInfo> projectedColumns,
        VdbeBuilder b)
    {
        b.SetNumCols(projectedColumns.Count);
        for (int i = 0; i < projectedColumns.Count; i++)
        {
            string name = select.Columns[i].Alias ?? projectedColumns[i].Name;
            b.SetColName(i, 0, name);
        }
    }
}
