using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static void EnsureSingleWindowOrdering(List<Expr> windowFunctions)
    {
        string? ordering = null;
        foreach (var function in windowFunctions)
        {
            string current = DescribeWindowOrdering(function.Over);
            if (ordering == null)
                ordering = current;
            else if (!string.Equals(ordering, current, StringComparison.OrdinalIgnoreCase))
                throw new SatsaviException(
                    "window functions with different PARTITION BY or ORDER BY in one SELECT are not supported");
        }
    }

    private static string DescribeWindowOrdering(WindowSpec? spec)
    {
        var text = new System.Text.StringBuilder();
        if (spec?.PartitionBy != null)
        {
            foreach (var expr in spec.PartitionBy)
                text.Append(StatementSerializer.ExprToSql(expr)).Append(',');
        }
        text.Append('|');
        if (spec?.OrderBy != null)
        {
            foreach (var item in spec.OrderBy)
                text.Append(StatementSerializer.ExprToSql(item.Expr)).Append(item.Desc ? " DESC," : ",");
        }
        return text.ToString();
    }

    private static void ExpandUnorderedPeerFrames(List<Expr> windowFunctions)
    {
        foreach (var function in windowFunctions)
        {
            var spec = function.Over;
            if (spec == null || spec.OrderBy is { Count: > 0 } || spec.FrameType == WindowFrameType.Rows)
                continue;
            if (spec.FrameStart is not (WindowFrameBound.UnboundedPreceding or WindowFrameBound.CurrentRow) ||
                spec.FrameEnd is not (WindowFrameBound.CurrentRow or WindowFrameBound.UnboundedFollowing))
                continue;

            function.Over = new WindowSpec
            {
                WindowName = spec.WindowName,
                PartitionBy = spec.PartitionBy,
                OrderBy = spec.OrderBy,
                FrameType = WindowFrameType.Rows,
                FrameStart = WindowFrameBound.UnboundedPreceding,
                FrameEnd = WindowFrameBound.UnboundedFollowing,
            };
        }
    }

    private static void RewriteWindowSumTotal(Expr? expr)
    {
        if (expr == null)
            return;

        if (expr.Kind == ExprKind.Function && expr.Over != null && expr.Args is { Count: 1 } &&
            (string.Equals(expr.Name, "SUM", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(expr.Name, "TOTAL", StringComparison.OrdinalIgnoreCase)))
        {
            var call = new Expr
            {
                Kind = ExprKind.Function,
                Name = expr.Name,
                Args = expr.Args,
                Distinct = expr.Distinct,
                Over = expr.Over,
                Filter = expr.Filter,
            };
            bool isTotal = string.Equals(expr.Name, "TOTAL", StringComparison.OrdinalIgnoreCase);
            expr.Name = null;
            expr.Over = null;
            expr.Filter = null;
            expr.Distinct = false;
            if (isTotal)
            {
                expr.Kind = ExprKind.Binary;
                expr.Name = "+";
                expr.Args = new List<Expr> { call, new Expr { Kind = ExprKind.Lit_Float, FloatVal = 0.0 } };
                return;
            }

            var count = new Expr
            {
                Kind = ExprKind.Function,
                Name = "COUNT",
                Args = call.Args,
                Distinct = call.Distinct,
                Over = call.Over,
                Filter = call.Filter,
            };
            expr.Kind = ExprKind.Case;
            expr.LeftExpr = null;
            expr.Args = new List<Expr>
            {
                new Expr { Kind = ExprKind.Binary, Name = "=", Args = new List<Expr> { count, new Expr { Kind = ExprKind.Lit_Int, IntVal = 0 } } },
                new Expr { Kind = ExprKind.Lit_Null },
                call,
            };
            return;
        }

        if (expr.Args != null)
            foreach (var arg in expr.Args)
                RewriteWindowSumTotal(arg);
        RewriteWindowSumTotal(expr.LeftExpr);
    }

    private static bool TryCompilePhysicalWindowSelect(
        Select sel,
        PhysicalResultShape resultShape,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        if (!resultShape.HasWindowFunctions || resultShape.IsAggregate)
            return false;

        var resultExprs = resultShape.ResultExprs;
        int nCols = resultShape.ColumnCount;
        foreach (var rc in resultExprs)
            RewriteWindowSumTotal(rc.Expression);

        var windowFunctions = new List<Expr>(8);
        foreach (var rc in resultExprs)
            CollectWindowFuncExprs(rc.Expression, windowFunctions);
        EnsureSingleWindowOrdering(windowFunctions);
        ExpandUnorderedPeerFrames(windowFunctions);

        List<OrderByItem>? overOrderBy = null;
        List<Expr>? partitionBy = null;
        foreach (var rc in resultExprs)
        {
            if (overOrderBy == null)
            {
                var found = FindWindowFuncWithOverOrderBy(rc.Expression);
                if (found != null) overOrderBy = found.Over!.OrderBy;
            }
            if (partitionBy == null)
            {
                var found = FindWindowFuncWithOverPartition(rc.Expression);
                if (found != null) partitionBy = found.Over!.PartitionBy;
            }
            if (overOrderBy != null && partitionBy != null) break;
        }
        overOrderBy ??= new List<OrderByItem>();
        partitionBy ??= new List<Expr>();
        int nWinOrderBy = overOrderBy.Count;
        int nPartitionBy = partitionBy.Count;
        int nSortKey = nPartitionBy + nWinOrderBy;

        var nonWinCols = new List<ResultColumn>(resultExprs.Count);
        foreach (var re in resultExprs)
            if (!HasWindowFunc(re.Expression)) nonWinCols.Add(re);
        int nNonWin = nonWinCols.Count;

        var lagLeadArgExprs = new List<Expr>(8);
        var lagLeadSorterCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);

        var aggWinFuncs = new List<(Expr expr, string name, int argDataCol)>(8);
        var aggWinArgExprs = new List<Expr>(8);
        var aggWinArgCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        var winAggNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "SUM", "AVG", "COUNT", "MIN", "MAX", "TOTAL" };

        var tempWinExprs = new List<Expr>(8);
        bool needsTotalRowsFromExprs = false, needsCumeDist = false;

        foreach (var re in resultExprs)
        {
            tempWinExprs.Clear();
            CollectWindowFuncExprs(re.Expression, tempWinExprs);
            foreach (var e in tempWinExprs)
            {
                var eName = e.Name;
                if (eName != null)
                {
                    if (eName.Equals("NTILE", StringComparison.OrdinalIgnoreCase) ||
                        eName.Equals("PERCENT_RANK", StringComparison.OrdinalIgnoreCase))
                        needsTotalRowsFromExprs = true;
                    if (eName.Equals("CUME_DIST", StringComparison.OrdinalIgnoreCase))
                    { needsTotalRowsFromExprs = true; needsCumeDist = true; }
                }

                if (e.Over == null || !winAggNames.Contains(eName ?? "")) continue;
                if (aggWinArgCols.ContainsKey(e)) continue;
                Expr? argExpr = (e.Args?.Count >= 1
                    && !(string.Equals(eName, "COUNT", StringComparison.OrdinalIgnoreCase)
                         && e.Args[0].Kind == ExprKind.Star))
                    ? e.Args[0] : null;
                int dataCol;
                if (argExpr != null)
                {
                    if (!aggWinArgCols.TryGetValue(argExpr, out dataCol))
                    {
                        dataCol = nNonWin + lagLeadArgExprs.Count + aggWinArgExprs.Count;
                        aggWinArgCols[argExpr] = dataCol;
                        aggWinArgExprs.Add(argExpr);
                    }
                }
                else
                {
                    dataCol = -1;
                }
                aggWinArgCols[e] = dataCol;
                aggWinFuncs.Add((e, eName!, dataCol));
            }
        }

        foreach (var re in resultExprs)
        {
            tempWinExprs.Clear();
            CollectWindowFuncExprs(re.Expression, tempWinExprs);
            foreach (var e in tempWinExprs)
            {
                if (e.Args?.Count >= 1 &&
                    (string.Equals(e.Name, "LAG", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(e.Name, "LEAD", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!lagLeadSorterCols.ContainsKey(e))
                    {
                        lagLeadSorterCols[e] = nNonWin + lagLeadArgExprs.Count + aggWinArgExprs.Count;
                        lagLeadArgExprs.Add(e.Args[0]);
                    }
                }
            }
        }
        int nStoredData = nNonWin + aggWinArgExprs.Count + lagLeadArgExprs.Count;

        var firstLastNthArgExprs = new List<Expr>();
        var firstLastNthSorterCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        var flnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "FIRST_VALUE", "LAST_VALUE", "NTH_VALUE" };
        foreach (var re in resultExprs)
        {
            tempWinExprs.Clear();
            CollectWindowFuncExprs(re.Expression, tempWinExprs);
            foreach (var e in tempWinExprs)
            {
                if (!flnNames.Contains(e.Name ?? "") || e.Args?.Count < 1) continue;
                if (!firstLastNthSorterCols.ContainsKey(e))
                {
                    int dataColFln = nStoredData + firstLastNthArgExprs.Count;
                    firstLastNthSorterCols[e] = dataColFln;
                    firstLastNthArgExprs.Add(e.Args![0]);
                }
            }
        }
        nStoredData += firstLastNthArgExprs.Count;

        var outerOBStoredExprs = new List<Expr>();
        int outerOBStoredOffset = nStoredData;
        if ((sel.OrderBy?.Count ?? 0) > 0)
        {
            foreach (var ob in sel.OrderBy!)
                outerOBStoredExprs.Add(ob.Expr);
            nStoredData += outerOBStoredExprs.Count;
        }

        bool needsTotalRows = needsTotalRowsFromExprs || (nSortKey > 0 && aggWinFuncs.Count > 0) ||
                              lagLeadArgExprs.Count > 0 || firstLastNthArgExprs.Count > 0;
        if (!needsTotalRows)
            foreach (var f in aggWinFuncs)
            {
                var over = f.expr.Over;
                if (over?.FrameEnd == WindowFrameBound.UnboundedFollowing ||
                    over?.FrameStart == WindowFrameBound.UnboundedFollowing ||
                    over?.FrameEnd == WindowFrameBound.Following ||
                    over?.FrameStart == WindowFrameBound.Following)
                { needsTotalRows = true; break; }
            }

        int wSorterCur = cursorCount++;
        b.AllocCursor(wSorterCur + 1);
        var wDescFlags = new int[Math.Max(nSortKey, 1)];
        for (int k = 0; k < nWinOrderBy; k++)
            wDescFlags[nPartitionBy + k] = overOrderBy[k].Desc ? 1 : 0;
        b.AddOp4(Opcode.SorterOpen, wSorterCur, Math.Max(nSortKey, 1), 0,
                 new P4Union { Ai = wDescFlags },
                 P4Type.IntArray);

        int wSortBase = ctx.AllocTemp(Math.Max(nSortKey, 1) + Math.Max(nStoredData, 1));
        var wLoopTops = new List<int>();

        var wJoinOnConds = new Expr?[cursorMap.Count];
        for (int i = 1; i < cursorMap.Count; i++)
        {
            var fi = sel.From.Count > i ? sel.From[i] : null;
            if (fi != null) wJoinOnConds[i] = BuildJoinCondExpr(fi);
        }

        for (int i = 0; i < cursorMap.Count; i++)
        {
            var (wcur, wendLabel) = cursorMap[i];
            b.AddOp2(Opcode.Rewind, wcur, wendLabel);
            wLoopTops.Add(b.Vdbe.NOp);
        }

        int wSkipLabel = b.MakeLabel();

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (wJoinOnConds[i] == null) continue;
            int condR = ctx.AllocTemp();
            ExprCompiler.Compile(wJoinOnConds[i]!, condR, ctx);
            b.AddOp2(Opcode.IfNot, condR, wSkipLabel);
        }
        if (sel.Where != null)
        {
            int wCondReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Where, wCondReg, ctx);
            b.AddOp2(Opcode.IfNot, wCondReg, wSkipLabel);
        }

        int sorterKeySlots = Math.Max(nSortKey, 1);
        if (nSortKey == 0)
            b.AddOp2(Opcode.Null, 0, wSortBase);
        for (int k = 0; k < nPartitionBy; k++)
            ExprCompiler.Compile(partitionBy[k], wSortBase + k, ctx);
        for (int k = 0; k < nWinOrderBy; k++)
            ExprCompiler.Compile(overOrderBy[k].Expr, wSortBase + nPartitionBy + k, ctx);

        for (int k = 0; k < nNonWin; k++)
            ExprCompiler.Compile(nonWinCols[k].Expression!, wSortBase + sorterKeySlots + k, ctx);

        for (int k = 0; k < aggWinArgExprs.Count; k++)
            ExprCompiler.Compile(aggWinArgExprs[k], wSortBase + sorterKeySlots + nNonWin + k, ctx);

        for (int k = 0; k < lagLeadArgExprs.Count; k++)
            ExprCompiler.Compile(lagLeadArgExprs[k], wSortBase + sorterKeySlots + nNonWin + aggWinArgExprs.Count + k, ctx);

        int flnBaseOff = nNonWin + aggWinArgExprs.Count + lagLeadArgExprs.Count;
        for (int k = 0; k < firstLastNthArgExprs.Count; k++)
            ExprCompiler.Compile(firstLastNthArgExprs[k], wSortBase + sorterKeySlots + flnBaseOff + k, ctx);
        for (int k = 0; k < outerOBStoredExprs.Count; k++)
            ExprCompiler.Compile(outerOBStoredExprs[k], wSortBase + sorterKeySlots + outerOBStoredOffset + k, ctx);
        b.AddOp3(Opcode.SorterInsert, wSorterCur, wSortBase, Math.Max(nSortKey, 1) + nStoredData);

        b.ResolveLabel(wSkipLabel);
        for (int i = cursorMap.Count - 1; i >= 0; i--)
        {
            var (wcur, wendLabel) = cursorMap[i];
            b.AddOp2(Opcode.Next, wcur, wLoopTops[i]);
            b.ResolveLabel(wendLabel);
        }

        b.AddOp1(Opcode.SorterSort, wSorterCur);

        var windowAggRegs = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        var sumAccumulators = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        var frameSumStates = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        foreach (var (aggExpr, aggFn, _) in aggWinFuncs)
        {
            string fn = aggFn.ToUpperInvariant();
            if (fn is "SUM" or "TOTAL" or "AVG")
            {
                sumAccumulators[aggExpr] = ctx.AllocTemp();
                int frameState = ctx.AllocTemp(3);
                b.AddOp2(Opcode.Integer, -1, frameState);
                b.AddOp2(Opcode.Integer, -1, frameState + 1);
                frameSumStates[aggExpr] = frameState;
            }
            if (fn == "AVG")
            {
                int sumR = ctx.AllocTemp();
                int cntR = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, sumR);
                b.AddOp2(Opcode.Integer, 0, cntR);
                windowAggRegs[aggExpr] = sumR;
            }
            else if (fn == "COUNT")
            {
                int cntR = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, cntR);
                windowAggRegs[aggExpr] = cntR;
            }
            else if (fn is "MIN" or "MAX")
            {
                int minMaxR = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, minMaxR);
                windowAggRegs[aggExpr] = minMaxR;
            }
            else
            {
                int sumR = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, sumR);
                windowAggRegs[aggExpr] = sumR;
            }
        }
        ctx.WindowAggRegs = windowAggRegs.Count > 0 ? windowAggRegs : null;

        var rangeRunningRegs = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
        if (nWinOrderBy > 0)
        {
            foreach (var (aggExpr, aggFn, _) in aggWinFuncs)
            {
                if (!IsRangeIncrementalOptimized(aggExpr.Over, aggFn)) continue;
                int runR = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, runR);
                rangeRunningRegs[aggExpr] = runR;
            }
        }

        int wCounterReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, wCounterReg);
        ctx.WindowCounterReg = wCounterReg;

        int wRowIdxReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, -1, wRowIdxReg);

        int wAbsRowIdxReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, -1, wAbsRowIdxReg);

        int wPartStartReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, wPartStartReg);

        int wRankReg = ctx.AllocTemp();
        int wDenseRankReg = ctx.AllocTemp();
        int isFirstRowReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 1, wRankReg);
        b.AddOp2(Opcode.Integer, 1, wDenseRankReg);
        b.AddOp2(Opcode.Integer, 1, isFirstRowReg);
        ctx.WindowRankReg = wRankReg;
        ctx.WindowDenseRankReg = wDenseRankReg;

        int curKeyBase = -1;
        int prevKeyBase = -1;
        if (nSortKey > 0)
        {
            curKeyBase = ctx.AllocTemp(nSortKey);
            prevKeyBase = ctx.AllocTemp(nSortKey);
            for (int k = 0; k < nSortKey; k++)
                b.AddOp2(Opcode.Null, 0, prevKeyBase + k);
            ctx.WindowPrevKeyBase = prevKeyBase;
            ctx.WindowCurKeyBase = curKeyBase;
            ctx.WindowNOrderBy = nSortKey;
        }

        ctx.WindowSorterCur = wSorterCur;
        ctx.WindowPartStartReg = wPartStartReg;
        ctx.WindowLagLeadSorterCols = lagLeadSorterCols;
        ctx.WindowFirstLastNthSorterCols = firstLastNthSorterCols.Count > 0
                                            ? firstLastNthSorterCols : null;

        int wTotalRowsReg = -1;
        if (needsTotalRows)
        {
            wTotalRowsReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, wTotalRowsReg);
            int preScanEndLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, wSorterCur, preScanEndLabel);
            int preScanTop = b.Vdbe.NOp;
            b.AddOp2(Opcode.AddImm, wTotalRowsReg, 1);
            b.AddOp2(Opcode.SorterNext, wSorterCur, preScanTop);
            b.ResolveLabel(preScanEndLabel);
            ctx.WindowTotalRowsReg = wTotalRowsReg;
        }

        bool needsPerPartitionTotal = needsTotalRows && nPartitionBy > 0;
        int wPartTotalRowsReg = -1;
        if (needsPerPartitionTotal)
        {
            wPartTotalRowsReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 1, wPartTotalRowsReg);
            ctx.WindowTotalRowsReg = wPartTotalRowsReg;
        }

        int wCumeDistNumReg = -1;
        if (needsCumeDist)
        {
            wCumeDistNumReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 1, wCumeDistNumReg);
            ctx.WindowCumeDistNumReg = wCumeDistNumReg;
        }

        bool needsPartEnd = nPartitionBy > 0 && wTotalRowsReg >= 0;
        int wPartEndReg = -1;
        if (needsPartEnd)
        {
            wPartEndReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, wPartEndReg);
            ctx.WindowPartLastReg = wPartEndReg;
        }
        else if (wTotalRowsReg >= 0)
        {
            ctx.WindowPartLastReg = ctx.AllocTemp();
            b.AddOp2(Opcode.SCopy, wTotalRowsReg, ctx.WindowPartLastReg);
            b.AddOp2(Opcode.AddImm, ctx.WindowPartLastReg, -1);
        }
        ctx.WindowRowReg = wTotalRowsReg >= 0 ? wAbsRowIdxReg : -1;

        int orderBySorterKeyIdx = nPartitionBy;

        int wSortEndLabel = b.MakeLabel();


        bool hasOuterOrderBy = (sel.OrderBy?.Count ?? 0) > 0;
        int outerSortCur = -1;
        int outerSortBase = -1;
        int nOuterOB = sel.OrderBy?.Count ?? 0;
        if (hasOuterOrderBy)
        {
            outerSortCur = cursorCount++;
            b.AllocCursor(outerSortCur + 1);
            var outerDescFlags = new int[nOuterOB];
            var outerCollFlags = new string?[nOuterOB];
            for (int k = 0; k < nOuterOB; k++)
            {
                outerDescFlags[k] = sel.OrderBy![k].Desc ? 1 : 0;
                outerCollFlags[k] = ExprCompiler.GetOrderByCollation(sel.OrderBy[k].Expr, ctx);
            }
            b.AddOp4(Opcode.SorterOpen, outerSortCur, nOuterOB, 0,
                     new P4Union { Ai = outerDescFlags, P = outerCollFlags }, P4Type.IntArray);
            outerSortBase = ctx.AllocTemp(nOuterOB + nCols);
        }

        int wLimitReg = -1;
        int wOffsetReg = -1;
        bool hasWLimit = sel.Limit != null;
        int wLimitHitLabel = hasWLimit ? b.MakeLabel() : -1;
        if (sel.Limit != null)
        {
            wLimitReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Limit, wLimitReg, ctx);
            int wLimitZeroLabel = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, wLimitReg, wLimitZeroLabel);
            int wLimitSkipZero = b.MakeLabel();
            b.AddOp2(Opcode.Goto, 0, wLimitSkipZero);
            b.ResolveLabel(wLimitZeroLabel);
            b.AddOp0(Opcode.Halt);
            b.ResolveLabel(wLimitSkipZero);
        }
        if (sel.Offset != null)
        {
            wOffsetReg = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Offset, wOffsetReg, ctx);
        }

        b.AddOp2(Opcode.Rewind, wSorterCur, wSortEndLabel);
        int wSortLoopTop = b.Vdbe.NOp;

        b.AddOp2(Opcode.AddImm, wCounterReg, 1);
        b.AddOp2(Opcode.AddImm, wRowIdxReg, 1);
        b.AddOp2(Opcode.AddImm, wAbsRowIdxReg, 1);

        if (nSortKey > 0)
        {
            b.AddOp3(Opcode.SorterKeys, wSorterCur, curKeyBase, nSortKey);

            int firstRowLabel = b.MakeLabel();
            int partChangedLabel = b.MakeLabel();
            int orderChangedLabel = b.MakeLabel();
            int notChangedLabel = b.MakeLabel();

            b.AddOp2(Opcode.If, isFirstRowReg, firstRowLabel);


            if (nPartitionBy > 0)
            {
                for (int k = 0; k < nPartitionBy; k++)
                    b.AddOp3(Opcode.NeNull, prevKeyBase + k, partChangedLabel, curKeyBase + k);
            }

            if (nWinOrderBy > 0)
            {
                for (int k = 0; k < nWinOrderBy; k++)
                    b.AddOp3(Opcode.NeNull, prevKeyBase + nPartitionBy + k, orderChangedLabel, curKeyBase + nPartitionBy + k);
            }
            b.AddOp2(Opcode.Goto, 0, notChangedLabel);


            b.ResolveLabel(orderChangedLabel);
            b.AddOp2(Opcode.SCopy, wCounterReg, wRankReg);
            b.AddOp2(Opcode.AddImm, wDenseRankReg, 1);
            for (int k = 0; k < nSortKey; k++)
                b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
            if (needsCumeDist && wCumeDistNumReg >= 0)
                EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                    wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);
            b.AddOp2(Opcode.Goto, 0, notChangedLabel);


            b.ResolveLabel(partChangedLabel);
            b.AddOp2(Opcode.Integer, 1, wCounterReg);
            b.AddOp2(Opcode.Integer, 1, wRankReg);
            b.AddOp2(Opcode.Integer, 1, wDenseRankReg);
            b.AddOp2(Opcode.Integer, 0, wRowIdxReg);
            b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, wPartStartReg);

            foreach (var (wAggExpr, wAggFn, _) in aggWinFuncs)
            {
                if (!IsDefaultFrame(wAggExpr.Over)) continue;
                int runReg = windowAggRegs[wAggExpr];
                string wFn = wAggFn.ToUpperInvariant();
                if (sumAccumulators.TryGetValue(wAggExpr, out int resetAccumulator))
                    EmitSumAccumulatorReset(resetAccumulator, wFn, ctx, b);
                if (wFn is "COUNT" or "SUM" or "TOTAL")
                    b.AddOp2(Opcode.Integer, 0, runReg);
                else if (wFn == "AVG")
                { b.AddOp2(Opcode.Integer, 0, runReg); b.AddOp2(Opcode.Integer, 0, runReg + 1); }
                else if (wFn is "MIN" or "MAX")
                    b.AddOp2(Opcode.Null, 0, runReg);
            }
            foreach (var (wAggExpr2, wAggFn2, _) in aggWinFuncs)
            {
                if (!rangeRunningRegs.TryGetValue(wAggExpr2, out int rr))
                    continue;
                b.AddOp2(Opcode.Integer, 0, rr);
                if (sumAccumulators.TryGetValue(wAggExpr2, out int rangeAccumulator))
                    EmitSumAccumulatorReset(rangeAccumulator, wAggFn2.ToUpperInvariant(), ctx, b);
            }
            for (int k = 0; k < nSortKey; k++)
                b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
            if (needsPartEnd)
                EmitPartitionEndScan(wSorterCur, wAbsRowIdxReg, wPartEndReg,
                    wTotalRowsReg, curKeyBase, nPartitionBy, ctx, b);
            if (needsPerPartitionTotal && wPartTotalRowsReg >= 0)
                EmitPartitionRowCountScan(wSorterCur, wAbsRowIdxReg, wTotalRowsReg,
                    curKeyBase, nPartitionBy, wPartTotalRowsReg, ctx, b);
            if (needsCumeDist && wCumeDistNumReg >= 0)
                EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                    wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);
            b.AddOp2(Opcode.Goto, 0, notChangedLabel);


            b.ResolveLabel(firstRowLabel);
            for (int k = 0; k < nSortKey; k++)
                b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
            b.AddOp2(Opcode.Integer, 0, isFirstRowReg);
            if (needsPartEnd)
                EmitPartitionEndScan(wSorterCur, wAbsRowIdxReg, wPartEndReg,
                    wTotalRowsReg, curKeyBase, nPartitionBy, ctx, b);
            if (needsPerPartitionTotal && wPartTotalRowsReg >= 0)
                EmitPartitionRowCountScan(wSorterCur, wAbsRowIdxReg, wTotalRowsReg,
                    curKeyBase, nPartitionBy, wPartTotalRowsReg, ctx, b);
            if (needsCumeDist && wCumeDistNumReg >= 0)
                EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                    wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);

            b.ResolveLabel(notChangedLabel);
        }

        int nAllStoredData = nStoredData;
        int wDataBase = ctx.AllocTemp(Math.Max(nAllStoredData, 1));
        if (nAllStoredData > 0)
            b.AddOp3(Opcode.SorterData, wSorterCur, wDataBase, nAllStoredData);

        if (windowAggRegs.Count > 0)
        {

            int nAggArgCols = aggWinArgExprs.Count;
            int aggArgBase = nAggArgCols > 0 ? wDataBase + nNonWin : -1;

            foreach (var (aggExpr, aggFn, argDataCol) in aggWinFuncs)
            {

                if (!IsDefaultFrame(aggExpr.Over)) continue;

                string fn = aggFn.ToUpperInvariant();
                int runReg = windowAggRegs[aggExpr];

                if (fn == "COUNT")
                {
                    b.AddOp2(Opcode.AddImm, runReg, 1);
                }
                else if (fn == "AVG")
                {

                    if (argDataCol >= 0 && aggArgBase >= 0)
                    {
                        int argReg = aggArgBase + (argDataCol - nNonWin);
                        EmitSumAccumulatorStep(sumAccumulators[aggExpr], argReg, runReg, "AVG", b);
                        int skipNullL = b.MakeLabel();
                        b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                        b.AddOp2(Opcode.AddImm, runReg + 1, 1);
                        b.ResolveLabel(skipNullL);
                    }
                }
                else if (fn is "SUM" or "TOTAL")
                {
                    if (argDataCol >= 0 && aggArgBase >= 0)
                    {
                        int argReg = aggArgBase + (argDataCol - nNonWin);
                        EmitSumAccumulatorStep(sumAccumulators[aggExpr], argReg, runReg, fn, b);
                    }
                }
                else if (fn == "MIN")
                {
                    if (argDataCol >= 0 && aggArgBase >= 0)
                    {
                        int argReg = aggArgBase + (argDataCol - nNonWin);
                        int skipNullL = b.MakeLabel();
                        b.AddOp2(Opcode.IsNull, argReg, skipNullL);

                        int alreadySetL = b.MakeLabel();
                        b.AddOp2(Opcode.NotNull, runReg, alreadySetL);
                        b.AddOp2(Opcode.SCopy, argReg, runReg);
                        b.AddOp2(Opcode.Goto, 0, skipNullL);
                        b.ResolveLabel(alreadySetL);

                        b.AddOp3(Opcode.Ge, argReg, skipNullL, runReg);
                        b.AddOp2(Opcode.SCopy, argReg, runReg);
                        b.ResolveLabel(skipNullL);
                    }
                }
                else if (fn == "MAX")
                {
                    if (argDataCol >= 0 && aggArgBase >= 0)
                    {
                        int argReg = aggArgBase + (argDataCol - nNonWin);
                        int skipNullL = b.MakeLabel();
                        b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                        int alreadySetL = b.MakeLabel();
                        b.AddOp2(Opcode.NotNull, runReg, alreadySetL);
                        b.AddOp2(Opcode.SCopy, argReg, runReg);
                        b.AddOp2(Opcode.Goto, 0, skipNullL);
                        b.ResolveLabel(alreadySetL);

                        b.AddOp3(Opcode.Le, argReg, skipNullL, runReg);
                        b.AddOp2(Opcode.SCopy, argReg, runReg);
                        b.ResolveLabel(skipNullL);
                    }
                }
            }

            if (rangeRunningRegs.Count > 0)
            {
                foreach (var (aggExpr, aggFn, argDataCol) in aggWinFuncs)
                {
                    if (!rangeRunningRegs.TryGetValue(aggExpr, out int rangeRunReg)) continue;
                    string fn = aggFn.ToUpperInvariant();
                    int resultReg = windowAggRegs[aggExpr];

                    if (fn == "COUNT")
                    {
                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                            b.AddOp2(Opcode.AddImm, rangeRunReg, 1);
                            b.ResolveLabel(skipNullL);
                        }
                        else
                            b.AddOp2(Opcode.AddImm, rangeRunReg, 1);
                    }
                    else if (fn is "SUM" or "TOTAL")
                    {
                        EmitRangePeerGroupSum(wSorterCur, wAbsRowIdxReg, wPartEndReg, wTotalRowsReg,
                            curKeyBase, nSortKey, argDataCol, frameSumStates[aggExpr] + 1, sumAccumulators[aggExpr],
                            resultReg, SumAccumulatorFunction(fn), ctx, b);
                        continue;
                    }

                    int peerExtraReg = ctx.AllocTemp();
                    EmitRangeForwardPeerScan(
                        wSorterCur, wAbsRowIdxReg, wPartEndReg, wTotalRowsReg,
                        curKeyBase, nSortKey, fn, argDataCol,
                        peerExtraReg, ctx, b);

                    b.AddOp3(Opcode.Add, rangeRunReg, peerExtraReg, resultReg);
                }
            }
        }

        foreach (var (aggExpr, aggFn, argDataCol) in aggWinFuncs)
        {
            if (IsDefaultFrame(aggExpr.Over)) continue;
            if (rangeRunningRegs.ContainsKey(aggExpr)) continue;
            var spec = aggExpr.Over!;
            EmitFrameWindowAgg(
                wSorterCur, wAbsRowIdxReg, wPartStartReg, wTotalRowsReg, wPartEndReg,
                aggFn, argDataCol,
                spec.FrameStartOffset, spec.FrameEndOffset,
                spec.FrameStart, spec.FrameEnd,
                spec.FrameType, orderBySorterKeyIdx, curKeyBase, nSortKey,
                windowAggRegs[aggExpr],
                sumAccumulators.TryGetValue(aggExpr, out int frameAccumulator) ? frameAccumulator : -1,
                frameSumStates.TryGetValue(aggExpr, out int frameState) ? frameState : -1,
                ctx, b);
        }



        if (firstLastNthSorterCols.Count > 0)
        {
            var valueFrames = new Dictionary<Expr, (int Start, int End)>(ReferenceEqualityComparer.Instance);
            foreach (var valueExpr in firstLastNthSorterCols.Keys)
            {
                var spec = valueExpr.Over!;
                valueFrames[valueExpr] = EmitFrameBounds(wSorterCur, wAbsRowIdxReg, wPartStartReg, wTotalRowsReg,
                    wPartEndReg, spec.FrameStartOffset, spec.FrameEndOffset, spec.FrameStart, spec.FrameEnd,
                    spec.FrameType, orderBySorterKeyIdx, curKeyBase, nSortKey, ctx, b);
            }
            ctx.WindowValueFrames = valueFrames;
        }

        var winResultMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var winResultExprMap = new Dictionary<Expr, int>();
        for (int k = 0; k < nNonWin; k++)
        {
            AddHavingResultMapping(winResultMap, winResultExprMap, nonWinCols[k].Expression, wDataBase + k);
        }

        for (int k = 0; k < aggWinArgExprs.Count; k++)
        {
            AddHavingResultMapping(winResultMap, winResultExprMap, aggWinArgExprs[k], wDataBase + nNonWin + k);
        }

        for (int k = 0; k < lagLeadArgExprs.Count; k++)
        {
            AddHavingResultMapping(winResultMap, winResultExprMap, lagLeadArgExprs[k], wDataBase + nNonWin + aggWinArgExprs.Count + k);
        }

        int wResultBase = ctx.AllocTemp(nCols);

        ctx.HavingResultMap = winResultMap.Count > 0 ? winResultMap : null;
        ctx.HavingResultExprMap = winResultExprMap.Count > 0 ? winResultExprMap : null;

        int nonWinIdx = 0;
        for (int i = 0; i < nCols; i++)
        {
            if (HasWindowFunc(resultExprs[i].Expression))
                ExprCompiler.Compile(resultExprs[i].Expression!, wResultBase + i, ctx);
            else
            {
                b.AddOp2(Opcode.SCopy, wDataBase + nonWinIdx, wResultBase + i);
                nonWinIdx++;
            }
        }


        for (int k = 0; k < nCols; k++)
        {
            if (resultExprs[k].Alias != null)
                winResultMap[resultExprs[k].Alias!] = wResultBase + k;
            AddHavingResultMapping(winResultMap, winResultExprMap, resultExprs[k].Expression, wResultBase + k);
        }
        ctx.HavingResultMap = winResultMap.Count > 0 ? winResultMap : null;
        ctx.HavingResultExprMap = winResultExprMap.Count > 0 ? winResultExprMap : null;

        if (hasOuterOrderBy)
        {
            for (int k = 0; k < nOuterOB; k++)
            {
                if (HasWindowFunc(sel.OrderBy![k].Expr))
                    ExprCompiler.Compile(sel.OrderBy[k].Expr, outerSortBase + k, ctx);
                else
                    b.AddOp2(Opcode.SCopy, wDataBase + outerOBStoredOffset + k, outerSortBase + k);
            }
            for (int k = 0; k < nCols; k++)
                b.AddOp2(Opcode.SCopy, wResultBase + k, outerSortBase + nOuterOB + k);
            b.AddOp3(Opcode.SorterInsert, outerSortCur, outerSortBase, nOuterOB + nCols);
        }
        else
        {
            int wSkipRowLabel = -1;
            if (wOffsetReg >= 0)
            {
                wSkipRowLabel = b.MakeLabel();
                int wDontSkipLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, wOffsetReg, wDontSkipLabel);
                b.AddOp2(Opcode.AddImm, wOffsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, wSkipRowLabel);
                b.ResolveLabel(wDontSkipLabel);
            }
            b.AddOp2(Opcode.ResultRow, wResultBase, nCols);
            if (wLimitReg >= 0)
                b.AddOp2(Opcode.DecrJumpZero, wLimitReg, wLimitHitLabel);
            if (wSkipRowLabel != -1)
                b.ResolveLabel(wSkipRowLabel);
        }
        ctx.HavingResultMap = null;
        ctx.HavingResultExprMap = null;

        b.AddOp2(Opcode.SorterNext, wSorterCur, wSortLoopTop);
        if (hasWLimit && !hasOuterOrderBy)
            b.ResolveLabel(wLimitHitLabel);
        b.ResolveLabel(wSortEndLabel);

        if (hasOuterOrderBy)
        {
            int outerDrainBase = ctx.AllocTemp(nCols);
            b.AddOp1(Opcode.SorterSort, outerSortCur);
            int outerDrainEnd = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, outerSortCur, outerDrainEnd);
            int outerDrainTop = b.Vdbe.NOp;
            b.AddOp3(Opcode.SorterData, outerSortCur, outerDrainBase, nCols);
            int outerSkipRowLabel = -1;
            if (wOffsetReg >= 0)
            {
                outerSkipRowLabel = b.MakeLabel();
                int outerDontSkipLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, wOffsetReg, outerDontSkipLabel);
                b.AddOp2(Opcode.AddImm, wOffsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, outerSkipRowLabel);
                b.ResolveLabel(outerDontSkipLabel);
            }
            b.AddOp2(Opcode.ResultRow, outerDrainBase, nCols);
            if (wLimitReg >= 0)
                b.AddOp2(Opcode.DecrJumpZero, wLimitReg, wLimitHitLabel);
            if (outerSkipRowLabel != -1)
                b.ResolveLabel(outerSkipRowLabel);
            b.AddOp2(Opcode.SorterNext, outerSortCur, outerDrainTop);
            b.ResolveLabel(outerDrainEnd);
            if (hasWLimit)
                b.ResolveLabel(wLimitHitLabel);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(nCols);
        for (int i = 0; i < nCols; i++)
        {
            string colName = resultExprs[i].Alias
                ?? ExprToName(resultExprs[i].Expression)
                ?? $"col{i}";
            b.SetColName(i, 0, colName);
        }
        return true;
    }

    private static string SumAccumulatorFunction(string fn) => fn == "SUM" ? "sum" : "total";

    private static void EmitSumAccumulatorStep(int accumulatorReg, int argReg, int resultReg, string fn, VdbeBuilder b)
    {
        string function = SumAccumulatorFunction(fn);
        b.AddOp4Str(Opcode.AggStep, 1, argReg, accumulatorReg, function);
        b.AddOp4Str(Opcode.AggValue, accumulatorReg, resultReg, 0, function);
    }

    private static void EmitSumAccumulatorReset(int accumulatorReg, string fn, CompileContext ctx, VdbeBuilder b)
        => b.AddOp4Str(Opcode.AggFinal, accumulatorReg, ctx.AllocTemp(), 0, SumAccumulatorFunction(fn));
}
