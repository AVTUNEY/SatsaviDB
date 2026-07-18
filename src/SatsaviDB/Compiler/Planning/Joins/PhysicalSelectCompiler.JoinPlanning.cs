using System;
using System.Collections.Generic;
using System.Linq;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalJoinAnalysis
    {
        public PhysicalJoinAnalysis(int cursorCount)
        {
            JoinOnConds = new Expr?[cursorCount];
            MatchedRegs = new int[cursorCount];
            RowidProbeExpr = new Expr?[cursorCount];
            IndexProbe = new IndexJoinProbe?[cursorCount];
            DeferredIndexProbe = new bool[cursorCount];
            IdxProbeCursor = new int[cursorCount];
            IdxProbeKeyReg = new int[cursorCount];
            IdxProbeKeyCols = new int[cursorCount];
            DeferredIndexProbeLoopTop = new int[cursorCount];
            InnerIndexInfo = new IndexInfo?[cursorCount];
            InnerTableInfo = new TableInfo?[cursorCount];
            InnerIndexCoversJoinBody = new bool[cursorCount];
            HashJoinKey = new (Expr InnerKey, Expr OuterKey)?[cursorCount];
            HashJoinHtId = new int[cursorCount];
            HashJoinMatchTop = new int[cursorCount];
            HashJoinMatchReg = new int[cursorCount];
            HashJoinNoMatchLabel = new int[cursorCount];

            for (int i = 0; i < cursorCount; i++)
            {
                MatchedRegs[i] = -1;
                IdxProbeCursor[i] = -1;
                IdxProbeKeyReg[i] = -1;
                IdxProbeKeyCols[i] = 1;
                DeferredIndexProbeLoopTop[i] = -1;
            }
        }

        public Expr?[] JoinOnConds { get; }
        public int[] MatchedRegs { get; }
        public Expr?[] RowidProbeExpr { get; }
        public IndexJoinProbe?[] IndexProbe { get; }
        public bool[] DeferredIndexProbe { get; }
        public int[] IdxProbeCursor { get; }
        public int[] IdxProbeKeyReg { get; }
        public int[] IdxProbeKeyCols { get; }
        public int[] DeferredIndexProbeLoopTop { get; }
        public IndexInfo?[] InnerIndexInfo { get; }
        public TableInfo?[] InnerTableInfo { get; }
        public bool[] InnerIndexCoversJoinBody { get; }
        public (Expr InnerKey, Expr OuterKey)?[] HashJoinKey { get; }
        public int[] HashJoinHtId { get; }
        public int[] HashJoinMatchTop { get; }
        public int[] HashJoinMatchReg { get; }
        public int[] HashJoinNoMatchLabel { get; }
        public int NextHashTableId { get; set; }
    }

    private sealed class PhysicalOuterAccess
    {
        public QueryPlan? IndexPlan { get; set; }
        public int IndexCursor { get; set; } = -1;
        public int IndexKeyReg { get; set; } = -1;
        public int IndexKeyCols { get; set; }
        public int IndexRowidReg { get; set; } = -1;
        public int InValueCursor { get; set; } = -1;
        public int InValueAdvanceLabel { get; set; } = -1;
        public int InValueLoopTop { get; set; } = -1;
        public IndexInfo? IndexInfo { get; set; }
        public TableInfo? TableInfo { get; set; }
        public bool IndexCoversJoinBody { get; set; }
        public Dictionary<(int Cursor, int Column), int>? CoveredColumnRegs { get; set; }
        public QueryPlan? RowidPlan { get; set; }
        public int RowidKeyReg { get; set; } = -1;
        public int RowidUpperReg { get; set; } = -1;
    }

    private static PhysicalJoinAnalysis AnalyzePhysicalJoins(
        Select sel,
        List<(int cursor, int endLabel)> cursorMap,
        IReadOnlyList<PhysicalPlanKind> physicalJoinStrategies,
        Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> tvfJoinInfo,
        Dictionary<int, (TableInfo ti, string? alias)> rTreeCursors,
        CompileContext ctx,
        DatabaseSchema schema)
    {
        var analysis = new PhysicalJoinAnalysis(cursorMap.Count);

        for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
        {
            var fromItem = sel.From[i];
            analysis.JoinOnConds[i] = BuildJoinCondExpr(fromItem);
            if ((fromItem.Join & (JoinType.Left | JoinType.Full)) != 0)
                analysis.MatchedRegs[i] = ctx.AllocTemp();
        }

        for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
        {
            if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
            if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;

            TableInfo? innerTable = null;
            int innerCursor = cursorMap[i].cursor;
            foreach (var (_, table, cursor) in ctx.Tables)
            {
                if (cursor == innerCursor)
                {
                    innerTable = table;
                    break;
                }
            }
            analysis.InnerTableInfo[i] = innerTable;

            var plannedJoinKind = i < physicalJoinStrategies.Count
                ? physicalJoinStrategies[i]
                : PhysicalPlanKind.NestedLoopJoin;

            if (plannedJoinKind == PhysicalPlanKind.RowidLookupJoin)
                analysis.RowidProbeExpr[i] = TryGetRowidJoinProbe(analysis.JoinOnConds[i], innerCursor, innerTable, ctx);

            if (analysis.RowidProbeExpr[i] == null && plannedJoinKind == PhysicalPlanKind.IndexedJoin)
            {
                analysis.IndexProbe[i] = TryGetIndexJoinProbe(analysis.JoinOnConds[i], innerCursor, innerTable, ctx, schema);
                if (analysis.IndexProbe[i] != null &&
                    IndexProbeRefsPriorIndexProbe(analysis.IndexProbe[i]!.Value, i, cursorMap, analysis.IndexProbe, ctx))
                {
                    analysis.DeferredIndexProbe[i] = analysis.MatchedRegs[i] < 0;
                    if (!analysis.DeferredIndexProbe[i])
                        analysis.IndexProbe[i] = null;
                }
                if (analysis.IndexProbe[i] != null && innerTable != null)
                {
                    analysis.InnerIndexInfo[i] = schema.FindIndex(analysis.IndexProbe[i]!.Value.IndexName);
                    analysis.InnerTableInfo[i] = innerTable;
                }
            }
        }

        int nextHashTableId = 0;
        for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
        {
            if (i >= physicalJoinStrategies.Count || physicalJoinStrategies[i] != PhysicalPlanKind.HashJoin) continue;
            if (analysis.RowidProbeExpr[i] != null || analysis.IndexProbe[i] != null) continue;
            if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
            if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;

            var hashKey = TryGetHashJoinKey(analysis.JoinOnConds[i], cursorMap[i].cursor, ctx);
            if (hashKey != null && !ExprRefsPriorIndexProbe(hashKey.Value.OuterKey, i, cursorMap, analysis.IndexProbe, ctx))
            {
                analysis.HashJoinKey[i] = hashKey;
                analysis.HashJoinHtId[i] = nextHashTableId++;
            }
        }
        analysis.NextHashTableId = nextHashTableId;

        return analysis;
    }

    private static void OpenPhysicalJoinIndexProbes(
        PhysicalJoinAnalysis analysis,
        List<(int cursor, int endLabel)> cursorMap,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (analysis.IndexProbe[i] == null)
                continue;

            analysis.IdxProbeCursor[i] = cursorCount++;
            b.AllocCursor(analysis.IdxProbeCursor[i] + 1);
            b.AddOp4Str(Opcode.OpenIndex, analysis.IdxProbeCursor[i], 0, 0, analysis.IndexProbe[i]!.Value.IndexName);
            analysis.IdxProbeKeyCols[i] = Math.Max(1, analysis.IndexProbe[i]!.Value.KeyColumnCount);
            analysis.IdxProbeKeyReg[i] = ctx.AllocTemp(analysis.IdxProbeKeyCols[i]);
        }
    }

    private static void EmitPhysicalHashJoinBuilds(
        PhysicalJoinAnalysis analysis,
        List<(int cursor, int endLabel)> cursorMap,
        CompileContext ctx,
        VdbeBuilder b)
    {
        for (int i = 1; i < cursorMap.Count; i++)
        {
            if (analysis.HashJoinKey[i] == null) continue;
            if (analysis.IndexProbe[i] != null || analysis.RowidProbeExpr[i] != null) continue;

            var spec = new HashJoinSpec(cursorMap[i].cursor, 0, 0, analysis.HashJoinHtId[i]);
            b.AddOp4(Opcode.BuildHashTable, 0, 0, 0, new P4Union { P = spec }, P4Type.HashTableSpec);
            int endBuildLabel = b.MakeLabel();
            b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, endBuildLabel);
            int buildTop = b.Vdbe.NOp;
            int innerKeyReg = ctx.AllocTemp();
            ExprCompiler.Compile(analysis.HashJoinKey[i]!.Value.InnerKey, innerKeyReg, ctx);
            b.AddOp3(Opcode.AddRowToHashTable, analysis.HashJoinHtId[i], cursorMap[i].cursor, innerKeyReg);
            b.AddOp2(Opcode.Next, cursorMap[i].cursor, buildTop);
            b.ResolveLabel(endBuildLabel);
        }
    }

    private static PhysicalOuterAccess PlanPhysicalOuterAccess(
        Select sel,
        List<ResultColumn> resultExprs,
        List<(int cursor, int endLabel)> cursorMap,
        Expr? earlyWhere,
        Expr? lateWhere,
        PhysicalJoinAnalysis joinAnalysis,
        CompileContext ctx,
        DatabaseSchema schema,
        VdbeBuilder b,
        bool caseSensitiveLike,
        ref int cursorCount,
        out Expr? updatedEarlyWhere)
    {
        var access = new PhysicalOuterAccess();
        updatedEarlyWhere = earlyWhere;

        if (cursorMap.Count == 0)
            return access;

        access.TableInfo = FindTableForCursor(ctx, cursorMap[0].cursor);

        if (cursorMap.Count > 1 &&
            joinAnalysis.MatchedRegs.All(r => r < 0) &&
            TryPlanOuterIndexScan(earlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterIndexScan))
        {
            access.IndexPlan = plannedOuterIndexScan;
            updatedEarlyWhere = RemovePlannedAccessTerms(earlyWhere, access.IndexPlan);
            access.IndexInfo = schema.FindIndex(access.IndexPlan.IndexName!);
            access.TableInfo = FindTableForCursor(ctx, cursorMap[0].cursor);

            if (access.IndexInfo != null && access.TableInfo != null)
            {
                access.IndexCoversJoinBody = CanUseCoveredOuterIndexJoinScan(
                    access.IndexInfo,
                    access.TableInfo,
                    cursorMap[0].cursor,
                    updatedEarlyWhere,
                    lateWhere,
                    joinAnalysis.JoinOnConds,
                    sel.OrderBy,
                    resultExprs,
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
                OpenPhysicalOuterInValueCursor(access, ctx, b, ref cursorCount);
        }
        else if (cursorMap.Count > 1 &&
            TryPlanOuterRowidScan(earlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterRowidScan))
        {
            access.RowidPlan = plannedOuterRowidScan;
            updatedEarlyWhere = RemovePlannedAccessTerms(earlyWhere, access.RowidPlan);
            access.RowidKeyReg = ctx.AllocTemp();
            if (access.RowidPlan.Type == QueryPlan.PlanType.RowidRange && access.RowidPlan.UpperBound != null)
                access.RowidUpperReg = ctx.AllocTemp();
        }

        return access;
    }

    private static void OpenPhysicalOuterInValueCursor(
        PhysicalOuterAccess access,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        access.InValueCursor = cursorCount++;
        b.AllocCursor(access.InValueCursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, access.InValueCursor, 0);

        int valueRowidReg = ctx.AllocTemp();
        int valueRecordReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, valueRowidReg);
        foreach (var valueExpr in access.IndexPlan!.InValues!)
        {
            ExprCompiler.Compile(valueExpr, access.IndexKeyReg, ctx);
            b.AddOp3(Opcode.MakeRecord, access.IndexKeyReg, 1, valueRecordReg);
            b.AddOp2(Opcode.AddImm, valueRowidReg, 1);
            b.AddOp3(Opcode.Insert, access.InValueCursor, valueRecordReg, valueRowidReg);
        }
    }

    private static TableInfo? FindTableForCursor(CompileContext ctx, int cursor)
    {
        foreach (var (_, table, tableCursor) in ctx.Tables)
            if (tableCursor == cursor)
                return table;
        return null;
    }

    private static void EmitPhysicalOuterAccessStart(
        PhysicalOuterAccess access,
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

    private static void EmitPhysicalOuterAccessCurrentRow(
        PhysicalOuterAccess access,
        List<(int cursor, int endLabel)> cursorMap,
        int outerAdvanceLabel,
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
                b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, outerAdvanceLabel, access.IndexRowidReg);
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
}
