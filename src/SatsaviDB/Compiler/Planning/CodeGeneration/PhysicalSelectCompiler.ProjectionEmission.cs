using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static void EmitPhysicalDirectProjectionResult(
        List<ResultColumn> resultExprs,
        bool distinct,
        int baseReg,
        Dictionary<(int Cursor, int Column), int>? columnRegs,
        int distinctSetReg,
        int distinctKeyReg,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b,
        bool allowCachedThenCompiled,
        int offsetAfterDistinctReg = -1)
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

        if (offsetAfterDistinctReg >= 0)
        {
            int dontSkip = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetAfterDistinctReg, dontSkip);
            b.AddOp2(Opcode.AddImm, offsetAfterDistinctReg, -1);
            b.AddOp2(Opcode.Goto, 0, skipLabel);
            b.ResolveLabel(dontSkip);
        }

        if (projectionIsTwoCached || projectionIsCachedThenCompiled)
            b.AddOp2(Opcode.ResultRow2, cachedFirstReg, cachedSecondReg);
        else if (projectionIsThreeRegs)
            b.AddOp3(Opcode.ResultRow3, cachedFirstReg, cachedSecondReg, cachedThirdReg);
        else
            b.AddOp2(Opcode.ResultRow, projectionIsCached ? cachedBaseReg : baseReg, columnCount);
    }

    private static void EmitPhysicalDirectOuterNullResult(
        List<ResultColumn> resultExprs,
        Expr? where,
        int matchedReg,
        int nullCursor,
        int baseReg,
        int columnCount,
        int offsetReg,
        int limitReg,
        int limitHitLabel,
        CompileContext ctx,
        VdbeBuilder b,
        int? preNullLabelToResolve = null,
        int distinctSetReg = -1,
        int distinctKeyReg = -1)
    {
        int afterNull = b.MakeLabel();
        b.AddOp2(Opcode.If, matchedReg, afterNull);
        if (preNullLabelToResolve.HasValue)
            b.ResolveLabel(preNullLabelToResolve.Value);
        b.AddOp2(Opcode.NullRow, nullCursor, 0);

        if (where != null)
        {
            int nullCondReg = ctx.AllocTemp();
            ExprCompiler.Compile(where, nullCondReg, ctx);
            b.AddOp2(Opcode.IfNot, nullCondReg, afterNull);
        }

        for (int k = 0; k < columnCount; k++)
            ExprCompiler.Compile(resultExprs[k].Expression!, baseReg + k, ctx);

        if (distinctSetReg >= 0)
        {
            b.AddOp3(Opcode.MakeRecord, baseReg, columnCount, distinctKeyReg);
            b.AddOp3(Opcode.EphHas, distinctSetReg, afterNull, distinctKeyReg);
            b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
        }

        if (offsetReg >= 0)
        {
            int dontSkipNull = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
            b.AddOp2(Opcode.AddImm, offsetReg, -1);
            b.AddOp2(Opcode.Goto, 0, afterNull);
            b.ResolveLabel(dontSkipNull);
        }

        b.AddOp2(Opcode.ResultRow, baseReg, columnCount);

        if (limitReg >= 0)
            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);

        b.ResolveLabel(afterNull);
    }

    private static void EmitPhysicalOrderedResultDrain(
        Select sel,
        List<ResultColumn> resultExprs,
        int sorterCursor,
        int indexCursorForOrder,
        IndexInfo? matchingCompositeIndex,
        bool reverseIndexScan,
        List<(int cursor, int endLabel)> cursorMap,
        int columnCount,
        int orderByCount,
        int limitReg,
        int offsetReg,
        int limitZeroLabel,
        CompileContext ctx,
        VdbeBuilder b)
    {
        int sortEndLabel = b.MakeLabel();

        if (matchingCompositeIndex != null)
        {
            b.AddOp4Str(Opcode.OpenIndex, indexCursorForOrder, 0, 0, matchingCompositeIndex.Name);
            b.AddOp2(reverseIndexScan ? Opcode.Last : Opcode.Rewind, indexCursorForOrder, sortEndLabel);
        }
        else
        {
            b.AddOp1(Opcode.SorterSort, sorterCursor);
            b.AddOp2(Opcode.Rewind, sorterCursor, sortEndLabel);
        }

        int resultBase = ctx.AllocTemp(Math.Max(columnCount, 1));
        int distinctSetReg = -1;
        int distinctKeyReg = -1;
        if (sel.Distinct)
        {
            distinctSetReg = ctx.AllocTemp();
            distinctKeyReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Null, 0, distinctSetReg);
        }

        int sortLoopTop = b.Vdbe.NOp;

        int sortSkipLabel = -1;
        if (offsetReg >= 0)
        {
            int dontSkipLabel = b.MakeLabel();
            sortSkipLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipLabel);
            b.AddOp2(Opcode.AddImm, offsetReg, -1);
            b.AddOp2(Opcode.Goto, 0, sortSkipLabel);
            b.ResolveLabel(dontSkipLabel);
        }

        if (matchingCompositeIndex != null)
        {
            int rowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.IdxRowid, indexCursorForOrder, rowidReg);

            int? indexSkipLabel = null;
            if (!TryEmitCoveredIndexResult(
                matchingCompositeIndex,
                ctx.Tables[0].Table,
                resultExprs,
                indexCursorForOrder,
                rowidReg,
                resultBase,
                ctx,
                b))
            {
                indexSkipLabel = b.MakeLabel();
                b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, indexSkipLabel.Value, rowidReg);

                for (int i = 0; i < columnCount; i++)
                    ExprCompiler.Compile(resultExprs[i].Expression!, resultBase + i, ctx);
            }

            int distinctSkipLabel = -1;
            if (sel.Distinct)
            {
                distinctSkipLabel = b.MakeLabel();
                b.AddOp3(Opcode.MakeRecord, resultBase, columnCount, distinctKeyReg);
                b.AddOp3(Opcode.EphHas, distinctSetReg, distinctSkipLabel, distinctKeyReg);
                b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
            }

            b.AddOp2(Opcode.ResultRow, resultBase, columnCount);

            int limitHitLabel = -1;
            if (limitReg >= 0)
            {
                limitHitLabel = b.MakeLabel();
                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
            }

            if (sel.Distinct)
                b.ResolveLabel(distinctSkipLabel);
            if (offsetReg >= 0)
                b.ResolveLabel(sortSkipLabel);

            if (indexSkipLabel.HasValue)
                b.ResolveLabel(indexSkipLabel.Value);
            b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, indexCursorForOrder, sortLoopTop);
            b.ResolveLabel(sortEndLabel);
            if (limitReg >= 0)
                b.ResolveLabel(limitHitLabel);
        }
        else
        {
            b.AddOp3(Opcode.SorterData, sorterCursor, resultBase, columnCount);

            int distinctSkipLabel = -1;
            if (sel.Distinct)
            {
                distinctSkipLabel = b.MakeLabel();
                b.AddOp3(Opcode.MakeRecord, resultBase, columnCount, distinctKeyReg);
                b.AddOp3(Opcode.EphHas, distinctSetReg, distinctSkipLabel, distinctKeyReg);
                b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
            }

            b.AddOp2(Opcode.ResultRow, resultBase, columnCount);

            bool withTies = sel.WithTies && limitReg >= 0 && orderByCount > 0;
            int limitHitLabel = -1;
            int tiesSetupLabel = -1;
            if (limitReg >= 0)
            {
                if (withTies)
                {
                    tiesSetupLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, tiesSetupLabel);
                }
                else
                {
                    limitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                }
            }

            if (sel.Distinct)
                b.ResolveLabel(distinctSkipLabel);
            if (offsetReg >= 0)
                b.ResolveLabel(sortSkipLabel);

            b.AddOp2(Opcode.SorterNext, sorterCursor, sortLoopTop);
            b.ResolveLabel(sortEndLabel);

            if (withTies)
            {
                int finalEndLabel = b.MakeLabel();
                b.AddOp2(Opcode.Goto, 0, finalEndLabel);

                b.ResolveLabel(tiesSetupLabel);
                int savedKeyBase = ctx.AllocTemp(orderByCount);
                b.AddOp3(Opcode.SorterKeys, sorterCursor, savedKeyBase, orderByCount);

                int tiesFirstLabel = b.MakeLabel();
                b.AddOp2(Opcode.SorterNext, sorterCursor, tiesFirstLabel);
                b.AddOp2(Opcode.Goto, 0, finalEndLabel);

                b.ResolveLabel(tiesFirstLabel);
                int tiesLoopTop = b.Vdbe.NOp;
                int checkKeyBase = ctx.AllocTemp(orderByCount);
                b.AddOp3(Opcode.SorterKeys, sorterCursor, checkKeyBase, orderByCount);
                for (int k = 0; k < orderByCount; k++)
                    b.AddOp3(Opcode.NeNull, savedKeyBase + k, finalEndLabel, checkKeyBase + k);
                b.AddOp3(Opcode.SorterData, sorterCursor, resultBase, columnCount);
                b.AddOp2(Opcode.ResultRow, resultBase, columnCount);
                b.AddOp2(Opcode.SorterNext, sorterCursor, tiesLoopTop);

                b.ResolveLabel(finalEndLabel);
            }
            else if (limitReg >= 0)
            {
                b.ResolveLabel(limitHitLabel);
            }
        }

        if (limitReg >= 0)
            b.ResolveLabel(limitZeroLabel);
    }

    private static void EmitPhysicalAggregateOrderedResultDrain(
        int sorterCursor,
        int columnCount,
        int limitReg,
        int offsetReg,
        CompileContext ctx,
        VdbeBuilder b)
    {
        int drainEndLabel = b.MakeLabel();
        b.AddOp1(Opcode.SorterSort, sorterCursor);
        b.AddOp2(Opcode.Rewind, sorterCursor, drainEndLabel);
        int drainLoopTop = b.Vdbe.NOp;
        int drainBase = ctx.AllocTemp(columnCount);

        if (limitReg >= 0)
            b.AddOp2(Opcode.IfNot, limitReg, drainEndLabel);

        if (offsetReg >= 0)
        {
            int dontSkipLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipLabel);
            b.AddOp2(Opcode.AddImm, offsetReg, -1);
            b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop);
            b.ResolveLabel(dontSkipLabel);
        }

        b.AddOp3(Opcode.SorterData, sorterCursor, drainBase, columnCount);
        b.AddOp2(Opcode.ResultRow, drainBase, columnCount);

        if (limitReg >= 0)
            b.AddOp2(Opcode.DecrJumpZero, limitReg, drainEndLabel);

        b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop);
        b.ResolveLabel(drainEndLabel);
    }

    private static void EmitPhysicalFullOuterUnmatchedRows(
        int leftCursor,
        int rightCursor,
        Expr? joinCondition,
        CompileContext ctx,
        VdbeBuilder b,
        Action emitUnmatchedRow)
    {
        int endLabel = b.MakeLabel();
        int topLabel = b.MakeLabel();
        int leftEndLabel = b.MakeLabel();
        int leftTopLabel = b.MakeLabel();
        int foundReg = ctx.AllocTemp();
        int skipLabel = b.MakeLabel();

        b.AddOp2(Opcode.Rewind, rightCursor, endLabel);
        b.ResolveLabel(topLabel);

        b.AddOp2(Opcode.Integer, 0, foundReg);
        b.AddOp2(Opcode.Rewind, leftCursor, leftEndLabel);
        b.ResolveLabel(leftTopLabel);

        if (joinCondition != null)
        {
            int onReg = ctx.AllocTemp();
            ExprCompiler.Compile(joinCondition, onReg, ctx);
            int skipMatchLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, onReg, skipMatchLabel);
            b.AddOp2(Opcode.Integer, 1, foundReg);
            b.AddOp2(Opcode.Goto, 0, leftEndLabel);
            b.ResolveLabel(skipMatchLabel);
        }
        else
        {
            b.AddOp2(Opcode.Integer, 1, foundReg);
            b.AddOp2(Opcode.Goto, 0, leftEndLabel);
        }

        b.AddOp2(Opcode.Next, leftCursor, leftTopLabel);
        b.ResolveLabel(leftEndLabel);

        b.AddOp2(Opcode.If, foundReg, skipLabel);
        b.AddOp2(Opcode.NullRow, leftCursor, 0);
        emitUnmatchedRow();

        b.ResolveLabel(skipLabel);
        b.AddOp2(Opcode.Next, rightCursor, topLabel);
        b.ResolveLabel(endLabel);
    }
}
