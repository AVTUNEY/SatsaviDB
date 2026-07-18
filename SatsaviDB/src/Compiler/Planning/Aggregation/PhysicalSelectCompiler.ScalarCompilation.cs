using System;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static bool TryCompilePhysicalNoFromSelect(
        Select sel,
        PhysicalResultShape resultShape,
        CompileContext ctx,
        VdbeBuilder b,
        int limitReg,
        int offsetReg,
        int limitZeroLabel)
    {
        if (sel.From.Count != 0)
            return false;

        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;

        int skipNoFrom = 0;
        bool hasSkipNoFrom = false;
        if (sel.Where != null)
        {
            int whereReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Where, whereReg, ctx);
            skipNoFrom = b.MakeLabel();
            hasSkipNoFrom = true;
            b.AddOp2(Opcode.IfNot, whereReg, skipNoFrom);
        }

        if (offsetReg >= 0)
        {
            int dontSkip = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
            b.AddOp2(Opcode.AddImm, offsetReg, -1);
            if (!hasSkipNoFrom)
            {
                skipNoFrom = b.MakeLabel();
                hasSkipNoFrom = true;
            }
            b.AddOp2(Opcode.Goto, 0, skipNoFrom);
            b.ResolveLabel(dontSkip);
        }

        int noFromResultBase = ctx.AllocTemp(Math.Max(nCols, 1));
        for (int i = 0; i < nCols; i++)
            ExprCompiler.Compile(resultExprs[i].Expression!, noFromResultBase + i, ctx);

        b.AddOp2(Opcode.ResultRow, noFromResultBase, nCols);
        if (limitReg >= 0)
            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitZeroLabel);

        if (hasSkipNoFrom)
            b.ResolveLabel(skipNoFrom);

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
