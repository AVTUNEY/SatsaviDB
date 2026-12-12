using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool TryCompilePhysicalRowidEquality(
        Select sel,
        PhysicalResultShape resultShape,
        QueryPlan qplan,
        CompileContext ctx,
        VdbeBuilder b,
        int tableCursor,
        int limitReg,
        int offsetReg,
        int limitZeroLabel)
    {
        if (qplan.Type != QueryPlan.PlanType.RowidEquality)
            return false;

        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;

        int rowidReg = ctx.AllocTemp();
        ExprCompiler.Compile(qplan.EqualityTerm!.Value.ValueExpr, rowidReg, ctx);
        int exitLabel = b.MakeLabel();
        b.AddOp3(Opcode.NotExists, tableCursor, exitLabel, rowidReg);

        int skipLabel = -1;
        if (qplan.RemainingTerms.Count > 0 && sel.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Where, condReg, ctx);
            skipLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, condReg, skipLabel);
        }

        if (offsetReg >= 0)
        {
            int dontSkip = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
            b.AddOp2(Opcode.AddImm, offsetReg, -1);
            if (skipLabel == -1)
                skipLabel = b.MakeLabel();
            b.AddOp2(Opcode.Goto, 0, skipLabel);
            b.ResolveLabel(dontSkip);
        }

        int baseReg = ctx.AllocTemp(Math.Max(nCols, 1));
        for (int i = 0; i < nCols; i++)
            ExprCompiler.Compile(resultExprs[i].Expression!, baseReg + i, ctx);

        b.AddOp2(Opcode.ResultRow, baseReg, nCols);
        if (skipLabel != -1)
            b.ResolveLabel(skipLabel);

        b.ResolveLabel(exitLabel);
        if (limitReg >= 0)
            b.ResolveLabel(limitZeroLabel);

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(nCols);
        for (int i = 0; i < nCols; i++)
        {
            string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
            b.SetColName(i, 0, cn);
        }

        return true;
    }

    private static bool TryCompilePhysicalRowidRange(
        Select sel,
        PhysicalResultShape resultShape,
        QueryPlan qplan,
        TableInfo table,
        CompileContext ctx,
        VdbeBuilder b,
        int tableCursor,
        int limitReg,
        int offsetReg,
        int limitZeroLabel)
    {
        if (qplan.Type != QueryPlan.PlanType.RowidRange)
            return false;

        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;

        int rowidRangeExit = b.MakeLabel();
        int lowerReg = -1;
        if (qplan.LowerBound != null)
        {
            lowerReg = ctx.AllocTemp();
            ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, lowerReg, ctx);
            b.AddOp2(Opcode.IsNull, lowerReg, rowidRangeExit);
            b.AddOp4Int(qplan.LowerOp == ">" ? Opcode.SeekGT : Opcode.SeekGE, tableCursor, rowidRangeExit, lowerReg, 1);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, tableCursor, rowidRangeExit);
        }

        int upperReg = -1;
        if (qplan.UpperBound != null)
        {
            upperReg = ctx.AllocTemp();
            ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, upperReg, ctx);
            b.AddOp2(Opcode.IsNull, upperReg, rowidRangeExit);
        }

        int rowidRangeTop = b.Vdbe.NOp;
        int currentRowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Rowid, tableCursor, currentRowidReg);
        if (upperReg >= 0)
        {
            var stopOp = qplan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
            ExprCompiler.EmitRowidStop(b, stopOp, currentRowidReg, rowidRangeExit, upperReg);
        }

        int skipLabel = -1;
        Dictionary<(int Cursor, int Column), int>? rowidRangeColumnRegs = null;
        if (qplan.RemainingTerms.Count > 0 && sel.Where != null)
        {
            skipLabel = b.MakeLabel();
            rowidRangeColumnRegs = new Dictionary<(int Cursor, int Column), int>(4);
            SeedRowidColumnCache(rowidRangeColumnRegs, table, tableCursor, currentRowidReg);
            if (!ExprCompiler.TryEmitJumpIfFalse(sel.Where, skipLabel, ctx, rowidRangeColumnRegs))
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.CompileWithColumnCache(sel.Where, condReg, ctx, rowidRangeColumnRegs);
                b.AddOp2(Opcode.IfNot, condReg, skipLabel);
            }
        }

        if (offsetReg >= 0)
        {
            int dontSkip = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
            b.AddOp2(Opcode.AddImm, offsetReg, -1);
            if (skipLabel == -1)
                skipLabel = b.MakeLabel();
            b.AddOp2(Opcode.Goto, 0, skipLabel);
            b.ResolveLabel(dontSkip);
        }

        int baseReg = ctx.AllocTemp(Math.Max(nCols, 1));
        rowidRangeColumnRegs ??= new Dictionary<(int Cursor, int Column), int>(Math.Max(4, nCols));
        SeedRowidColumnCache(rowidRangeColumnRegs, table, tableCursor, currentRowidReg);
        for (int i = 0; i < nCols; i++)
        {
            if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, baseReg + i, ctx, rowidRangeColumnRegs))
                ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, baseReg + i, ctx, rowidRangeColumnRegs);
        }

        b.AddOp2(Opcode.ResultRow, baseReg, nCols);

        int limitHitRowidRange = -1;
        if (limitReg >= 0)
        {
            limitHitRowidRange = b.MakeLabel();
            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitRowidRange);
        }

        if (skipLabel != -1)
            b.ResolveLabel(skipLabel);

        b.AddOp2(Opcode.Next, tableCursor, rowidRangeTop);
        b.ResolveLabel(rowidRangeExit);

        if (limitHitRowidRange != -1)
            b.ResolveLabel(limitHitRowidRange);

        if (limitReg >= 0)
            b.ResolveLabel(limitZeroLabel);

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(nCols);
        for (int i = 0; i < nCols; i++)
        {
            string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
            b.SetColName(i, 0, cn);
        }

        return true;
    }
}
