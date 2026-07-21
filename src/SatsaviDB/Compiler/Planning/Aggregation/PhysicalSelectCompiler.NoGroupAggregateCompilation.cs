using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static void EmitAggStepForExpression(
        Expr expr,
        int resultReg,
        CompileContext ctx,
        VdbeBuilder b,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        string funcName = AggregateImplementationName(expr);
        bool isCountStar = funcName.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                           && expr.Args?.Count == 1
                           && expr.Args[0].Kind == ExprKind.Star;
        int argCount = isCountStar ? 0 : (expr.Args?.Count ?? 0);
        int argBase = argCount > 0 ? ctx.AllocTemp(argCount) : 0;

        for (int i = 0; i < argCount; i++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(expr.Args![i], argBase + i, ctx, columnRegs);
            else
                ExprCompiler.Compile(expr.Args![i], argBase + i, ctx);
        }

        int? filterSkip = null;
        if (expr.Filter != null)
        {
            int filterReg = ctx.AllocTemp();
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(expr.Filter, filterReg, ctx, columnRegs);
            else
                ExprCompiler.Compile(expr.Filter, filterReg, ctx);
            filterSkip = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, filterReg, filterSkip.Value);
        }

        b.AddOp4Str(Opcode.AggStep, argCount, argBase, resultReg, funcName);
        if (filterSkip.HasValue)
            b.ResolveLabel(filterSkip.Value);
    }

    private static void EmitNoGroupAggregateFinalResult(
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        int[] noGrpHidRegs,
        HashSet<int> wrappedAggColSet,
        int aggOutSorterCur,
        int nAggOrderBy,
        int aggOutSortBase,
        int aggLimitReg,
        int aggOffsetReg)
    {
        foreach (var (ci, fn, _, _, _) in aggInfoList)
            b.AddOp4Str(Opcode.AggFinal, resultBase + ci, resultBase + ci, 0, fn);

        var noGrpHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var noGrpHavingExprMap = new Dictionary<Expr, int>();
        foreach (var (ciH, _, _, _, _) in aggInfoList)
        {
            AddHavingResultMapping(noGrpHavingMap, noGrpHavingExprMap, resultExprs[ciH].Expression, resultBase + ciH);
            string? alias = resultExprs[ciH].Alias;
            if (!string.IsNullOrEmpty(alias))
                noGrpHavingMap[alias] = resultBase + ciH;
        }

        foreach (var (ciN, _) in nonAggInfoList)
        {
            string? alias = resultExprs[ciN].Alias;
            if (!string.IsNullOrEmpty(alias))
                noGrpHavingMap[alias] = resultBase + ciN;
        }

        if (hiddenWrappedAggs.Count > 0)
        {
            for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
            {
                var (wfn, _, _, _, _, wAggExpr) = hiddenWrappedAggs[wh];
                b.AddOp4Str(Opcode.AggFinal, noGrpHidRegs[wh], noGrpHidRegs[wh], 0, wfn);
                AddHavingResultMapping(noGrpHavingMap, noGrpHavingExprMap, wAggExpr, noGrpHidRegs[wh]);
            }

            var savedMap = ctx.HavingResultMap;
            var savedExprMap = ctx.HavingResultExprMap;
            ctx.HavingResultMap = noGrpHavingMap;
            ctx.HavingResultExprMap = noGrpHavingExprMap;
            foreach (var (ci, _) in nonAggInfoList)
            {
                if (wrappedAggColSet.Contains(ci))
                    ExprCompiler.Compile(resultExprs[ci].Expression!, resultBase + ci, ctx);
            }
            ctx.HavingResultMap = savedMap;
            ctx.HavingResultExprMap = savedExprMap;
        }

        int endLabel = b.MakeLabel();
        EmitHavingAndResult(sel, resultBase, nCols, endLabel, ctx, b, noGrpHavingMap,
            aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy, aggLimitReg, aggOffsetReg, noGrpHavingExprMap);
        b.ResolveLabel(endLabel);
    }

    private static void EmitNoGroupAggregateRowSteps(
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        HashSet<int> wrappedAggColSet,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        int[] noGrpHidRegs,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int i = 0; i < nCols; i++)
        {
            var expr = resultExprs[i].Expression;
            if (IsAggCall(expr))
            {
                EmitAggStepForExpression(expr!, resultBase + i, ctx, b, columnRegs);
            }
            else if (!wrappedAggColSet.Contains(i))
            {
                if (columnRegs != null)
                    ExprCompiler.CompileWithColumnCache(expr!, resultBase + i, ctx, columnRegs);
                else
                    ExprCompiler.Compile(expr!, resultBase + i, ctx);
            }
        }

        for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
        {
            var (wfn, wArgCount, wStar, _, _, wAggExpr) = hiddenWrappedAggs[wh];
            int argReg = wStar ? 0 : ctx.AllocTemp(Math.Max(wArgCount, 1));
            if (!wStar && wAggExpr.Args != null)
            {
                for (int j = 0; j < wArgCount && j < wAggExpr.Args.Count; j++)
                {
                    if (columnRegs != null)
                        ExprCompiler.CompileWithColumnCache(wAggExpr.Args[j], argReg + j, ctx, columnRegs);
                    else
                        ExprCompiler.Compile(wAggExpr.Args[j], argReg + j, ctx);
                }
            }
            b.AddOp4Str(Opcode.AggStep, wArgCount, argReg, noGrpHidRegs[wh], wfn);
        }
    }

    private static void EmitNoGroupAggregateVisibleAggSteps(
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        for (int i = 0; i < nCols; i++)
        {
            var expr = resultExprs[i].Expression;
            if (IsAggCall(expr))
                EmitAggStepForExpression(expr!, resultBase + i, ctx, b, columnRegs);
        }
    }

    private sealed class NoGroupAggregateScanContext
    {
        public Expr? EarlyWhere;
        public Expr? SplitLateWhere;
        public Expr? LateWhere;
        public QueryPlan? OuterRowidPlan;
        public int OuterRowidKeyReg = -1;
        public int OuterRowidUpperReg = -1;
        public TableInfo? OuterTableInfo;
        public Dictionary<(int Cursor, int Column), int>? ColumnRegs;
        public readonly List<int> LoopTops = [];
    }

    private sealed class NoGroupAggregateJoinSetupContext
    {
        public NoGroupAggregateScanContext Scan = null!;
        public List<(int cursor, int endLabel)> CursorMap = [];
        public int[] MatchedRegs = [];
        public Expr?[] RowidProbeExpr = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] IdxProbeCursor = [];
        public int[] IdxProbeKeyReg = [];
        public int[] IdxProbeKeyCols = [];
        public Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> TvfJoinInfo = [];
    }

    private sealed class NoGroupAggregateExecutionContext
    {
        public Select Sel = null!;
        public NoGroupAggregateScanContext Scan = null!;
        public List<ResultColumn> ResultExprs = [];
        public int ResultBase;
        public int NCols;
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> NonAggInfoList = [];
        public List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> HiddenWrappedAggs = [];
        public int[] HiddenAggRegs = [];
        public HashSet<int> WrappedAggColSet = [];
        public List<(int cursor, int endLabel)> CursorMap = [];
        public Expr?[] JoinOnConds = [];
        public Expr?[] RowidProbeExpr = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] MatchedRegs = [];
        public int[] IdxProbeCursor = [];
        public int[] IdxProbeKeyReg = [];
        public int[] IdxProbeKeyCols = [];
        public TableInfo?[] InnerTableInfo = [];
        public IndexInfo?[] InnerIndexInfo = [];
        public Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> TvfJoinInfo = [];
        public int AggOutSorterCur;
        public int NAggOrderBy;
        public int AggOutSortBase;
        public int AggLimitReg = -1;
        public int AggOffsetReg = -1;
    }

    private sealed class FastNoGroupRowidJoinAggregateContext
    {
        public Select Sel = null!;
        public NoGroupAggregateScanContext Scan = null!;
        public List<ResultColumn> ResultExprs = [];
        public int ResultBase;
        public int NCols;
        public List<(int cursor, int endLabel)> CursorMap = [];
        public int[] MatchedRegs = [];
        public Expr?[] RowidProbeExpr = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public TableInfo?[] InnerTableInfo = [];
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> NonAggInfoList = [];
        public bool HasAggregateOrderBy;
        public int HiddenWrappedAggregateCount;
    }

    private static int[] InitializeNoGroupHiddenAggregateRegisters(
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        CompileContext ctx,
        VdbeBuilder b)
    {
        var registers = new int[hiddenWrappedAggs.Count];
        for (int i = 0; i < hiddenWrappedAggs.Count; i++)
        {
            registers[i] = ctx.AllocTemp();
            b.AddOp2(Opcode.Null, 0, registers[i]);
        }

        return registers;
    }

    private static bool EmitPhysicalNoGroupAggregateSelect(
        Select sel,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        CompileContext ctx,
        VdbeBuilder b,
        List<(int cursor, int endLabel)> cursorMap,
        Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> tvfJoinInfo,
        List<ResultColumn> resultExprs,
        int nCols,
        int resultBase,
        PhysicalAggregateShape aggregateShape,
        PhysicalAggregateJoinState joinState,
        PhysicalAggregateOutputState aggregateOutput,
        ref int cursorCount)
    {
        var hiddenAggRegs = InitializeNoGroupHiddenAggregateRegisters(aggregateShape.HiddenWrappedAggs, ctx, b);

        var noGroupScan = CreateNoGroupAggregateScanContext(
            sel,
            schema,
            ctx,
            caseSensitiveLike,
            cursorMap,
            joinState.MatchedRegs);

        if (TryEmitFastNoGroupRowidJoinAggregate(
                new FastNoGroupRowidJoinAggregateContext
                {
                    Sel = sel,
                    Scan = noGroupScan,
                    ResultExprs = resultExprs,
                    ResultBase = resultBase,
                    NCols = nCols,
                    CursorMap = cursorMap,
                    MatchedRegs = joinState.MatchedRegs,
                    RowidProbeExpr = joinState.RowidProbeExpr,
                    IndexProbe = joinState.IndexProbe,
                    InnerTableInfo = joinState.InnerTableInfo,
                    AggInfoList = aggregateShape.AggInfoList,
                    NonAggInfoList = aggregateShape.NonAggInfoList,
                    HasAggregateOrderBy = aggregateOutput.HasOrderBy,
                    HiddenWrappedAggregateCount = aggregateShape.HiddenWrappedAggs.Count
                },
                ctx,
                b))
        {
            return true;
        }

        EmitNoGroupAggregateExecution(
            new NoGroupAggregateExecutionContext
            {
                Sel = sel,
                Scan = noGroupScan,
                ResultExprs = resultExprs,
                ResultBase = resultBase,
                NCols = nCols,
                AggInfoList = aggregateShape.AggInfoList,
                NonAggInfoList = aggregateShape.NonAggInfoList,
                HiddenWrappedAggs = aggregateShape.HiddenWrappedAggs,
                HiddenAggRegs = hiddenAggRegs,
                WrappedAggColSet = aggregateShape.WrappedAggColSet,
                CursorMap = cursorMap,
                JoinOnConds = joinState.JoinOnConds,
                RowidProbeExpr = joinState.RowidProbeExpr,
                IndexProbe = joinState.IndexProbe,
                MatchedRegs = joinState.MatchedRegs,
                IdxProbeCursor = joinState.IdxProbeCursor,
                IdxProbeKeyReg = joinState.IdxProbeKeyReg,
                IdxProbeKeyCols = joinState.IdxProbeKeyCols,
                InnerTableInfo = joinState.InnerTableInfo,
                InnerIndexInfo = joinState.InnerIndexInfo,
                TvfJoinInfo = tvfJoinInfo,
                AggOutSorterCur = aggregateOutput.HasOrderBy ? aggregateOutput.SorterCursor : -1,
                NAggOrderBy = aggregateOutput.OrderByCount,
                AggOutSortBase = aggregateOutput.SortBase
            },
            ctx,
            b,
            ref cursorCount);

        return false;
    }

    private static NoGroupAggregateScanContext CreateNoGroupAggregateScanContext(
        Select sel,
        DatabaseSchema schema,
        CompileContext ctx,
        bool caseSensitiveLike,
        List<(int cursor, int endLabel)> cursorMap,
        int[] matchedRegs)
    {
        var scan = new NoGroupAggregateScanContext
        {
            SplitLateWhere = sel.Where,
            LateWhere = sel.Where
        };

        if (sel.Where != null && cursorMap.Count > 1)
            SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out scan.EarlyWhere, out scan.SplitLateWhere);

        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            if (ctx.Tables[i].Cursor == cursorMap[0].cursor)
            {
                scan.OuterTableInfo = ctx.Tables[i].Table;
                break;
            }
        }

        if (cursorMap.Count > 1 &&
            matchedRegs.All(r => r < 0) &&
            TryPlanOuterRowidScan(scan.EarlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterRowidScan))
        {
            scan.OuterRowidPlan = plannedOuterRowidScan;
            scan.EarlyWhere = RemovePlannedAccessTerms(scan.EarlyWhere, scan.OuterRowidPlan);
            scan.LateWhere = RemovePlannedAccessTerms(scan.SplitLateWhere, scan.OuterRowidPlan);
            scan.OuterRowidKeyReg = ctx.AllocTemp();
            if (scan.OuterRowidPlan.Type == QueryPlan.PlanType.RowidRange && scan.OuterRowidPlan.UpperBound != null)
                scan.OuterRowidUpperReg = ctx.AllocTemp();
        }

        return scan;
    }

    private static bool TryEmitFastNoGroupRowidJoinAggregate(
        FastNoGroupRowidJoinAggregateContext fastPath,
        CompileContext ctx,
        VdbeBuilder b)
    {
        var sel = fastPath.Sel;
        var scan = fastPath.Scan;
        var cursorMap = fastPath.CursorMap;

        if (cursorMap.Count != 2 ||
            scan.OuterRowidPlan == null ||
            !fastPath.MatchedRegs.All(r => r < 0) ||
            fastPath.RowidProbeExpr[1] == null ||
            fastPath.IndexProbe[1] != null ||
            fastPath.HasAggregateOrderBy ||
            fastPath.HiddenWrappedAggregateCount != 0)
        {
            return false;
        }

        if (!TryGetFastRowidJoinSumColumns(
                fastPath.ResultExprs,
                fastPath.RowidProbeExpr[1],
                cursorMap[0].cursor,
                scan.OuterTableInfo,
                cursorMap[1].cursor,
                scan.LateWhere,
                sel.Having,
                fastPath.AggInfoList,
                fastPath.NonAggInfoList.Count,
                ctx,
                out int fastJoinColumn,
                out int fastSumColumn))
        {
            return false;
        }

        if (!InnerCursorUnusedAfterPlanning(scan.LateWhere, sel.GroupBy, sel.Having, sel.OrderBy,
                fastPath.ResultExprs, fastPath.AggInfoList, fastPath.NonAggInfoList, cursorMap[1].cursor, ctx))
        {
            return false;
        }

        int lowerReg = -1;
        int lowerStrict = 0;
        int upperReg = -1;
        int upperMode = 0;

        if (scan.OuterRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
        {
            ExprCompiler.Compile(scan.OuterRowidPlan.EqualityTerm!.Value.ValueExpr, scan.OuterRowidKeyReg, ctx);
            lowerReg = scan.OuterRowidKeyReg;
            upperReg = scan.OuterRowidKeyReg;
            upperMode = 2;
        }
        else
        {
            if (scan.OuterRowidPlan.LowerBound != null)
            {
                ExprCompiler.Compile(scan.OuterRowidPlan.LowerBound.Value.ValueExpr, scan.OuterRowidKeyReg, ctx);
                lowerReg = scan.OuterRowidKeyReg;
                lowerStrict = scan.OuterRowidPlan.LowerOp == ">" ? 1 : 0;
            }

            if (scan.OuterRowidPlan.UpperBound != null)
            {
                ExprCompiler.Compile(scan.OuterRowidPlan.UpperBound.Value.ValueExpr, scan.OuterRowidUpperReg, ctx);
                upperReg = scan.OuterRowidUpperReg;
                upperMode = scan.OuterRowidPlan.UpperOp == "<=" ? 2 : 1;
            }
        }

        int useSmallInnerRowidSet = ShouldUseRowidPayloadCache(fastPath.InnerTableInfo[1]) ? 1 : 0;
        b.AddOp4(
            Opcode.RowidJoinSum,
            cursorMap[0].cursor,
            cursorMap[1].cursor,
            fastPath.ResultBase,
            new P4Union { Ai = new[] { fastJoinColumn, fastSumColumn, lowerReg, lowerStrict, upperReg, upperMode, useSmallInnerRowidSet } },
            P4Type.IntArray);
        b.AddOp2(Opcode.ResultRow, fastPath.ResultBase, fastPath.NCols);
        EmitPhysicalResultMetadata(fastPath.ResultExprs, fastPath.NCols, -1, 0, b);
        return true;
    }

    private static void EmitNoGroupAggregateOuterScanStart(
        NoGroupAggregateScanContext scan,
        List<(int cursor, int endLabel)> cursorMap,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (scan.OuterRowidPlan != null)
        {
            if (scan.OuterRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
            {
                ExprCompiler.Compile(scan.OuterRowidPlan.EqualityTerm!.Value.ValueExpr, scan.OuterRowidKeyReg, ctx);
                b.AddOp2(Opcode.IsNull, scan.OuterRowidKeyReg, cursorMap[0].endLabel);
                b.AddOp4Int(Opcode.SeekGE, cursorMap[0].cursor, cursorMap[0].endLabel, scan.OuterRowidKeyReg, 1);
            }
            else
            {
                if (scan.OuterRowidPlan.LowerBound != null)
                {
                    ExprCompiler.Compile(scan.OuterRowidPlan.LowerBound.Value.ValueExpr, scan.OuterRowidKeyReg, ctx);
                    b.AddOp2(Opcode.IsNull, scan.OuterRowidKeyReg, cursorMap[0].endLabel);
                    var seekOp = scan.OuterRowidPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                    b.AddOp4Int(seekOp, cursorMap[0].cursor, cursorMap[0].endLabel, scan.OuterRowidKeyReg, 1);
                }
                else
                {
                    b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                }

                if (scan.OuterRowidPlan.UpperBound != null)
                {
                    ExprCompiler.Compile(scan.OuterRowidPlan.UpperBound.Value.ValueExpr, scan.OuterRowidUpperReg, ctx);
                    b.AddOp2(Opcode.IsNull, scan.OuterRowidUpperReg, cursorMap[0].endLabel);
                }
            }
        }
        else
        {
            b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
        }

        scan.LoopTops.Add(b.Vdbe.NOp);
        if (scan.OuterRowidPlan != null)
        {
            int currentOuterRowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Rowid, cursorMap[0].cursor, currentOuterRowidReg);
            scan.ColumnRegs ??= new Dictionary<(int Cursor, int Column), int>(1);
            SeedRowidColumnCache(scan.ColumnRegs, scan.OuterTableInfo, cursorMap[0].cursor, currentOuterRowidReg);
            if (scan.OuterRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
            {
                b.AddOp3(Opcode.Gt, currentOuterRowidReg, cursorMap[0].endLabel, scan.OuterRowidKeyReg);
            }
            else if (scan.OuterRowidPlan.UpperBound != null)
            {
                var stopOp = scan.OuterRowidPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                b.AddOp3(stopOp, currentOuterRowidReg, cursorMap[0].endLabel, scan.OuterRowidUpperReg);
            }
        }
    }

    private static void PrepareNoGroupAggregateJoinInputs(
        NoGroupAggregateJoinSetupContext setup,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        var cursorMap = setup.CursorMap;
        if (cursorMap.Count == 0)
            return;

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (setup.IndexProbe[i] == null)
                continue;

            setup.IdxProbeCursor[i] = cursorCount++;
            b.AllocCursor(setup.IdxProbeCursor[i] + 1);
            b.AddOp4Str(Opcode.OpenIndex, setup.IdxProbeCursor[i], 0, 0, setup.IndexProbe[i]!.Value.IndexName);
            setup.IdxProbeKeyCols[i] = Math.Max(1, setup.IndexProbe[i]!.Value.KeyColumnCount);
            setup.IdxProbeKeyReg[i] = ctx.AllocTemp(setup.IdxProbeKeyCols[i]);
        }

        EmitNoGroupAggregateOuterScanStart(setup.Scan, cursorMap, ctx, b);

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (setup.MatchedRegs[i] >= 0)
                b.AddOp2(Opcode.Integer, 0, setup.MatchedRegs[i]);

            if (setup.TvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvfJoin))
            {
                for (int argIndex = 0; argIndex < tvfJoin.args.Count; argIndex++)
                    ExprCompiler.Compile(tvfJoin.args[argIndex], tvfJoin.argReg + argIndex, ctx);
                if (tvfJoin.args.Count == 0)
                    b.AddOp2(Opcode.Null, 0, tvfJoin.argReg);
                b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvfJoin.argReg, tvfJoin.args.Count, tvfJoin.funcName);
            }

            if (setup.RowidProbeExpr[i] != null)
            {
                setup.Scan.LoopTops.Add(-1);
            }
            else if (setup.IndexProbe[i] != null)
            {
                CompileIndexProbeKey(setup.IndexProbe[i]!.Value, setup.IdxProbeKeyReg[i], ctx, setup.Scan.ColumnRegs);
                if (setup.MatchedRegs[i] >= 0)
                {
                    for (int keyCol = 0; keyCol < setup.IdxProbeKeyCols[i]; keyCol++)
                        b.AddOp2(Opcode.IsNull, setup.IdxProbeKeyReg[i] + keyCol, cursorMap[i].endLabel);
                }

                b.AddOp4Int(Opcode.SeekGE, setup.IdxProbeCursor[i], cursorMap[i].endLabel,
                    setup.IdxProbeKeyReg[i], setup.IdxProbeKeyCols[i]);
                setup.Scan.LoopTops.Add(b.Vdbe.NOp);
            }
            else
            {
                b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                setup.Scan.LoopTops.Add(b.Vdbe.NOp);
            }
        }
    }

    private static void EmitNoGroupAggregatePredicates(
        Select sel,
        NoGroupAggregateScanContext scan,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        List<(int cursor, int endLabel)> cursorMap,
        Expr?[] joinOnConds,
        Expr?[] rowidProbeExpr,
        IndexJoinProbe?[] indexProbe,
        int[] matchedRegs,
        int[] idxProbeCursor,
        int[] idxProbeKeyReg,
        int[] idxProbeKeyCols,
        TableInfo?[] innerTableInfo,
        IndexInfo?[] innerIndexInfo,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b)
    {
        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (joinOnConds[i] == null)
            {
                if (matchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                continue;
            }

            if (rowidProbeExpr[i] != null)
            {
                int rowidReg = ctx.AllocTemp();
                if (scan.ColumnRegs != null)
                    ExprCompiler.CompileWithColumnCache(rowidProbeExpr[i]!, rowidReg, ctx, scan.ColumnRegs);
                else
                    ExprCompiler.Compile(rowidProbeExpr[i]!, rowidReg, ctx);

                b.AddOp2(Opcode.MustBeInt, rowidReg, skipLabel);
                int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidReg);
                if (InnerCursorUnusedAfterPlanning(scan.LateWhere, sel.GroupBy, sel.Having, sel.OrderBy,
                        resultExprs, aggInfoList, nonAggInfoList, cursorMap[i].cursor, ctx))
                    b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
                else
                    b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfo[i]);
                continue;
            }

            if (indexProbe[i] != null)
            {
                b.AddOp4Int(Opcode.IdxGT, idxProbeCursor[i], cursorMap[i].endLabel, idxProbeKeyReg[i], idxProbeKeyCols[i]);
                int rowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, idxProbeCursor[i], rowidReg);
                int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidReg);
                b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfo[i], innerIndexInfo[i]);

                if (indexProbe[i]!.Value.Residual != null)
                {
                    int residualReg = ctx.AllocTemp();
                    if (scan.ColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(indexProbe[i]!.Value.Residual!, residualReg, ctx, scan.ColumnRegs);
                    else
                        ExprCompiler.Compile(indexProbe[i]!.Value.Residual!, residualReg, ctx);
                    b.AddOp2(Opcode.IfNot, residualReg, skipLabel);
                }

                if (matchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                continue;
            }

            int condReg = ctx.AllocTemp();
            if (scan.ColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(joinOnConds[i]!, condReg, ctx, scan.ColumnRegs);
            else
                ExprCompiler.Compile(joinOnConds[i]!, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipLabel);
            if (matchedRegs[i] >= 0)
                b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
        }

        if (scan.LateWhere != null)
        {
            int condReg = ctx.AllocTemp();
            if (scan.ColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(scan.LateWhere, condReg, ctx, scan.ColumnRegs);
            else
                ExprCompiler.Compile(scan.LateWhere, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipLabel);
        }
    }

    private static void EmitNoGroupAggregateExecution(
        NoGroupAggregateExecutionContext execution,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        PrepareNoGroupAggregateJoinInputs(
            new NoGroupAggregateJoinSetupContext
            {
                Scan = execution.Scan,
                CursorMap = execution.CursorMap,
                MatchedRegs = execution.MatchedRegs,
                RowidProbeExpr = execution.RowidProbeExpr,
                IndexProbe = execution.IndexProbe,
                IdxProbeCursor = execution.IdxProbeCursor,
                IdxProbeKeyReg = execution.IdxProbeKeyReg,
                IdxProbeKeyCols = execution.IdxProbeKeyCols,
                TvfJoinInfo = execution.TvfJoinInfo
            },
            ctx,
            b,
            ref cursorCount);

        int skipLabel = b.MakeLabel();
        EmitNoGroupAggregatePredicates(
            execution.Sel,
            execution.Scan,
            execution.ResultExprs,
            execution.AggInfoList,
            execution.NonAggInfoList,
            execution.CursorMap,
            execution.JoinOnConds,
            execution.RowidProbeExpr,
            execution.IndexProbe,
            execution.MatchedRegs,
            execution.IdxProbeCursor,
            execution.IdxProbeKeyReg,
            execution.IdxProbeKeyCols,
            execution.InnerTableInfo,
            execution.InnerIndexInfo,
            skipLabel,
            ctx,
            b);

        EmitNoGroupAggregateRowSteps(
            b,
            ctx,
            execution.ResultExprs,
            execution.ResultBase,
            execution.NCols,
            execution.WrappedAggColSet,
            execution.HiddenWrappedAggs,
            execution.HiddenAggRegs,
            execution.Scan.ColumnRegs);

        EmitNoGroupAggregateLoopAdvance(
            execution.Scan,
            execution.Sel,
            execution.ResultExprs,
            execution.ResultBase,
            execution.NCols,
            execution.CursorMap,
            execution.JoinOnConds,
            execution.MatchedRegs,
            execution.IndexProbe,
            execution.IdxProbeCursor,
            skipLabel,
            ctx,
            b);

        EmitNoGroupAggregateFinalResult(
            execution.Sel,
            b,
            ctx,
            execution.ResultExprs,
            execution.ResultBase,
            execution.NCols,
            execution.AggInfoList,
            execution.NonAggInfoList,
            execution.HiddenWrappedAggs,
            execution.HiddenAggRegs,
            execution.WrappedAggColSet,
            execution.AggOutSorterCur,
            execution.NAggOrderBy,
            execution.AggOutSortBase,
            execution.AggLimitReg,
            execution.AggOffsetReg);
    }

    private static void EmitNoGroupAggregateLoopAdvance(
        NoGroupAggregateScanContext scan,
        Select sel,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        List<(int cursor, int endLabel)> cursorMap,
        Expr?[] joinOnConds,
        int[] matchedRegs,
        IndexJoinProbe?[] indexProbe,
        int[] idxProbeCursor,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b)
    {
        b.ResolveLabel(skipLabel);

        for (int i = cursorMap.Count - 1; i >= 0; i--)
        {
            var (cursor, endLabel) = cursorMap[i];
            if (i > 0 && scan.LoopTops[i] < 0)
            {
                b.ResolveLabel(endLabel);
                continue;
            }

            int nextCursor = (i > 0 && indexProbe[i] != null) ? idxProbeCursor[i] : cursor;
            b.AddOp2(Opcode.Next, nextCursor, scan.LoopTops[i]);
            b.ResolveLabel(endLabel);

            if (i > 0 && matchedRegs[i] >= 0)
            {
                int afterNull = b.MakeLabel();
                b.AddOp2(Opcode.If, matchedRegs[i], afterNull);
                b.AddOp2(Opcode.NullRow, cursor, 0);
                EmitNoGroupAggregateVisibleAggSteps(b, ctx, resultExprs, resultBase, nCols);
                b.ResolveLabel(afterNull);
            }
        }

        for (int i = 1; i < cursorMap.Count; i++)
        {
            var fi = sel.From[i];
            if ((fi.Join & JoinType.Full) == 0)
                continue;

            int leftCursor = cursorMap[i - 1].cursor;
            int rightCursor = cursorMap[i].cursor;
            EmitPhysicalFullOuterUnmatchedRows(leftCursor, rightCursor, joinOnConds[i], ctx, b, () =>
            {
                EmitNoGroupAggregateVisibleAggSteps(b, ctx, resultExprs, resultBase, nCols);
            });
        }
    }
}
