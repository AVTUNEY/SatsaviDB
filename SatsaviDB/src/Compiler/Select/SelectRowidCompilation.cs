using System;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static bool TryCompileLegacyRowidEquality(
        Select sel,
        LegacyResultShape resultShape,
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
            if (skipLabel < 0)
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
}
