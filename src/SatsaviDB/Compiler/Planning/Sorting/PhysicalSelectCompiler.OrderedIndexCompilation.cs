using System;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static bool TryCompilePhysicalOrderedIndexShortcut(
        Select sel,
        PhysicalResultShape resultShape,
        IndexInfo? matchingCompositeIndex,
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        VdbeBuilder b,
        bool hasOrderBy,
        bool hasWindowFuncs,
        bool reverseIndexScan,
        int indexCursorForOrder,
        int limitReg,
        int offsetReg,
        int limitZeroLabel,
        ref int cursorCount)
    {
        if (!hasOrderBy ||
            matchingCompositeIndex == null ||
            sel.Where != null ||
            sel.Distinct ||
            hasWindowFuncs)
        {
            return false;
        }

        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;

        int orderedIdxCsr = indexCursorForOrder >= 0 ? indexCursorForOrder : cursorCount++;
        b.AllocCursor(orderedIdxCsr + 1);
        b.AddOp4Str(Opcode.OpenIndex, orderedIdxCsr, 0, 0, matchingCompositeIndex.Name);

        int orderedExitLabel = b.MakeLabel();
        b.AddOp2(reverseIndexScan ? Opcode.Last : Opcode.Rewind, orderedIdxCsr, orderedExitLabel);

        int orderedLoopTop = b.Vdbe.NOp;
        int orderedResultBase = ctx.AllocTemp(Math.Max(nCols, 1));
        int orderedRowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.IdxRowid, orderedIdxCsr, orderedRowidReg);

        int orderedSkipLabel = -1;
        if (offsetReg >= 0)
        {
            int dontSkipOrdered = b.MakeLabel();
            orderedSkipLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipOrdered);
            b.AddOp2(Opcode.AddImm, offsetReg, -1);
            b.AddOp2(Opcode.Goto, 0, orderedSkipLabel);
            b.ResolveLabel(dontSkipOrdered);
        }

        if (!TryEmitCoveredIndexResult(
            matchingCompositeIndex,
            table,
            resultExprs,
            orderedIdxCsr,
            orderedRowidReg,
            orderedResultBase,
            ctx,
            b))
        {
            EmitOrderedIndexTableResult(
                resultExprs,
                tableCursor,
                orderedIdxCsr,
                orderedRowidReg,
                orderedResultBase,
                orderedLoopTop,
                orderedExitLabel,
                orderedSkipLabel,
                reverseIndexScan,
                limitReg,
                ctx,
                b);
        }
        else
        {
            EmitOrderedIndexCoveredResult(
                orderedIdxCsr,
                orderedResultBase,
                nCols,
                orderedLoopTop,
                orderedExitLabel,
                orderedSkipLabel,
                reverseIndexScan,
                limitReg,
                b);
        }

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

    private static void EmitOrderedIndexTableResult(
        System.Collections.Generic.List<ResultColumn> resultExprs,
        int tableCursor,
        int orderedIdxCsr,
        int orderedRowidReg,
        int orderedResultBase,
        int orderedLoopTop,
        int orderedExitLabel,
        int orderedSkipLabel,
        bool reverseIndexScan,
        int limitReg,
        CompileContext ctx,
        VdbeBuilder b)
    {
        int orderedTableSkip = b.MakeLabel();
        b.AddOp3(Opcode.NotExists, tableCursor, orderedTableSkip, orderedRowidReg);

        for (int i = 0; i < resultExprs.Count; i++)
            ExprCompiler.Compile(resultExprs[i].Expression!, orderedResultBase + i, ctx);

        b.AddOp2(Opcode.ResultRow, orderedResultBase, resultExprs.Count);
        if (limitReg >= 0)
        {
            int limitHitOrdered = b.MakeLabel();
            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitOrdered);
            if (orderedSkipLabel != -1)
                b.ResolveLabel(orderedSkipLabel);
            b.ResolveLabel(orderedTableSkip);
            b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, orderedIdxCsr, orderedLoopTop);
            b.ResolveLabel(orderedExitLabel);
            b.ResolveLabel(limitHitOrdered);
            return;
        }

        if (orderedSkipLabel != -1)
            b.ResolveLabel(orderedSkipLabel);
        b.ResolveLabel(orderedTableSkip);
        b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, orderedIdxCsr, orderedLoopTop);
        b.ResolveLabel(orderedExitLabel);
    }

    private static void EmitOrderedIndexCoveredResult(
        int orderedIdxCsr,
        int orderedResultBase,
        int nCols,
        int orderedLoopTop,
        int orderedExitLabel,
        int orderedSkipLabel,
        bool reverseIndexScan,
        int limitReg,
        VdbeBuilder b)
    {
        b.AddOp2(Opcode.ResultRow, orderedResultBase, nCols);

        if (limitReg >= 0)
        {
            int limitHitOrdered = b.MakeLabel();
            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitOrdered);
            if (orderedSkipLabel != -1)
                b.ResolveLabel(orderedSkipLabel);
            b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, orderedIdxCsr, orderedLoopTop);
            b.ResolveLabel(orderedExitLabel);
            b.ResolveLabel(limitHitOrdered);
            return;
        }

        if (orderedSkipLabel != -1)
            b.ResolveLabel(orderedSkipLabel);
        b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, orderedIdxCsr, orderedLoopTop);
        b.ResolveLabel(orderedExitLabel);
    }
}
