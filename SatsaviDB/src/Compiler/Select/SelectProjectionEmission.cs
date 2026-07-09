using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static void EmitLegacyDirectProjectionResult(
        List<ResultColumn> resultExprs,
        bool distinct,
        int baseReg,
        Dictionary<(int Cursor, int Column), int>? columnRegs,
        int distinctSetReg,
        int distinctKeyReg,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b,
        bool allowCachedThenCompiled)
    {
        int columnCount = resultExprs.Count;
        var projectionColumnRegs = columnRegs ?? new Dictionary<(int Cursor, int Column), int>(Math.Max(4, columnCount));

        int cachedBaseReg = -1;
        bool projectionIsCached = !distinct &&
            TryGetContiguousCachedProjectionBase(resultExprs, ctx, projectionColumnRegs, out cachedBaseReg);

        int cachedFirstReg = -1;
        int cachedSecondReg = -1;
        bool projectionIsTwoCached = !distinct &&
            !projectionIsCached &&
            TryGetTwoCachedProjectionRegs(resultExprs, ctx, projectionColumnRegs, out cachedFirstReg, out cachedSecondReg);

        bool projectionIsCachedThenCompiled = false;
        if (allowCachedThenCompiled &&
            !distinct &&
            !projectionIsCached &&
            !projectionIsTwoCached &&
            resultExprs.Count == 2 &&
            TryGetCachedProjectionReg(resultExprs[0].Expression, ctx, projectionColumnRegs, out cachedFirstReg))
        {
            cachedSecondReg = baseReg + 1;
            ExprCompiler.CompileWithColumnCache(resultExprs[1].Expression!, cachedSecondReg, ctx, projectionColumnRegs);
            projectionIsCachedThenCompiled = true;
        }

        int cachedThirdReg = -1;
        bool projectionIsThreeRegs = false;
        if (!distinct &&
            !projectionIsCached &&
            !projectionIsTwoCached &&
            !projectionIsCachedThenCompiled &&
            resultExprs.Count == 3 &&
            TryGetCachedProjectionReg(resultExprs[0].Expression, ctx, projectionColumnRegs, out cachedFirstReg) &&
            TryGetCachedProjectionReg(resultExprs[1].Expression, ctx, projectionColumnRegs, out cachedSecondReg))
        {
            projectionIsThreeRegs = true;
            if (!TryGetCachedProjectionReg(resultExprs[2].Expression, ctx, projectionColumnRegs, out cachedThirdReg))
            {
                cachedThirdReg = baseReg + 2;
                ExprCompiler.CompileWithColumnCache(resultExprs[2].Expression!, cachedThirdReg, ctx, projectionColumnRegs);
            }
        }

        if (!projectionIsCached && !projectionIsTwoCached && !projectionIsCachedThenCompiled && !projectionIsThreeRegs)
        {
            for (int i = 0; i < columnCount; i++)
            {
                if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, baseReg + i, ctx, projectionColumnRegs))
                    ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, baseReg + i, ctx, projectionColumnRegs);
            }
        }

        if (distinct)
        {
            b.AddOp3(Opcode.MakeRecord, baseReg, columnCount, distinctKeyReg);
            b.AddOp3(Opcode.EphHas, distinctSetReg, skipLabel, distinctKeyReg);
            b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
        }

        if (projectionIsTwoCached || projectionIsCachedThenCompiled)
            b.AddOp2(Opcode.ResultRow2, cachedFirstReg, cachedSecondReg);
        else if (projectionIsThreeRegs)
            b.AddOp3(Opcode.ResultRow3, cachedFirstReg, cachedSecondReg, cachedThirdReg);
        else
            b.AddOp2(Opcode.ResultRow, projectionIsCached ? cachedBaseReg : baseReg, columnCount);
    }
}
