using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private readonly record struct IndexedOrBranch(IndexInfo Index, Expr Value);

    private static bool TryEmitIndexedOrRowidProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        PhysicalCompileSession session)
    {
        if (select.Where == null ||
            select.OrderBy is { Count: > 0 } ||
            select.Limit != null ||
            select.Offset != null ||
            select.Distinct ||
            projectedColumns.Count != 1 ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(projectedColumns[0]) ||
            !TryMatchIndexedOrBranches(select.Where, select.From[0], table, session.Schema, out var left, out var right))
        {
            return false;
        }

        var b = session.Builder;
        EmitProgramHeader(b);

        const int leftIndexCursor = 0;
        const int rightIndexCursor = 1;
        session.OpenReadIndex(left.Index.Name, leftIndexCursor);
        session.OpenReadIndex(right.Index.Name, rightIndexCursor);

        var ctx = session.CreateSingleTableContext(select, table, leftIndexCursor);
        int seenSetReg = ctx.AllocTemp();
        int keyReg = ctx.AllocTemp();
        int rowidReg = ctx.AllocTemp();

        EmitOrIndexBranch(b, ctx, leftIndexCursor, left.Value, keyReg, rowidReg, seenSetReg);
        EmitOrIndexBranch(b, ctx, rightIndexCursor, right.Value, keyReg, rowidReg, seenSetReg);

        b.AddOp0(Opcode.Halt);
        SetColumnNames(select, projectedColumns, b);
        return true;
    }

    private static void EmitOrIndexBranch(
        VdbeBuilder b,
        CompileContext ctx,
        int indexCursor,
        Expr value,
        int keyReg,
        int rowidReg,
        int seenSetReg)
    {
        int branchEnd = b.MakeLabel();
        ExprCompiler.Compile(value, keyReg, ctx);
        b.AddOp4Int(Opcode.SeekGE, indexCursor, branchEnd, keyReg, 1);

        int loopTop = b.Vdbe.NOp;
        b.AddOp4Int(Opcode.IdxGT, indexCursor, branchEnd, keyReg, 1);
        b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);

        int duplicateLabel = b.MakeLabel();
        b.AddOp3(Opcode.IntSetTest, seenSetReg, duplicateLabel, rowidReg);
        b.AddOp2(Opcode.ResultRow, rowidReg, 1);
        b.ResolveLabel(duplicateLabel);

        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(branchEnd);
    }

    private static bool TryMatchIndexedOrBranches(
        Expr where,
        FromItem from,
        TableInfo table,
        DatabaseSchema schema,
        out IndexedOrBranch left,
        out IndexedOrBranch right)
    {
        left = default;
        right = default;

        if (where.Kind != ExprKind.Binary ||
            !string.Equals(where.Name, "OR", StringComparison.OrdinalIgnoreCase) ||
            where.Args is not { Count: 2 })
        {
            return false;
        }

        return TryMatchIndexedOrEquality(where.Args[0], from, table, schema, out left) &&
               TryMatchIndexedOrEquality(where.Args[1], from, table, schema, out right);
    }

    private static bool TryMatchIndexedOrEquality(
        Expr expr,
        FromItem from,
        TableInfo table,
        DatabaseSchema schema,
        out IndexedOrBranch branch)
    {
        branch = default;
        if (expr.Kind != ExprKind.Binary || expr.Args is not { Count: 2 })
            return false;

        string op = expr.Name ?? "";
        if (op is not ("=" or "=="))
            return false;

        Expr columnExpr;
        Expr valueExpr;
        if (expr.Args[0].Kind == ExprKind.Column && QueryPlanningHelpers.IsLiteralOrParam(expr.Args[1]))
        {
            columnExpr = expr.Args[0];
            valueExpr = expr.Args[1];
        }
        else if (expr.Args[1].Kind == ExprKind.Column && QueryPlanningHelpers.IsLiteralOrParam(expr.Args[0]))
        {
            columnExpr = expr.Args[1];
            valueExpr = expr.Args[0];
        }
        else
        {
            return false;
        }

        if (!ColumnBelongsToFrom(columnExpr, from, table))
            return false;

        var index = FindSingleColumnPrefixIndex(schema, table, columnExpr.Name ?? "");
        if (index == null)
            return false;

        branch = new IndexedOrBranch(index, valueExpr);
        return true;
    }

    private static bool ColumnBelongsToFrom(Expr columnExpr, FromItem from, TableInfo table)
    {
        if (columnExpr.Kind != ExprKind.Column)
            return false;

        if (string.IsNullOrEmpty(columnExpr.TableName))
            return table.ColumnIndex(columnExpr.Name ?? "") >= 0;

        return string.Equals(columnExpr.TableName, from.Alias, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(columnExpr.TableName, from.TableName, StringComparison.OrdinalIgnoreCase);
    }

    private static IndexInfo? FindSingleColumnPrefixIndex(DatabaseSchema schema, TableInfo table, string columnName)
    {
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.HasCollatedKeyColumns) continue;
            if (index.WhereExpr != null ||
                index.Columns.Count == 0 ||
                !string.Equals(index.Columns[0], columnName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return index;
        }

        return null;
    }
}
