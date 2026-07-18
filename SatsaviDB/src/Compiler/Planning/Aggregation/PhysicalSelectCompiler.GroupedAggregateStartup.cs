using System;
using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static GroupedAggregateExecutionState SetupGroupedAggregateExecutionState(
        bool useJoinHashAgg,
        bool isOuterKeyStreamingGroupBy,
        int nGroupBy,
        int totalSorterCols,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        int[] groupKeyResultColumns,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        var state = new GroupedAggregateExecutionState
        {
            UseJoinHashAgg = useJoinHashAgg
        };

        if (useJoinHashAgg)
        {
            state.GroupAggStateId = cursorCount++;
            state.GroupAggSpec = BuildGroupAggSpec(state.GroupAggStateId, nGroupBy, resultExprs,
                aggInfoList, groupKeyResultColumns);
            state.GroupKeyBase = ctx.AllocTemp(nGroupBy);
            state.GroupArgBase = state.GroupAggSpec.ArgSlotCount > 0
                ? ctx.AllocTemp(state.GroupAggSpec.ArgSlotCount)
                : 0;
        }

        if (!isOuterKeyStreamingGroupBy && !useJoinHashAgg)
        {
            state.GroupSorterCursor = cursorCount++;
            b.AllocCursor(state.GroupSorterCursor + 1);
            b.AddOp4(
                Opcode.SorterOpen,
                state.GroupSorterCursor,
                nGroupBy,
                0,
                new P4Union { Ai = new int[nGroupBy] },
                P4Type.IntArray);
            state.GroupSortBase = ctx.AllocTemp(Math.Max(totalSorterCols, 1));
        }

        return state;
    }

    private static void MarkGroupedAggregateInnerIndexCoverage(
        Select sel,
        CompileContext ctx,
        List<(int cursor, int endLabel)> cursorMap,
        Expr? lateWhere,
        Expr?[] joinOnConds,
        List<ResultColumn> resultExprs,
        int[] matchedRegs,
        IndexJoinProbe?[] indexProbe,
        IndexInfo?[] innerIndexInfo,
        TableInfo?[] innerTableInfo,
        bool[] innerIndexCoversJoinBody)
    {
        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (indexProbe[i] == null || innerIndexInfo[i] == null || innerTableInfo[i] == null)
                continue;
            if (matchedRegs[i] >= 0)
                continue;

            innerIndexCoversJoinBody[i] = CanUseCoveredAggregateJoinScan(
                innerIndexInfo[i]!,
                innerTableInfo[i]!,
                cursorMap[i].cursor,
                lateWhere,
                lateWhere,
                joinOnConds,
                sel.OrderBy,
                resultExprs,
                sel,
                ctx);
        }
    }

    private static GroupedAggregateOuterAccess PlanGroupedAggregateOuterAccess(
        Select sel,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        bool caseSensitiveLike,
        List<(int cursor, int endLabel)> cursorMap,
        bool noMatchedJoinRegs,
        Expr? earlyWhere,
        Expr? lateWhere,
        Expr?[] joinOnConds,
        List<ResultColumn> resultExprs,
        ref int cursorCount)
    {
        var access = new GroupedAggregateOuterAccess
        {
            EarlyWhere = earlyWhere,
            LateWhere = lateWhere
        };

        if (cursorMap.Count == 0)
            return access;

        access.TableInfo = FindTableForCursor(ctx, cursorMap[0].cursor);

        if (cursorMap.Count > 1 &&
            noMatchedJoinRegs &&
            TryPlanOuterIndexScan(access.EarlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterIndexScan))
        {
            access.IndexPlan = plannedOuterIndexScan;
            access.EarlyWhere = RemovePlannedAccessTerms(access.EarlyWhere, access.IndexPlan);
            access.IndexInfo = schema.FindIndex(access.IndexPlan.IndexName!);
            access.TableInfo = FindTableForCursor(ctx, cursorMap[0].cursor);

            if (access.IndexInfo != null && access.TableInfo != null)
            {
                access.IndexCoversJoinBody = CanUseCoveredAggregateJoinScan(
                    access.IndexInfo,
                    access.TableInfo,
                    cursorMap[0].cursor,
                    access.EarlyWhere,
                    access.LateWhere,
                    joinOnConds,
                    sel.OrderBy,
                    resultExprs,
                    sel,
                    ctx);
            }

            access.IndexCursor = cursorCount++;
            b.AllocCursor(access.IndexCursor + 1);
            b.AddOp4Str(Opcode.OpenIndex, access.IndexCursor, 0, 0, access.IndexPlan.IndexName!);

            int prefixKeyCols = access.IndexPlan.IndexPrefixTerms?.Count ?? 0;
            access.IndexKeyCols = access.IndexPlan.Type == QueryPlan.PlanType.IndexEquality && prefixKeyCols > 0
                ? prefixKeyCols
                : prefixKeyCols + 1;
            access.IndexKeyReg = ctx.AllocTemp(Math.Max(access.IndexKeyCols, 1));
            access.IndexRowidReg = ctx.AllocTemp();

            if (access.IndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
            {
                access.InValueCursor = cursorCount++;
                b.AllocCursor(access.InValueCursor + 1);
                b.AddOp2(Opcode.OpenEphemeral, access.InValueCursor, 0);

                int valueRowidReg = ctx.AllocTemp();
                int valueRecordReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, valueRowidReg);
                foreach (var valueExpr in access.IndexPlan.InValues!)
                {
                    ExprCompiler.Compile(valueExpr, access.IndexKeyReg, ctx);
                    b.AddOp3(Opcode.MakeRecord, access.IndexKeyReg, 1, valueRecordReg);
                    b.AddOp2(Opcode.AddImm, valueRowidReg, 1);
                    b.AddOp3(Opcode.Insert, access.InValueCursor, valueRecordReg, valueRowidReg);
                }
            }
        }
        else if (cursorMap.Count > 1 &&
            noMatchedJoinRegs &&
            TryPlanOuterRowidScan(access.EarlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterRowidScan))
        {
            access.RowidPlan = plannedOuterRowidScan;
            access.EarlyWhere = RemovePlannedAccessTerms(access.EarlyWhere, access.RowidPlan);
            access.LateWhere = RemovePlannedAccessTerms(access.LateWhere, access.RowidPlan);
            access.RowidKeyReg = ctx.AllocTemp();
            if (access.RowidPlan.Type == QueryPlan.PlanType.RowidRange && access.RowidPlan.UpperBound != null)
                access.RowidUpperReg = ctx.AllocTemp();
        }

        return access;
    }

    private static void EmitGroupedAggregateOuterAccessStart(
        GroupedAggregateOuterAccess access,
        List<(int cursor, int endLabel)> cursorMap,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (access.IndexPlan != null)
        {
            int prefixKeyCols = access.IndexPlan.IndexPrefixTerms?.Count ?? 0;
            if (access.IndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
            {
                access.InValueAdvanceLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, access.InValueCursor, cursorMap[0].endLabel);
                access.InValueLoopTop = b.Vdbe.NOp;
                b.AddOp3(Opcode.Column, access.InValueCursor, 0, access.IndexKeyReg);
                b.AddOp4Int(Opcode.SeekGE, access.IndexCursor, access.InValueAdvanceLabel, access.IndexKeyReg, access.IndexKeyCols);
            }
            else if (access.IndexPlan.Type == QueryPlan.PlanType.IndexEquality)
            {
                if (prefixKeyCols > 0)
                    CompileIndexPrefix(access.IndexPlan, access.IndexKeyReg, ctx);
                else
                    ExprCompiler.Compile(access.IndexPlan.EqualityTerm!.Value.ValueExpr, access.IndexKeyReg, ctx);
                b.AddOp4Int(Opcode.SeekGE, access.IndexCursor, cursorMap[0].endLabel, access.IndexKeyReg, access.IndexKeyCols);
            }
            else if (access.IndexPlan.Type == QueryPlan.PlanType.IndexIsNull)
            {
                b.AddOp2(Opcode.Null, 0, access.IndexKeyReg);
                b.AddOp2(Opcode.Rewind, access.IndexCursor, cursorMap[0].endLabel);
            }
            else if (access.IndexPlan.LowerBound != null)
            {
                CompileIndexPrefix(access.IndexPlan, access.IndexKeyReg, ctx);
                ExprCompiler.Compile(access.IndexPlan.LowerBound.Value.ValueExpr, access.IndexKeyReg + prefixKeyCols, ctx);
                var seekOp = access.IndexPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                b.AddOp4Int(seekOp, access.IndexCursor, cursorMap[0].endLabel, access.IndexKeyReg, access.IndexKeyCols);
            }
            else if (prefixKeyCols > 0)
            {
                CompileIndexPrefix(access.IndexPlan, access.IndexKeyReg, ctx);
                b.AddOp4Int(Opcode.SeekGE, access.IndexCursor, cursorMap[0].endLabel, access.IndexKeyReg, prefixKeyCols);
            }
            else
            {
                b.AddOp2(Opcode.Rewind, access.IndexCursor, cursorMap[0].endLabel);
            }

            return;
        }

        if (access.RowidPlan != null)
        {
            if (access.RowidPlan.Type == QueryPlan.PlanType.RowidEquality)
            {
                ExprCompiler.Compile(access.RowidPlan.EqualityTerm!.Value.ValueExpr, access.RowidKeyReg, ctx);
                b.AddOp2(Opcode.IsNull, access.RowidKeyReg, cursorMap[0].endLabel);
                b.AddOp4Int(Opcode.SeekGE, cursorMap[0].cursor, cursorMap[0].endLabel, access.RowidKeyReg, 1);
            }
            else
            {
                if (access.RowidPlan.LowerBound != null)
                {
                    ExprCompiler.Compile(access.RowidPlan.LowerBound.Value.ValueExpr, access.RowidKeyReg, ctx);
                    b.AddOp2(Opcode.IsNull, access.RowidKeyReg, cursorMap[0].endLabel);
                    var seekOp = access.RowidPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                    b.AddOp4Int(seekOp, cursorMap[0].cursor, cursorMap[0].endLabel, access.RowidKeyReg, 1);
                }
                else
                {
                    b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                }

                if (access.RowidPlan.UpperBound != null)
                {
                    ExprCompiler.Compile(access.RowidPlan.UpperBound.Value.ValueExpr, access.RowidUpperReg, ctx);
                    b.AddOp2(Opcode.IsNull, access.RowidUpperReg, cursorMap[0].endLabel);
                }
            }

            return;
        }

        b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
    }

    private static void EmitGroupedAggregateOuterAccessCurrentRow(
        GroupedAggregateOuterAccess access,
        List<(int cursor, int endLabel)> cursorMap,
        int skipLabel,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (access.IndexPlan != null)
        {
            int prefixKeyCols = access.IndexPlan.IndexPrefixTerms?.Count ?? 0;
            if (access.IndexPlan.Type == QueryPlan.PlanType.IndexEquality ||
                access.IndexPlan.Type == QueryPlan.PlanType.IndexIsNull ||
                access.IndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
            {
                int exitLabel = access.IndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint
                    ? access.InValueAdvanceLabel
                    : cursorMap[0].endLabel;
                b.AddOp4Int(Opcode.IdxGT, access.IndexCursor, exitLabel, access.IndexKeyReg, access.IndexKeyCols);
            }
            else if (access.IndexPlan.UpperBound != null)
            {
                int upperKeyReg = ctx.AllocTemp(access.IndexKeyCols);
                CompileIndexPrefix(access.IndexPlan, upperKeyReg, ctx);
                ExprCompiler.Compile(access.IndexPlan.UpperBound.Value.ValueExpr, upperKeyReg + prefixKeyCols, ctx);
                var stopOp = access.IndexPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                b.AddOp4Int(stopOp, access.IndexCursor, cursorMap[0].endLabel, upperKeyReg, access.IndexKeyCols);
            }
            else if (prefixKeyCols > 0)
            {
                int prefixStopKeyReg = ctx.AllocTemp(prefixKeyCols);
                CompileIndexPrefix(access.IndexPlan, prefixStopKeyReg, ctx);
                b.AddOp4Int(Opcode.IdxGT, access.IndexCursor, cursorMap[0].endLabel, prefixStopKeyReg, prefixKeyCols);
            }

            b.AddOp2(Opcode.IdxRowid, access.IndexCursor, access.IndexRowidReg);
            if (access.IndexCoversJoinBody && access.IndexInfo != null && access.TableInfo != null)
            {
                access.CoveredColumnRegs = EmitCoveredIndexColumnCache(
                    access.IndexInfo,
                    access.TableInfo,
                    cursorMap[0].cursor,
                    access.IndexCursor,
                    access.IndexRowidReg,
                    ctx,
                    b);
            }
            else
            {
                b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, skipLabel, access.IndexRowidReg);
            }

            return;
        }

        if (access.RowidPlan != null)
        {
            int currentOuterRowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Rowid, cursorMap[0].cursor, currentOuterRowidReg);
            access.CoveredColumnRegs ??= new Dictionary<(int Cursor, int Column), int>(1);
            SeedRowidColumnCache(access.CoveredColumnRegs, access.TableInfo, cursorMap[0].cursor, currentOuterRowidReg);
            if (access.RowidPlan.Type == QueryPlan.PlanType.RowidEquality)
            {
                b.AddOp3(Opcode.Gt, currentOuterRowidReg, cursorMap[0].endLabel, access.RowidKeyReg);
            }
            else if (access.RowidPlan.UpperBound != null)
            {
                var stopOp = access.RowidPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                b.AddOp3(stopOp, currentOuterRowidReg, cursorMap[0].endLabel, access.RowidUpperReg);
            }
        }
    }

    private static Dictionary<(int Cursor, int Column), int>? EmitGroupedAggregateJoinStartup(
        GroupedAggregateJoinStartupContext startup,
        ref int cursorCount)
    {
        var b = startup.Builder;
        var ctx = startup.CompileCtx;
        var cursorMap = startup.CursorMap;

        if (cursorMap.Count == 0)
            return startup.OuterAccess.CoveredColumnRegs;

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (startup.IndexProbe[i] != null)
            {
                startup.IdxProbeCursor[i] = cursorCount++;
                b.AllocCursor(startup.IdxProbeCursor[i] + 1);
                b.AddOp4Str(Opcode.OpenIndex, startup.IdxProbeCursor[i], 0, 0,
                    startup.IndexProbe[i]!.Value.IndexName);
                startup.IdxProbeKeyCols[i] = Math.Max(1, startup.IndexProbe[i]!.Value.KeyColumnCount);
                startup.IdxProbeKeyReg[i] = ctx.AllocTemp(startup.IdxProbeKeyCols[i]);
            }
        }

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (startup.HashJoinKey[i] == null) continue;
            if (startup.IndexProbe[i] != null || startup.RowidProbeExpr[i] != null) continue;

            var spec = new HashJoinSpec(cursorMap[i].cursor, 0, 0, startup.HashJoinHtId[i]);
            b.AddOp4(Opcode.BuildHashTable, 0, 0, 0, new P4Union { P = spec }, P4Type.HashTableSpec);
            int endBuildLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, endBuildLabel);
            int buildTop = b.Vdbe.NOp;
            int innerKeyReg = ctx.AllocTemp();
            ExprCompiler.Compile(startup.HashJoinKey[i]!.Value.InnerKey, innerKeyReg, ctx);
            b.AddOp3(Opcode.AddRowToHashTable, startup.HashJoinHtId[i], cursorMap[i].cursor, innerKeyReg);
            b.AddOp2(Opcode.Next, cursorMap[i].cursor, buildTop);
            b.ResolveLabel(endBuildLabel);
        }

        EmitGroupedAggregateOuterAccessStart(startup.OuterAccess, cursorMap, ctx, b);
        startup.LoopTops.Add(b.Vdbe.NOp);
        EmitGroupedAggregateOuterAccessCurrentRow(startup.OuterAccess, cursorMap, startup.SkipLabel, ctx, b);
        var outerCoveredColumnRegs = startup.OuterAccess.CoveredColumnRegs;

        if (startup.IsOuterKeyStreamingGroupBy)
        {
            foreach (var (ci, _, _, _, _) in startup.AggInfoList)
                b.AddOp2(Opcode.Null, 0, startup.ResultBase + ci);
        }

        if (startup.EarlyWhere != null)
        {
            int earlyCondReg = ctx.AllocTemp();
            if (outerCoveredColumnRegs != null)
                ExprCompiler.CompileWithColumnCache(startup.EarlyWhere, earlyCondReg, ctx, outerCoveredColumnRegs);
            else
                ExprCompiler.Compile(startup.EarlyWhere, earlyCondReg, ctx);
            b.AddOp2(Opcode.IfNot, earlyCondReg, startup.SkipLabel);
        }

        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (startup.MatchedRegs[i] >= 0)
                b.AddOp2(Opcode.Integer, 0, startup.MatchedRegs[i]);

            if (startup.TvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvf))
            {
                for (int ai = 0; ai < tvf.args.Count; ai++)
                    ExprCompiler.Compile(tvf.args[ai], tvf.argReg + ai, ctx);
                if (tvf.args.Count == 0)
                    b.AddOp2(Opcode.Null, 0, tvf.argReg);
                b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvf.argReg, tvf.args.Count, tvf.funcName);
            }

            if (startup.RowidProbeExpr[i] != null)
            {
                startup.LoopTops.Add(-1);
            }
            else if (startup.IndexProbe[i] != null)
            {
                CompileIndexProbeKey(startup.IndexProbe[i]!.Value, startup.IdxProbeKeyReg[i], ctx,
                    outerCoveredColumnRegs);
                if (startup.MatchedRegs[i] >= 0)
                {
                    for (int keyCol = 0; keyCol < startup.IdxProbeKeyCols[i]; keyCol++)
                        b.AddOp2(Opcode.IsNull, startup.IdxProbeKeyReg[i] + keyCol, cursorMap[i].endLabel);
                }

                b.AddOp4Int(Opcode.SeekGE, startup.IdxProbeCursor[i], cursorMap[i].endLabel,
                    startup.IdxProbeKeyReg[i], startup.IdxProbeKeyCols[i]);
                startup.LoopTops.Add(b.Vdbe.NOp);
            }
            else if (startup.HashJoinKey[i] != null)
            {
                startup.HashJoinMatchReg[i] = ctx.AllocTemp();
                int probeKeyReg = ctx.AllocTemp();
                if (outerCoveredColumnRegs != null)
                    ExprCompiler.CompileWithColumnCache(startup.HashJoinKey[i]!.Value.OuterKey, probeKeyReg, ctx,
                        outerCoveredColumnRegs);
                else
                    ExprCompiler.Compile(startup.HashJoinKey[i]!.Value.OuterKey, probeKeyReg, ctx);
                b.AddOp3(Opcode.ProbeHashTable, startup.HashJoinHtId[i], probeKeyReg, startup.HashJoinMatchReg[i]);
                if (startup.MatchedRegs[i] >= 0)
                {
                    startup.HashJoinNoMatchLabel[i] = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, startup.HashJoinMatchReg[i], startup.HashJoinNoMatchLabel[i]);
                }
                else
                {
                    b.AddOp2(Opcode.IfNot, startup.HashJoinMatchReg[i], cursorMap[i].endLabel);
                }

                startup.LoopTops.Add(-2);
            }
            else
            {
                b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                startup.LoopTops.Add(b.Vdbe.NOp);
            }
        }

        return outerCoveredColumnRegs;
    }
}
