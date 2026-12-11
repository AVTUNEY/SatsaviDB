using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private readonly struct SortState
    {
        public readonly int Cursor;
        public readonly int SortBase;
        public readonly int OrderByCount;
        public readonly bool Distinct;
        public readonly int[]? DistinctCollations;

        public SortState(int cursor, int sortBase, int orderByCount, bool distinct = false, int[]? distinctCollations = null)
        {
            Cursor = cursor;
            SortBase = sortBase;
            OrderByCount = orderByCount;
            Distinct = distinct;
            DistinctCollations = distinctCollations;
        }

        public bool HasSort => Cursor >= 0;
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

        if (!select.Distinct && SqlCompilerUtilities.TryGetTopKRowCount(
                select.Limit, select.Offset, select.WithTies, out int topKRowCount))
        {
            b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
            b.Vdbe.SortMetadata[sorterCursor] = new SortMetadata
            {
                SorterCursor = sorterCursor,
                UseExternalSort = true,
                Limit = topKRowCount,
                SortColumnCount = orderByCount,
                SortDescending = descFlags.Length > 0 && descFlags[0] == 1
            };
        }

        int sortBase = ctx.AllocTemp(orderByCount + resultColumnCount);
        return new SortState(sorterCursor, sortBase, orderByCount, select.Distinct,
            select.Distinct ? DistinctKeyEmission.Collations(select.Columns, resultColumnCount, ctx) : null);
    }

    private static bool CanUseSorterCheck(Select select)
    {
        return !select.Distinct && SqlCompilerUtilities.TryGetTopKRowCount(
            select.Limit, select.Offset, select.WithTies, out _);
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
                    if (BindingScope.IsHiddenRowidColumn(projectedColumn))
                    {
                        if (string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            matchesTable = true;
                            break;
                        }

                        continue;
                    }

                    if (projectedColumn.Index < 0 ||
                        table.Columns.Count <= projectedColumn.Index ||
                        table.Columns[projectedColumn.Index] != projectedColumn)
                    {
                        continue;
                    }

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

        int dataBase = b.AllocReg(resultColumnCount);
        int distinctSetReg = -1;
        int distinctKeyReg = -1;
        if (sort.Distinct)
        {
            distinctSetReg = b.AllocReg(1);
            distinctKeyReg = b.AllocReg(1);
        }

        int drainTop = b.Vdbe.NOp;
        int nextRowLabel = b.MakeLabel();
        b.AddOp3(Opcode.SorterData, sort.Cursor, dataBase, resultColumnCount);
        if (sort.Distinct)
        {
            DistinctKeyEmission.EmitKeyRecord(b, dataBase, resultColumnCount, distinctKeyReg, sort.DistinctCollations);
            b.AddOp3(Opcode.EphHas, distinctSetReg, nextRowLabel, distinctKeyReg);
            b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
        }

        if (limit.HasOffset)
            b.AddOp3(Opcode.IfPos, limit.OffsetReg, nextRowLabel, 1);

        b.AddOp2(Opcode.ResultRow, dataBase, resultColumnCount);
        if (limit.HasLimit)
            b.AddOp2(Opcode.DecrJumpZero, limit.LimitReg, sortEndLabel);

        b.ResolveLabel(nextRowLabel);
        b.AddOp2(Opcode.SorterNext, sort.Cursor, drainTop);
        b.ResolveLabel(sortEndLabel);
    }
}
