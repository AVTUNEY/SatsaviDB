using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static void EmitSimpleTableProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int cursor = 0;
        OpenReadTable(table, cursor, b);

        int endLabel = b.MakeLabel();
        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        b.AddOp2(Opcode.Rewind, cursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        int skipRowLabel = b.MakeLabel();

        if (select.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, cursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleRowidSeekProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int cursor = 0;
        OpenReadTable(table, cursor, b);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        int rowidReg = ctx.AllocTemp();
        ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, rowidReg, ctx);

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        b.AddOp3(Opcode.NotExists, cursor, endLabel, rowidReg);

        int skipRowLabel = b.MakeLabel();
        if (select.Where != null && accessPath.RemainingTerms.Count > 0)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, cursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleRowidRangeProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int cursor = 0;
        OpenReadTable(table, cursor, b);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        bool reverseRangeScan = needsSort && CanUseReverseRowidRangeOrder(select, table, accessPath);
        if (reverseRangeScan)
            needsSort = false;

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);

        int loopTop = EmitRowidRangePosition(accessPath, cursor, ctx, b, endLabel, reverseRangeScan);

        int skipRowLabel = b.MakeLabel();
        if (select.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, cursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static int EmitRowidRangePosition(
        QueryPlan accessPath,
        int cursor,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel,
        bool reverseRangeScan = false)
    {
        if (reverseRangeScan)
        {
            if (accessPath.UpperBound != null)
            {
                int reverseUpperReg = ctx.AllocTemp();
                ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, reverseUpperReg, ctx);
                b.AddOp4Int(accessPath.UpperOp == "<=" ? Opcode.SeekLE : Opcode.SeekLT, cursor, endLabel, reverseUpperReg, 1);
            }
            else
            {
                b.AddOp2(Opcode.Last, cursor, endLabel);
            }

            int reverseLoopTop = b.Vdbe.NOp;
            if (accessPath.LowerBound != null)
            {
                int lowerReg = ctx.AllocTemp();
                ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg, ctx);
                int reverseCurrentRowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, cursor, reverseCurrentRowidReg);
                var stopOpcode = accessPath.LowerOp == ">=" ? Opcode.Lt : Opcode.Le;
                b.AddOp3(stopOpcode, reverseCurrentRowidReg, endLabel, lowerReg);
            }

            return reverseLoopTop;
        }

        if (accessPath.LowerBound != null)
        {
            int lowerReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg, ctx);
            b.AddOp4Int(accessPath.LowerOp == ">" ? Opcode.SeekGT : Opcode.SeekGE, cursor, endLabel, lowerReg, 1);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, cursor, endLabel);
        }

        int upperReg = -1;
        if (accessPath.UpperBound != null)
        {
            upperReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg, ctx);
        }

        int loopTop = b.Vdbe.NOp;
        int currentRowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Rowid, cursor, currentRowidReg);
        if (upperReg >= 0)
        {
            var stopOpcode = accessPath.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(stopOpcode, currentRowidReg, endLabel, upperReg);
        }

        return loopTop;
    }
}
