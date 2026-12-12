using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static void EmitOutputColumns(
        Select select,
        IReadOnlyList<ColumnInfo> projectedColumns,
        int cursor,
        SortState sort,
        LimitState limit,
        VdbeBuilder b,
        CompileContext ctx,
        int skipRowLabel)
    {
        if (!sort.HasSort)
        {
            EmitProjectedColumns(select, projectedColumns, cursor, limit, b, ctx, skipRowLabel);
            return;
        }

        for (int i = 0; i < sort.OrderByCount; i++)
            ExprCompiler.Compile(select.OrderBy![i].Expr, sort.SortBase + i, ctx);

        bool prechecked = CanUseSorterCheck(select);
        if (prechecked)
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

        int insert = b.AddOp3(Opcode.SorterInsert, sort.Cursor, sort.SortBase, sort.OrderByCount + projectedColumns.Count);
        if (prechecked)
            b.Vdbe.AOp[insert].P5 = 1;
    }

    private static void EmitProjectedColumns(
        Select select,
        IReadOnlyList<ColumnInfo> projectedColumns,
        int cursor,
        LimitState limit,
        VdbeBuilder b,
        CompileContext ctx,
        int skipRowLabel)
    {
        if (!select.Distinct)
            EmitOffsetSkip(limit, b, skipRowLabel);

        int resultBase = b.AllocReg(projectedColumns.Count);
        for (int i = 0; i < projectedColumns.Count; i++)
            EmitProjectedColumnValue(select, projectedColumns, i, cursor, resultBase + i, b, ctx);

        if (select.Distinct)
        {
            int distinctSetReg = b.AllocReg(1);
            int distinctKeyReg = b.AllocReg(1);
            DistinctKeyEmission.EmitKeyRecord(b, resultBase, projectedColumns.Count, distinctKeyReg,
                ProjectedDistinctCollations(select, projectedColumns, ctx));
            b.AddOp3(Opcode.EphHas, distinctSetReg, skipRowLabel, distinctKeyReg);
            b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
            EmitOffsetSkip(limit, b, skipRowLabel);
        }

        b.AddOp2(Opcode.ResultRow, resultBase, projectedColumns.Count);
    }

    private static int[]? ProjectedDistinctCollations(Select select, IReadOnlyList<ColumnInfo> projectedColumns, CompileContext? ctx)
    {
        if (ctx != null && select.Columns.Count == projectedColumns.Count)
            return DistinctKeyEmission.Collations(select.Columns, projectedColumns.Count, ctx);

        int[]? codes = null;
        for (int i = 0; i < projectedColumns.Count; i++)
        {
            int code = DistinctKeyEmission.CollationCode(projectedColumns[i].Collation);
            if (code == 0)
                continue;
            codes ??= new int[projectedColumns.Count];
            codes[i] = code;
        }
        return codes;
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
        if (BindingScope.IsHiddenRowidColumn(column))
        {
            b.AddOp2(Opcode.Rowid, cursor, targetReg);
        }
        else if (NeedsExpressionProjection(column) && ctx != null)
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
