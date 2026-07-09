using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private sealed class LegacyJoinAnalysis
    {
        public LegacyJoinAnalysis(int cursorCount)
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

    private static LegacyJoinAnalysis AnalyzeLegacyJoins(
        Select sel,
        List<(int cursor, int endLabel)> cursorMap,
        IReadOnlyList<PhysicalPlanKind> physicalJoinStrategies,
        Dictionary<int, (string funcName, List<Expr> args, int argReg)> tvfJoinInfo,
        Dictionary<int, (TableInfo ti, string? alias)> rTreeCursors,
        CompileContext ctx,
        DatabaseSchema schema)
    {
        var analysis = new LegacyJoinAnalysis(cursorMap.Count);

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

    private static void OpenLegacyJoinIndexProbes(
        LegacyJoinAnalysis analysis,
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

    private static void EmitLegacyHashJoinBuilds(
        LegacyJoinAnalysis analysis,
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
}
