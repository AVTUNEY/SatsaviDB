using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool HasWindowFunc(Expr? e)
    {
        if (e == null) return false;
        if (e.Over != null) return true;
        if (e.Args != null)
            foreach (var a in e.Args)
                if (HasWindowFunc(a)) return true;
        return false;
    }

    private static void ResolveWindowNames(Expr? e, Dictionary<string, WindowSpec> named)
    {
        if (e == null) return;
        if (e.Over != null && e.Over.WindowName != null && e.Over.PartitionBy == null && e.Over.OrderBy == null)
        {
            if (named.TryGetValue(e.Over.WindowName, out var resolved))
            {
                var merged = new WindowSpec
                {
                    WindowName = resolved.WindowName,
                    PartitionBy = e.Over.PartitionBy ?? resolved.PartitionBy,
                    OrderBy = e.Over.OrderBy ?? resolved.OrderBy,
                    FrameType = e.Over.FrameType != WindowFrameType.Range ? e.Over.FrameType : resolved.FrameType,
                    FrameStart = resolved.FrameStart,
                    FrameStartOffset = resolved.FrameStartOffset,
                    FrameEnd = resolved.FrameEnd,
                    FrameEndOffset = resolved.FrameEndOffset,
                };
                e.Over = merged;
            }
        }
        if (e.Args != null)
            foreach (var a in e.Args)
                ResolveWindowNames(a, named);
    }

    private static List<OrderByItem>? GetWindowOrderBy(List<ResultColumn> cols)
    {
        foreach (var rc in cols)
        {
            var found = FindWindowFuncWithOverOrderBy(rc.Expression);
            if (found != null) return found.Over!.OrderBy;
        }
        return null;
    }

    private static List<Expr>? GetWindowPartitionBy(List<ResultColumn> cols)
    {
        foreach (var rc in cols)
        {
            var found = FindWindowFuncWithOverPartition(rc.Expression);
            if (found != null) return found.Over!.PartitionBy;
        }
        return null;
    }

    private static Expr? FindWindowFuncWithOverOrderBy(Expr? e)
    {
        if (e == null) return null;
        if (e.Over?.OrderBy != null) return e;
        if (e.Args != null)
            foreach (var a in e.Args)
            {
                var found = FindWindowFuncWithOverOrderBy(a);
                if (found != null) return found;
            }
        return null;
    }

    private static Expr? FindWindowFuncWithOverPartition(Expr? e)
    {
        if (e == null) return null;
        if (e.Over?.PartitionBy?.Count > 0) return e;
        if (e.Args != null)
            foreach (var a in e.Args)
            {
                var found = FindWindowFuncWithOverPartition(a);
                if (found != null) return found;
            }
        return null;
    }

    private static void CollectWindowFuncExprs(Expr? e, List<Expr> result)
    {
        if (e == null) return;
        if (e.Over != null) { result.Add(e); return; }
        if (e.Args != null)
            foreach (var a in e.Args)
                CollectWindowFuncExprs(a, result);
    }

    private static bool IsDefaultFrame(WindowSpec? spec)
    {
        if (spec == null) return true;
        if (spec.FrameType == WindowFrameType.Range && spec.FrameEnd == WindowFrameBound.CurrentRow)
            return false;
        return spec.FrameStart == WindowFrameBound.UnboundedPreceding
            && spec.FrameEnd == WindowFrameBound.CurrentRow
            && spec.FrameStartOffset == null
            && spec.FrameEndOffset == null;
    }

    internal static bool IsRangeIncrementalOptimized(WindowSpec? spec, string aggFn)
    {
        if (spec == null) return false;
        if (spec.FrameType != WindowFrameType.Range) return false;
        if (spec.FrameStart != WindowFrameBound.UnboundedPreceding) return false;
        if (spec.FrameEnd != WindowFrameBound.CurrentRow) return false;
        if (spec.FrameStartOffset != null || spec.FrameEndOffset != null) return false;
        var fn = aggFn.ToUpperInvariant();
        return fn is "SUM" or "COUNT" or "TOTAL";
    }

    private static void EmitPeerKeyMismatchJump(int wSorterCur, int rowReg, int curKeyBase, int nSortKey,
        int mismatchLabel, int scratchReg, VdbeBuilder b)
    {
        for (int k = 0; k < nSortKey; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, rowReg, scratchReg, -(k + 1));
            b.AddOp3(Opcode.NeNull, curKeyBase + k, mismatchLabel, scratchReg);
        }
    }

    private static void EmitRangePeerGroupSum(
        int wSorterCur, int wAbsRowIdxReg, int wPartEndReg, int wTotalRowsReg,
        int curKeyBase, int nSortKey, int argDataCol, int groupEndReg, int accumulatorReg, int resultReg,
        string function, CompileContext ctx, VdbeBuilder b)
    {
        int done = b.MakeLabel();
        b.AddOp3(Opcode.Le, wAbsRowIdxReg, done, groupEndReg);

        int valueReg = ctx.AllocTemp();
        int nextIdxReg = ctx.AllocTemp();
        int nextOrderReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, groupEndReg);
        EmitFrameRowValue(wSorterCur, argDataCol, groupEndReg, valueReg, b);
        b.AddOp4Str(Opcode.AggStep, 1, valueReg, accumulatorReg, function);

        int scanTop = b.Vdbe.NOp;
        int scanDone = b.MakeLabel();
        b.AddOp2(Opcode.SCopy, groupEndReg, nextIdxReg);
        b.AddOp2(Opcode.AddImm, nextIdxReg, 1);
        if (wPartEndReg >= 0)
        {
            b.AddOp3(Opcode.Gt, nextIdxReg, scanDone, wPartEndReg);
        }
        else if (wTotalRowsReg >= 0)
        {
            int maxIdxReg = ctx.AllocTemp();
            b.AddOp2(Opcode.SCopy, wTotalRowsReg, maxIdxReg);
            b.AddOp2(Opcode.AddImm, maxIdxReg, -1);
            b.AddOp3(Opcode.Gt, nextIdxReg, scanDone, maxIdxReg);
        }
        EmitPeerKeyMismatchJump(wSorterCur, nextIdxReg, curKeyBase, nSortKey, scanDone, nextOrderReg, b);
        b.AddOp2(Opcode.SCopy, nextIdxReg, groupEndReg);
        EmitFrameRowValue(wSorterCur, argDataCol, groupEndReg, valueReg, b);
        b.AddOp4Str(Opcode.AggStep, 1, valueReg, accumulatorReg, function);
        b.AddOp2(Opcode.Goto, 0, scanTop);
        b.ResolveLabel(scanDone);
        b.AddOp4Str(Opcode.AggValue, accumulatorReg, resultReg, 0, function);
        b.ResolveLabel(done);
    }

    internal static void EmitRangeForwardPeerScan(
        int wSorterCur, int wAbsRowIdxReg, int wPartEndReg, int wTotalRowsReg,
        int curKeyBase, int nSortKey, string aggFn, int argDataCol,
        int peerExtraReg, CompileContext ctx, VdbeBuilder b)
    {
        var fn = aggFn.ToUpperInvariant();
        b.AddOp2(Opcode.Integer, 0, peerExtraReg);

        int scanIdxReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanIdxReg);

        int scanLoopTop = b.Vdbe.NOp;
        int scanDone = b.MakeLabel();

        int nextIdxReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, scanIdxReg, nextIdxReg);
        b.AddOp2(Opcode.AddImm, nextIdxReg, 1);

        if (wPartEndReg >= 0)
        {
            b.AddOp3(Opcode.Gt, nextIdxReg, scanDone, wPartEndReg);
        }
        else if (wTotalRowsReg >= 0)
        {
            int maxIdxReg = ctx.AllocTemp();
            b.AddOp2(Opcode.SCopy, wTotalRowsReg, maxIdxReg);
            b.AddOp2(Opcode.AddImm, maxIdxReg, -1);
            b.AddOp3(Opcode.Gt, nextIdxReg, scanDone, maxIdxReg);
        }

        int nextOrdReg = ctx.AllocTemp();
        EmitPeerKeyMismatchJump(wSorterCur, nextIdxReg, curKeyBase, nSortKey, scanDone, nextOrdReg, b);

        if (fn is "SUM" or "TOTAL" && argDataCol >= 0)
        {
            int peerValReg = ctx.AllocTemp();
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextIdxReg, peerValReg, argDataCol);
            int skipNull = b.MakeLabel();
            b.AddOp2(Opcode.IsNull, peerValReg, skipNull);
            b.AddOp3(Opcode.Add, peerExtraReg, peerValReg, peerExtraReg);
            b.ResolveLabel(skipNull);
        }
        else if (fn == "COUNT")
        {
            if (argDataCol >= 0)
            {
                int peerValReg = ctx.AllocTemp();
                b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextIdxReg, peerValReg, argDataCol);
                int skipNull = b.MakeLabel();
                b.AddOp2(Opcode.IsNull, peerValReg, skipNull);
                b.AddOp2(Opcode.AddImm, peerExtraReg, 1);
                b.ResolveLabel(skipNull);
            }
            else
                b.AddOp2(Opcode.AddImm, peerExtraReg, 1);
        }

        b.AddOp2(Opcode.SCopy, nextIdxReg, scanIdxReg);
        b.AddOp2(Opcode.Goto, 0, scanLoopTop);
        b.ResolveLabel(scanDone);
    }

    private static void EmitPartitionEndScan(
        int wSorterCur, int wAbsRowIdxReg, int wPartEndReg,
        int wTotalRowsReg, int curKeyBase, int nPartitionBy,
        CompileContext ctx, VdbeBuilder b)
    {
        var scanNextReg = ctx.AllocTemp();
        var tempPKeyReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, wPartEndReg);
        int scanTop = b.Vdbe.NOp;
        int scanDone = b.MakeLabel();
        b.AddOp2(Opcode.SCopy, wPartEndReg, scanNextReg);
        b.AddOp2(Opcode.AddImm, scanNextReg, 1);
        b.AddOp3(Opcode.Ge, scanNextReg, scanDone, wTotalRowsReg);
        for (var k = 0; k < nPartitionBy; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, scanNextReg, tempPKeyReg, -(k + 1));
            b.AddOp3(Opcode.NeNull, curKeyBase + k, scanDone, tempPKeyReg);
        }
        b.AddOp2(Opcode.SCopy, scanNextReg, wPartEndReg);
        b.AddOp2(Opcode.Goto, 0, scanTop);
        b.ResolveLabel(scanDone);
    }

    private static void EmitPartitionRowCountScan(
        int wSorterCur, int wAbsRowIdxReg, int wGlobalTotalReg,
        int curKeyBase, int nPartitionBy, int wPartRowsReg,
        CompileContext ctx, VdbeBuilder b)
    {
        b.AddOp2(Opcode.Integer, 1, wPartRowsReg);
        int scanPosReg = ctx.AllocTemp();
        int nextPosReg = ctx.AllocTemp();
        int tempKeyReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanPosReg);
        int scanTop = b.Vdbe.NOp;
        int scanDone = b.MakeLabel();
        b.AddOp2(Opcode.SCopy, scanPosReg, nextPosReg);
        b.AddOp2(Opcode.AddImm, nextPosReg, 1);
        b.AddOp3(Opcode.Ge, nextPosReg, scanDone, wGlobalTotalReg);
        for (int k = 0; k < nPartitionBy; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextPosReg, tempKeyReg, -(k + 1));
            b.AddOp3(Opcode.NeNull, curKeyBase + k, scanDone, tempKeyReg);
        }
        b.AddOp2(Opcode.AddImm, wPartRowsReg, 1);
        b.AddOp2(Opcode.SCopy, nextPosReg, scanPosReg);
        b.AddOp2(Opcode.Goto, 0, scanTop);
        b.ResolveLabel(scanDone);
    }

    private static void EmitCumeDistScan(
        int wSorterCur, int wAbsRowIdxReg, int wPartStartReg,
        int wGlobalTotalReg, int curKeyBase, int nPartitionBy, int nWinOrderBy,
        int wCumeDistNumReg, CompileContext ctx, VdbeBuilder b)
    {
        int scanPosReg = ctx.AllocTemp();
        int nextPosReg = ctx.AllocTemp();
        int tempKeyReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanPosReg);
        int scanTop = b.Vdbe.NOp;
        int scanDone = b.MakeLabel();
        b.AddOp2(Opcode.SCopy, scanPosReg, nextPosReg);
        b.AddOp2(Opcode.AddImm, nextPosReg, 1);
        b.AddOp3(Opcode.Ge, nextPosReg, scanDone, wGlobalTotalReg);
        for (int k = 0; k < nPartitionBy; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextPosReg, tempKeyReg, -(k + 1));
            b.AddOp3(Opcode.NeNull, curKeyBase + k, scanDone, tempKeyReg);
        }
        for (int k = 0; k < nWinOrderBy; k++)
        {
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextPosReg, tempKeyReg, -(nPartitionBy + k + 1));
            b.AddOp3(Opcode.NeNull, curKeyBase + nPartitionBy + k, scanDone, tempKeyReg);
        }
        b.AddOp2(Opcode.SCopy, nextPosReg, scanPosReg);
        b.AddOp2(Opcode.Goto, 0, scanTop);
        b.ResolveLabel(scanDone);

        b.AddOp3(Opcode.Subtract, scanPosReg, wPartStartReg, wCumeDistNumReg);
        b.AddOp2(Opcode.AddImm, wCumeDistNumReg, 1);
    }

    private static (int Start, int End) EmitFrameBounds(
        int wSorterCur,
        int wAbsRowIdxReg,
        int wPartStartReg,
        int wTotalRowsReg,
        int wPartEndReg,
        Expr? frameStartOffsetExpr,
        Expr? frameEndOffsetExpr,
        WindowFrameBound frameStartBound,
        WindowFrameBound frameEndBound,
        WindowFrameType frameType,
        int orderBySorterKeyIdx,
        int curKeyBase,
        int nSortKey,
        CompileContext ctx,
        VdbeBuilder b)
    {
        int frameStartReg = ctx.AllocTemp();
        int frameEndReg = ctx.AllocTemp();

        switch (frameStartBound)
        {
            case WindowFrameBound.UnboundedPreceding:
                b.AddOp2(Opcode.SCopy, wPartStartReg, frameStartReg);
                break;

            case WindowFrameBound.Preceding:
                if (frameType == WindowFrameType.Range && frameStartOffsetExpr != null)
                {
                    int offR = ctx.AllocTemp();
                    ExprCompiler.Compile(frameStartOffsetExpr, offR, ctx);
                    int curOrdR = ctx.AllocTemp();
                    int thrR = ctx.AllocTemp();
                    int scanR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, wAbsRowIdxReg, curOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Subtract, curOrdR, offR, thrR);
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, frameStartReg);
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanR);
                    int scanTop = b.Vdbe.NOp;
                    int scanDone = b.MakeLabel();
                    int prevR = ctx.AllocTemp();
                    b.AddOp2(Opcode.SCopy, scanR, prevR);
                    b.AddOp2(Opcode.AddImm, prevR, -1);
                    b.AddOp3(Opcode.Lt, prevR, scanDone, wPartStartReg);
                    int prevOrdR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, prevR, prevOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Lt, prevOrdR, scanDone, thrR);
                    b.AddOp2(Opcode.SCopy, prevR, scanR);
                    b.AddOp2(Opcode.SCopy, prevR, frameStartReg);
                    b.AddOp2(Opcode.Goto, 0, scanTop);
                    b.ResolveLabel(scanDone);
                }
                else
                {
                    int offR = ctx.AllocTemp();
                    if (frameStartOffsetExpr != null)
                        ExprCompiler.Compile(frameStartOffsetExpr, offR, ctx);
                    else
                        b.AddOp2(Opcode.Integer, 1, offR);
                    b.AddOp3(Opcode.Subtract, wAbsRowIdxReg, offR, frameStartReg);
                    int clampL = b.MakeLabel();
                    b.AddOp3(Opcode.Ge, frameStartReg, clampL, wPartStartReg);
                    b.AddOp2(Opcode.SCopy, wPartStartReg, frameStartReg);
                    b.ResolveLabel(clampL);
                }
                break;

            case WindowFrameBound.CurrentRow:
                b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, frameStartReg);
                if (frameType != WindowFrameType.Rows && nSortKey == 0)
                {
                    b.AddOp2(Opcode.SCopy, wPartStartReg, frameStartReg);
                }
                else if (frameType != WindowFrameType.Rows)
                {
                    var peerIdxR2 = ctx.AllocTemp();
                    var prevIdxR2 = ctx.AllocTemp();
                    var prevOrdR2 = ctx.AllocTemp();
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, peerIdxR2);
                    int bpTop = b.Vdbe.NOp;
                    int bpDone = b.MakeLabel();
                    b.AddOp2(Opcode.SCopy, peerIdxR2, prevIdxR2);
                    b.AddOp2(Opcode.AddImm, prevIdxR2, -1);
                    b.AddOp3(Opcode.Lt, prevIdxR2, bpDone, wPartStartReg);
                    EmitPeerKeyMismatchJump(wSorterCur, prevIdxR2, curKeyBase, nSortKey, bpDone, prevOrdR2, b);
                    b.AddOp2(Opcode.SCopy, prevIdxR2, peerIdxR2);
                    b.AddOp2(Opcode.SCopy, prevIdxR2, frameStartReg);
                    b.AddOp2(Opcode.Goto, 0, bpTop);
                    b.ResolveLabel(bpDone);
                }
                break;

            case WindowFrameBound.Following:
                {
                    int offR = ctx.AllocTemp();
                    if (frameStartOffsetExpr != null)
                        ExprCompiler.Compile(frameStartOffsetExpr, offR, ctx);
                    else
                        b.AddOp2(Opcode.Integer, 1, offR);
                    b.AddOp3(Opcode.Add, wAbsRowIdxReg, offR, frameStartReg);
                    break;
                }

            default:
                if (wPartEndReg >= 0)
                    b.AddOp2(Opcode.SCopy, wPartEndReg, frameStartReg);
                else if (wTotalRowsReg >= 0)
                {
                    b.AddOp2(Opcode.SCopy, wTotalRowsReg, frameStartReg);
                    b.AddOp2(Opcode.AddImm, frameStartReg, -1);
                }
                else
                    b.AddOp2(Opcode.Integer, 0x7fffffff, frameStartReg);
                break;
        }

        int maxEndReg = ctx.AllocTemp();
        if (wPartEndReg >= 0)
        {
            b.AddOp2(Opcode.SCopy, wPartEndReg, maxEndReg);
        }
        else if (wTotalRowsReg >= 0)
        {
            b.AddOp2(Opcode.SCopy, wTotalRowsReg, maxEndReg);
            b.AddOp2(Opcode.AddImm, maxEndReg, -1);
        }
        else
        {
            b.AddOp2(Opcode.Integer, 0x7fffffff, maxEndReg);
        }

        switch (frameEndBound)
        {
            case WindowFrameBound.UnboundedPreceding:
                b.AddOp2(Opcode.SCopy, wPartStartReg, frameEndReg);
                break;

            case WindowFrameBound.Preceding:
                if (frameType == WindowFrameType.Range && frameEndOffsetExpr != null)
                {
                    int offR = ctx.AllocTemp();
                    ExprCompiler.Compile(frameEndOffsetExpr, offR, ctx);
                    int curOrdR = ctx.AllocTemp();
                    int thrR = ctx.AllocTemp();
                    int scanR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, wAbsRowIdxReg, curOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Subtract, curOrdR, offR, thrR);
                    b.AddOp2(Opcode.SCopy, wPartStartReg, frameEndReg);
                    b.AddOp2(Opcode.SCopy, wPartStartReg, scanR);
                    int scanTop = b.Vdbe.NOp;
                    int scanDone = b.MakeLabel();
                    b.AddOp3(Opcode.Gt, scanR, scanDone, wAbsRowIdxReg);
                    int nextR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, scanR, nextR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Lt, nextR, scanDone, thrR);
                    b.AddOp2(Opcode.SCopy, scanR, frameEndReg);
                    b.AddOp2(Opcode.AddImm, scanR, 1);
                    b.AddOp2(Opcode.Goto, 0, scanTop);
                    b.ResolveLabel(scanDone);
                }
                else
                {
                    int offR = ctx.AllocTemp();
                    if (frameEndOffsetExpr != null)
                        ExprCompiler.Compile(frameEndOffsetExpr, offR, ctx);
                    else
                        b.AddOp2(Opcode.Integer, 1, offR);
                    b.AddOp3(Opcode.Subtract, wAbsRowIdxReg, offR, frameEndReg);
                    int clampL = b.MakeLabel();
                    b.AddOp3(Opcode.Ge, frameEndReg, clampL, wPartStartReg);
                    b.AddOp2(Opcode.SCopy, wPartStartReg, frameEndReg);
                    b.ResolveLabel(clampL);
                }
                break;

            case WindowFrameBound.CurrentRow:
                b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, frameEndReg);
                if (frameType != WindowFrameType.Rows && nSortKey == 0)
                {
                    b.AddOp2(Opcode.SCopy, maxEndReg, frameEndReg);
                }
                else if (frameType != WindowFrameType.Rows)
                {
                    int peerIdxR = ctx.AllocTemp();
                    int nextIdxR = ctx.AllocTemp();
                    int nextOrdR = ctx.AllocTemp();
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, peerIdxR);
                    int peerTop = b.Vdbe.NOp;
                    int peerDone = b.MakeLabel();
                    b.AddOp2(Opcode.SCopy, peerIdxR, nextIdxR);
                    b.AddOp2(Opcode.AddImm, nextIdxR, 1);
                    b.AddOp3(Opcode.Gt, nextIdxR, peerDone, maxEndReg);
                    EmitPeerKeyMismatchJump(wSorterCur, nextIdxR, curKeyBase, nSortKey, peerDone, nextOrdR, b);
                    b.AddOp2(Opcode.SCopy, nextIdxR, peerIdxR);
                    b.AddOp2(Opcode.SCopy, nextIdxR, frameEndReg);
                    b.AddOp2(Opcode.Goto, 0, peerTop);
                    b.ResolveLabel(peerDone);
                }
                break;

            case WindowFrameBound.Following:
                if (frameType == WindowFrameType.Range && frameEndOffsetExpr != null)
                {
                    int offR = ctx.AllocTemp();
                    ExprCompiler.Compile(frameEndOffsetExpr, offR, ctx);
                    int curOrdR = ctx.AllocTemp();
                    int thrR = ctx.AllocTemp();
                    int scanR = ctx.AllocTemp();
                    int scanOrdR = ctx.AllocTemp();
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, wAbsRowIdxReg, curOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Add, curOrdR, offR, thrR);
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, frameEndReg);
                    b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, scanR);
                    int scanTop = b.Vdbe.NOp;
                    int scanDone = b.MakeLabel();
                    int nextR2 = ctx.AllocTemp();
                    b.AddOp2(Opcode.SCopy, scanR, nextR2);
                    b.AddOp2(Opcode.AddImm, nextR2, 1);
                    b.AddOp3(Opcode.Gt, nextR2, scanDone, maxEndReg);
                    b.AddOp4Int(Opcode.SorterRow, wSorterCur, nextR2, scanOrdR, -(orderBySorterKeyIdx + 1));
                    b.AddOp3(Opcode.Gt, scanOrdR, scanDone, thrR);
                    b.AddOp2(Opcode.SCopy, nextR2, scanR);
                    b.AddOp2(Opcode.SCopy, nextR2, frameEndReg);
                    b.AddOp2(Opcode.Goto, 0, scanTop);
                    b.ResolveLabel(scanDone);
                }
                else
                {
                    int offR = ctx.AllocTemp();
                    if (frameEndOffsetExpr != null)
                        ExprCompiler.Compile(frameEndOffsetExpr, offR, ctx);
                    else
                        b.AddOp2(Opcode.Integer, 1, offR);
                    b.AddOp3(Opcode.Add, wAbsRowIdxReg, offR, frameEndReg);
                    int clampL = b.MakeLabel();
                    b.AddOp3(Opcode.Le, frameEndReg, clampL, maxEndReg);
                    b.AddOp2(Opcode.SCopy, maxEndReg, frameEndReg);
                    b.ResolveLabel(clampL);
                }
                break;

            default:
                b.AddOp2(Opcode.SCopy, maxEndReg, frameEndReg);
                break;
        }

        return (frameStartReg, frameEndReg);
    }

    private static void EmitFrameWindowAgg(
        int wSorterCur,
        int wAbsRowIdxReg,
        int wPartStartReg,
        int wTotalRowsReg,
        int wPartEndReg,
        string aggFn,
        int argDataCol,
        Expr? frameStartOffsetExpr,
        Expr? frameEndOffsetExpr,
        WindowFrameBound frameStartBound,
        WindowFrameBound frameEndBound,
        WindowFrameType frameType,
        int orderBySorterKeyIdx,
        int curKeyBase,
        int nSortKey,
        int aggResultReg,
        int sumAccumulatorReg,
        int frameStateReg,
        CompileContext ctx,
        VdbeBuilder b)
    {
        var fn = aggFn.ToUpperInvariant();
        var (frameStartReg, frameEndReg) = EmitFrameBounds(wSorterCur, wAbsRowIdxReg, wPartStartReg, wTotalRowsReg,
            wPartEndReg, frameStartOffsetExpr, frameEndOffsetExpr, frameStartBound, frameEndBound, frameType,
            orderBySorterKeyIdx, curKeyBase, nSortKey, ctx, b);

        if (fn == "COUNT")
        {
            b.AddOp2(Opcode.Integer, 0, aggResultReg);
        }
        else if (fn == "AVG")
        {
            b.AddOp2(Opcode.Integer, 0, aggResultReg);
            b.AddOp2(Opcode.Integer, 0, aggResultReg + 1);
        }
        else if (fn is "MIN" or "MAX")
        {
            b.AddOp2(Opcode.Null, 0, aggResultReg);
        }
        else
        {
            b.AddOp2(Opcode.Integer, 0, aggResultReg);
        }

        if (fn is "SUM" or "TOTAL" or "AVG")
        {
            EmitIncrementalFrameSum(wSorterCur, wPartStartReg, fn, argDataCol, frameStartBound, frameStartReg,
                frameEndReg, aggResultReg, sumAccumulatorReg, frameStateReg, ctx, b);
            return;
        }

        int loopIdxReg = ctx.AllocTemp();
        int tempValReg = ctx.AllocTemp();
        b.AddOp2(Opcode.SCopy, frameStartReg, loopIdxReg);

        int innerLoopTop = b.Vdbe.NOp;
        int innerEnd = b.MakeLabel();

        b.AddOp3(Opcode.Gt, loopIdxReg, innerEnd, frameEndReg);

        if (argDataCol >= 0)
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, loopIdxReg, tempValReg, argDataCol);

        switch (fn)
        {
            case "COUNT":
                if (argDataCol >= 0)
                {
                    int skipNullL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, tempValReg, skipNullL);
                    b.AddOp2(Opcode.AddImm, aggResultReg, 1);
                    b.ResolveLabel(skipNullL);
                }
                else
                    b.AddOp2(Opcode.AddImm, aggResultReg, 1);
                break;


            case "MIN":
                {
                    int skipNullL = b.MakeLabel();
                    int alreadySetL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, tempValReg, skipNullL);
                    b.AddOp2(Opcode.NotNull, aggResultReg, alreadySetL);
                    b.AddOp2(Opcode.SCopy, tempValReg, aggResultReg);
                    b.AddOp2(Opcode.Goto, 0, skipNullL);
                    b.ResolveLabel(alreadySetL);

                    b.AddOp3(Opcode.Ge, tempValReg, skipNullL, aggResultReg);
                    b.AddOp2(Opcode.SCopy, tempValReg, aggResultReg);
                    b.ResolveLabel(skipNullL);
                    break;
                }

            case "MAX":
                {
                    int skipNullL = b.MakeLabel();
                    int alreadySetL = b.MakeLabel();
                    b.AddOp2(Opcode.IsNull, tempValReg, skipNullL);
                    b.AddOp2(Opcode.NotNull, aggResultReg, alreadySetL);
                    b.AddOp2(Opcode.SCopy, tempValReg, aggResultReg);
                    b.AddOp2(Opcode.Goto, 0, skipNullL);
                    b.ResolveLabel(alreadySetL);

                    b.AddOp3(Opcode.Le, tempValReg, skipNullL, aggResultReg);
                    b.AddOp2(Opcode.SCopy, tempValReg, aggResultReg);
                    b.ResolveLabel(skipNullL);
                    break;
                }
        }

        b.AddOp2(Opcode.AddImm, loopIdxReg, 1);
        b.AddOp2(Opcode.Goto, 0, innerLoopTop);
        b.ResolveLabel(innerEnd);
    }

    private static void EmitIncrementalFrameSum(int wSorterCur, int wPartStartReg, string fn, int argDataCol,
        WindowFrameBound frameStartBound, int frameStartReg, int frameEndReg, int aggResultReg,
        int accumulatorReg, int frameStateReg, CompileContext ctx, VdbeBuilder b)
    {
        string function = fn == "AVG" ? "avg" : SumAccumulatorFunction(fn);
        int trackedPartitionReg = frameStateReg;
        int steppedThroughReg = frameStateReg + 1;
        int invertedThroughReg = frameStateReg + 2;
        int valueReg = ctx.AllocTemp();
        int boundReg = ctx.AllocTemp();

        int samePartition = b.MakeLabel();
        b.AddOp3(Opcode.Eq, trackedPartitionReg, samePartition, wPartStartReg);
        b.AddOp4Str(Opcode.AggFinal, accumulatorReg, ctx.AllocTemp(), 0, function);
        b.AddOp2(Opcode.SCopy, wPartStartReg, trackedPartitionReg);
        b.AddOp2(Opcode.SCopy, wPartStartReg, steppedThroughReg);
        b.AddOp2(Opcode.AddImm, steppedThroughReg, -1);
        b.AddOp2(Opcode.SCopy, steppedThroughReg, invertedThroughReg);
        b.ResolveLabel(samePartition);

        b.AddOp2(Opcode.SCopy, frameStartReg, boundReg);
        b.AddOp2(Opcode.AddImm, boundReg, -1);
        if (frameStartBound == WindowFrameBound.Following)
        {
            EmitFrameSteps(wSorterCur, argDataCol, steppedThroughReg, frameEndReg, valueReg, accumulatorReg, function, b);
            EmitFrameInverses(wSorterCur, argDataCol, invertedThroughReg, boundReg, steppedThroughReg, valueReg,
                accumulatorReg, function, b);
        }
        else
        {
            EmitFrameInverses(wSorterCur, argDataCol, invertedThroughReg, boundReg, steppedThroughReg, valueReg,
                accumulatorReg, function, b);
            int stepFromInside = b.MakeLabel();
            b.AddOp3(Opcode.Ge, steppedThroughReg, stepFromInside, boundReg);
            b.AddOp2(Opcode.SCopy, boundReg, steppedThroughReg);
            b.AddOp2(Opcode.SCopy, boundReg, invertedThroughReg);
            b.ResolveLabel(stepFromInside);
            EmitFrameSteps(wSorterCur, argDataCol, steppedThroughReg, frameEndReg, valueReg, accumulatorReg, function, b);
        }

        b.AddOp4Str(Opcode.AggValue, accumulatorReg, aggResultReg, 0, function);
        if (fn == "AVG")
        {
            int empty = b.MakeLabel();
            b.AddOp2(Opcode.Integer, 0, aggResultReg + 1);
            b.AddOp2(Opcode.IsNull, aggResultReg, empty);
            b.AddOp2(Opcode.Integer, 1, aggResultReg + 1);
            b.ResolveLabel(empty);
        }
    }

    private static void EmitFrameSteps(int wSorterCur, int argDataCol, int steppedThroughReg, int frameEndReg,
        int valueReg, int accumulatorReg, string function, VdbeBuilder b)
    {
        int done = b.MakeLabel();
        int top = b.Vdbe.NOp;
        b.AddOp3(Opcode.Ge, steppedThroughReg, done, frameEndReg);
        b.AddOp2(Opcode.AddImm, steppedThroughReg, 1);
        EmitFrameRowValue(wSorterCur, argDataCol, steppedThroughReg, valueReg, b);
        b.AddOp4Str(Opcode.AggStep, 1, valueReg, accumulatorReg, function);
        b.AddOp2(Opcode.Goto, 0, top);
        b.ResolveLabel(done);
    }

    private static void EmitFrameInverses(int wSorterCur, int argDataCol, int invertedThroughReg, int boundReg,
        int steppedThroughReg, int valueReg, int accumulatorReg, string function, VdbeBuilder b)
    {
        int done = b.MakeLabel();
        int top = b.Vdbe.NOp;
        b.AddOp3(Opcode.Ge, invertedThroughReg, done, boundReg);
        b.AddOp3(Opcode.Ge, invertedThroughReg, done, steppedThroughReg);
        b.AddOp2(Opcode.AddImm, invertedThroughReg, 1);
        EmitFrameRowValue(wSorterCur, argDataCol, invertedThroughReg, valueReg, b);
        b.AddOp4Str(Opcode.AggInverse, 1, valueReg, accumulatorReg, function);
        b.AddOp2(Opcode.Goto, 0, top);
        b.ResolveLabel(done);
    }

    private static void EmitFrameRowValue(int wSorterCur, int argDataCol, int rowReg, int valueReg, VdbeBuilder b)
    {
        if (argDataCol >= 0)
            b.AddOp4Int(Opcode.SorterRow, wSorterCur, rowReg, valueReg, argDataCol);
        else
            b.AddOp2(Opcode.Null, 0, valueReg);
    }
}
