using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static void EmitAggStepForExpression(
        Expr expr,
        int resultReg,
        CompileContext ctx,
        VdbeBuilder b,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        string funcName = AggregateImplementationName(expr, ctx);
        bool isCountStar = SqlIdentifier.Equals(funcName, "COUNT")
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

        var noGrpHavingMap = new Dictionary<string, int>(ExpressionText.Comparer);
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

        for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
        {
            var (wfn, _, _, _, _, wAggExpr) = hiddenWrappedAggs[wh];
            b.AddOp4Str(Opcode.AggFinal, noGrpHidRegs[wh], noGrpHidRegs[wh], 0, wfn);
            AddHavingResultMapping(noGrpHavingMap, noGrpHavingExprMap, wAggExpr, noGrpHidRegs[wh]);
        }

        if (wrappedAggColSet.Count > 0)
        {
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
        Select sel,
        VdbeBuilder b,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        HashSet<int> wrappedAggColSet,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        int[] noGrpHidRegs,
        int bareColumnsLoadedReg,
        Dictionary<(int Cursor, int Column), int>? columnRegs = null)
    {
        EmitNoGroupAggregateVisibleAggSteps(b, ctx, resultExprs, resultBase, nCols, columnRegs);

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

        bool hasBareColumns = false;
        for (int i = 0; i < nCols; i++)
            hasBareColumns |= !IsAggCall(resultExprs[i].Expression) && !wrappedAggColSet.Contains(i);
        if (!hasBareColumns)
            return;

        int load = b.MakeLabel();
        int skip = b.MakeLabel();
        int check = b.MakeLabel();
        b.AddOp2(Opcode.Once, b.Vdbe.NOp, check);
        b.AddOp2(Opcode.Goto, 0, load);
        b.ResolveLabel(check);
        int decider = NoGroupBareColumnDecider(sel, resultExprs, resultBase, nCols, hiddenWrappedAggs, noGrpHidRegs);
        if (decider >= 0)
            b.AddOp2(Opcode.AggSkipsBareColumns, decider, skip);
        else
            b.AddOp2(Opcode.Goto, 0, skip);
        b.ResolveLabel(load);
        b.AddOp2(Opcode.Integer, 1, bareColumnsLoadedReg);
        for (int i = 0; i < nCols; i++)
        {
            var expr = resultExprs[i].Expression;
            if (IsAggCall(expr) || wrappedAggColSet.Contains(i))
                continue;
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(expr!, resultBase + i, ctx, columnRegs);
            else
                ExprCompiler.Compile(expr!, resultBase + i, ctx);
        }
        b.ResolveLabel(skip);
    }

    private static void EmitBareColumnsWithoutRows(NoGroupAggregateExecutionContext execution, CompileContext ctx, VdbeBuilder b)
    {
        int loaded = b.MakeLabel();
        b.AddOp2(Opcode.If, execution.BareColumnsLoadedReg, loaded);
        foreach ((int cursor, _) in execution.CursorMap)
            b.AddOp2(Opcode.NullRow, cursor, 0);
        for (int i = 0; i < execution.NCols; i++)
        {
            Expr? expression = execution.ResultExprs[i].Expression;
            if (!IsAggCall(expression) && !execution.WrappedAggColSet.Contains(i))
                ExprCompiler.Compile(expression!, execution.ResultBase + i, ctx);
        }

        b.ResolveLabel(loaded);
    }

    private static int NoGroupBareColumnDecider(
        Select sel,
        List<ResultColumn> resultExprs,
        int resultBase,
        int nCols,
        List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> hiddenWrappedAggs,
        int[] noGrpHidRegs)
    {
        string? decider = LastMinMaxAggregateKey(sel);
        if (decider == null)
            return -1;
        for (int i = 0; i < nCols; i++)
        {
            if (IsAggCall(resultExprs[i].Expression) &&
                ExpressionText.Same(StatementSerializer.ExprToSql(resultExprs[i].Expression), decider))
                return resultBase + i;
        }
        for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
        {
            if (ExpressionText.Same(StatementSerializer.ExprToSql(hiddenWrappedAggs[wh].aggExpr), decider))
                return noGrpHidRegs[wh];
        }
        return -1;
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
        public IndexJoinProbe?[] IndexProbe = [];
        public int[] IdxProbeCursor = [];
        public int[] IdxProbeKeyReg = [];
        public int[] IdxProbeKeyCols = [];
        public HashJoinPlan?[] HashJoins = [];
        public int OuterAdvanceLabel;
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
        public HashJoinPlan?[] HashJoins = [];
        public Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> TvfJoinInfo = [];
        public int BareColumnsLoadedReg;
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
                HashJoins = joinState.HashJoins,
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
            LateWhere = sel.Where
        };

        if (sel.Where != null && cursorMap.Count > 1)
            SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out scan.EarlyWhere, out scan.LateWhere);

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
            scan.EarlyWhere != null ||
            HasRowidProbeResidual(fastPath.Sel.From.ConvertAll(BuildJoinCondExpr)) ||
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
                ExprCompiler.EmitRowidStop(b, Opcode.Gt, currentOuterRowidReg, cursorMap[0].endLabel, scan.OuterRowidKeyReg);
            }
            else if (scan.OuterRowidPlan.UpperBound != null)
            {
                var stopOp = scan.OuterRowidPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                ExprCompiler.EmitRowidStop(b, stopOp, currentOuterRowidReg, cursorMap[0].endLabel, scan.OuterRowidUpperReg);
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

        EmitHashJoinStart(setup.HashJoins, b);
        EmitNoGroupAggregateOuterScanStart(setup.Scan, cursorMap, ctx, b);
        if (setup.Scan.EarlyWhere == null)
            return;
        int conditionReg = ctx.AllocTemp();
        CompileWithOptionalCache(setup.Scan.EarlyWhere, conditionReg, ctx, setup.Scan.ColumnRegs);
        b.AddOp2(Opcode.IfNot, conditionReg, setup.OuterAdvanceLabel);
    }

    private static InnerJoinLoopInputs EmitNoGroupAggregatePredicates(
        NoGroupAggregateExecutionContext execution,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b,
        out InnerJoinLoopFrame? frame)
    {
        var sel = execution.Sel;
        var scan = execution.Scan;
        var cursorMap = execution.CursorMap;
        var inputs = new InnerJoinLoopInputs
        {
            JoinOnConds = execution.JoinOnConds,
            MatchedRegs = execution.MatchedRegs,
            RowidProbeExpr = execution.RowidProbeExpr,
            IndexProbe = execution.IndexProbe,
            IdxProbeCursor = execution.IdxProbeCursor,
            IdxProbeKeyReg = execution.IdxProbeKeyReg,
            IdxProbeKeyCols = execution.IdxProbeKeyCols,
            InnerIndexInfo = execution.InnerIndexInfo,
            InnerTableInfo = execution.InnerTableInfo,
            HashJoins = execution.HashJoins,
            TvfJoinInfo = execution.TvfJoinInfo,
            RowidProbeExistsOnly = i => InnerCursorUnusedAfterPlanning(scan.LateWhere, sel.GroupBy, sel.Having, sel.OrderBy,
                execution.ResultExprs, execution.AggInfoList, execution.NonAggInfoList, cursorMap[i].cursor, ctx) &&
                !LaterJoinsReadCursor(sel.From, execution.JoinOnConds, i, cursorMap[i].cursor, ctx),
        };

        frame = null;
        var columnRegs = scan.ColumnRegs;
        if (cursorMap.Count > 0)
            frame = EmitInnerJoinLoopHeads(inputs, cursorMap, ctx, b, ref columnRegs);
        scan.ColumnRegs = columnRegs;

        if (scan.LateWhere != null)
        {
            int condReg = ctx.AllocTemp();
            CompileWithOptionalCache(scan.LateWhere, condReg, ctx, scan.ColumnRegs);
            b.AddOp2(Opcode.IfNot, condReg, skipLabel);
        }

        return inputs;
    }

    private static void EmitNoGroupAggregateExecution(
        NoGroupAggregateExecutionContext execution,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        execution.BareColumnsLoadedReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, execution.BareColumnsLoadedReg);
        int outerAdvanceLabel = b.MakeLabel();
        PrepareNoGroupAggregateJoinInputs(
            new NoGroupAggregateJoinSetupContext
            {
                Scan = execution.Scan,
                CursorMap = execution.CursorMap,
                IndexProbe = execution.IndexProbe,
                IdxProbeCursor = execution.IdxProbeCursor,
                IdxProbeKeyReg = execution.IdxProbeKeyReg,
                IdxProbeKeyCols = execution.IdxProbeKeyCols,
                HashJoins = execution.HashJoins,
                OuterAdvanceLabel = outerAdvanceLabel,
            },
            ctx,
            b,
            ref cursorCount);

        int skipLabel = b.MakeLabel();
        var loopInputs = EmitNoGroupAggregatePredicates(execution, skipLabel, ctx, b, out var loopFrame);

        EmitNoGroupAggregateRowSteps(
            execution.Sel,
            b,
            ctx,
            execution.ResultExprs,
            execution.ResultBase,
            execution.NCols,
            execution.WrappedAggColSet,
            execution.HiddenWrappedAggs,
            execution.HiddenAggRegs,
            execution.BareColumnsLoadedReg,
            execution.Scan.ColumnRegs);

        b.ResolveLabel(skipLabel);
        EmitPhysicalJoinLoopTail(new PhysicalJoinLoopTailContext
        {
            Builder = b,
            CursorMap = execution.CursorMap,
            LoopTops = execution.Scan.LoopTops,
            InnerInputs = loopInputs,
            InnerFrame = loopFrame,
            OuterAdvanceLabel = outerAdvanceLabel,
            OuterIndexCursor = -1,
            OuterInValueCursor = -1,
        });

        EmitBareColumnsWithoutRows(execution, ctx, b);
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
}
