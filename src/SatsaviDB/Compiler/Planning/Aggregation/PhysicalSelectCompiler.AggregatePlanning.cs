using System;
using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalAggregateStreamingPlan
    {
        public IndexInfo? StreamingGroupByIndex;
        public QueryPlan? StreamingGroupByIndexPlan;
        public int StreamingGroupByKeyOffset;
        public bool IsStreamingGroupBy;
        public bool IsEqualityPrefixStreamingGroupBy;
        public bool IsRowidStreamingGroupBy;
        public bool IsOuterKeyStreamingGroupBy;
        public bool IsCoveringGroupBy;
    }

    private sealed class PhysicalAggregateJoinState
    {
        public Expr?[] JoinOnConds = [];
        public int[] MatchedRegs = [];
        public Expr?[] RowidProbeExpr = [];
        public IndexJoinProbe?[] IndexProbe = [];
        public bool[] IndexProbeRowidOnly = [];
        public int[] IdxProbeCursor = [];
        public int[] IdxProbeKeyReg = [];
        public int[] IdxProbeKeyCols = [];
        public IndexInfo?[] InnerIndexInfo = [];
        public TableInfo?[] InnerTableInfo = [];
        public bool[] InnerIndexCoversJoinBody = [];
        public (Expr InnerKey, Expr OuterKey)?[] HashJoinKey = [];
        public int[] HashJoinHtId = [];
        public int[] HashJoinMatchTop = [];
        public int[] HashJoinMatchReg = [];
        public int[] HashJoinNoMatchLabel = [];
    }

    private sealed class PhysicalAggregateExecutionModes
    {
        public bool CanUseHashGroupByFastPath;
        public bool CanUseHashGroupByJoinFastPath;
    }

    private static PhysicalAggregateJoinState AnalyzePhysicalAggregateJoinState(
        Select sel,
        SelectPlan selectPlan,
        DatabaseSchema schema,
        CompileContext ctx,
        List<(int cursor, int endLabel)> cursorMap,
        Dictionary<int, (TableInfo ti, string? alias)> rTreeCursors,
        Dictionary<int, (string funcName, IReadOnlyList<Expr> args, int argReg)> tvfJoinInfo,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList)
    {
        var state = new PhysicalAggregateJoinState
        {
            JoinOnConds = new Expr?[cursorMap.Count],
            MatchedRegs = new int[cursorMap.Count],
            RowidProbeExpr = new Expr?[cursorMap.Count],
            IndexProbe = new IndexJoinProbe?[cursorMap.Count],
            IndexProbeRowidOnly = new bool[cursorMap.Count],
            IdxProbeCursor = new int[cursorMap.Count],
            IdxProbeKeyReg = new int[cursorMap.Count],
            IdxProbeKeyCols = new int[cursorMap.Count],
            InnerIndexInfo = new IndexInfo?[cursorMap.Count],
            InnerTableInfo = new TableInfo?[cursorMap.Count],
            InnerIndexCoversJoinBody = new bool[cursorMap.Count],
            HashJoinKey = new (Expr InnerKey, Expr OuterKey)?[cursorMap.Count],
            HashJoinHtId = new int[cursorMap.Count],
            HashJoinMatchTop = new int[cursorMap.Count],
            HashJoinMatchReg = new int[cursorMap.Count],
            HashJoinNoMatchLabel = new int[cursorMap.Count]
        };

        for (int i = 0; i < cursorMap.Count; i++)
        {
            state.MatchedRegs[i] = -1;
            state.IdxProbeCursor[i] = -1;
            state.IdxProbeKeyReg[i] = -1;
            state.IdxProbeKeyCols[i] = 1;
        }

        for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
        {
            var fi = sel.From[i];
            state.JoinOnConds[i] = BuildJoinCondExpr(fi);
            if ((fi.Join & (JoinType.Left | JoinType.Full)) != 0)
                state.MatchedRegs[i] = ctx.AllocTemp();
        }

        var physicalJoinStrategies = selectPlan.JoinStrategies;
        for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
        {
            if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
            if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;

            TableInfo? innerTable = null;
            int innerCursor = cursorMap[i].cursor;
            foreach (var (_, table, cursor) in ctx.Tables)
            {
                if (cursor != innerCursor)
                    continue;

                innerTable = table;
                break;
            }

            state.InnerTableInfo[i] = innerTable;

            var plannedJoinKind = i < physicalJoinStrategies.Count
                ? physicalJoinStrategies[i]
                : PhysicalPlanKind.NestedLoopJoin;

            if (state.MatchedRegs[i] < 0 && plannedJoinKind == PhysicalPlanKind.RowidLookupJoin)
                state.RowidProbeExpr[i] = TryGetRowidJoinProbe(state.JoinOnConds[i], innerCursor, innerTable, ctx);

            if (state.RowidProbeExpr[i] == null && plannedJoinKind == PhysicalPlanKind.IndexedJoin)
            {
                state.IndexProbe[i] = TryGetIndexJoinProbe(state.JoinOnConds[i], innerCursor, innerTable, ctx, schema);
                if (state.IndexProbe[i] != null &&
                    IndexProbeRefsPriorIndexProbe(state.IndexProbe[i]!.Value, i, cursorMap, state.IndexProbe, ctx))
                {
                    state.IndexProbe[i] = null;
                }

                if (state.IndexProbe[i] != null && innerTable != null)
                {
                    state.InnerIndexInfo[i] = schema.FindIndex(state.IndexProbe[i]!.Value.IndexName);
                    state.InnerTableInfo[i] = innerTable;
                }
            }
        }

        for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
        {
            if (state.IndexProbe[i] == null || state.IndexProbe[i]!.Value.Residual != null)
                continue;

            if (InnerCursorRefsRequireOnlyRowid(sel, resultExprs, aggInfoList, nonAggInfoList,
                    cursorMap[i].cursor, ctx))
                state.IndexProbeRowidOnly[i] = true;
        }

        int nextHashTableId = 100;
        for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
        {
            if (i >= physicalJoinStrategies.Count || physicalJoinStrategies[i] != PhysicalPlanKind.HashJoin) continue;
            if (state.RowidProbeExpr[i] != null || state.IndexProbe[i] != null) continue;
            if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
            if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;

            var hashJoinKey = TryGetHashJoinKey(state.JoinOnConds[i], cursorMap[i].cursor, ctx);
            if (hashJoinKey != null && !ExprRefsPriorIndexProbe(hashJoinKey.Value.OuterKey, i, cursorMap,
                    state.IndexProbe, ctx))
            {
                state.HashJoinKey[i] = hashJoinKey;
                state.HashJoinHtId[i] = nextHashTableId++;
            }
        }

        return state;
    }

    private static PhysicalAggregateExecutionModes AnalyzePhysicalAggregateExecutionModes(
        Select sel,
        List<(int cursor, int endLabel)> cursorMap,
        PhysicalAggregateShape aggregateShape,
        bool hasGroupBy,
        bool isStreamingGroupBy,
        bool isOuterKeyStreamingGroupBy)
    {
        bool shapeCanUseHashGroupBy =
            aggregateShape.WrappedAggColSet.Count == 0 &&
            aggregateShape.FilterSlotMap.Count == 0 &&
            !sel.Distinct &&
            aggregateShape.GroupedStoredNonAggInfoList.Count == 0 &&
            aggregateShape.AllGroupKeysProjected;

        return new PhysicalAggregateExecutionModes
        {
            CanUseHashGroupByFastPath =
                hasGroupBy &&
                cursorMap.Count == 1 &&
                !isStreamingGroupBy &&
                shapeCanUseHashGroupBy,

            CanUseHashGroupByJoinFastPath =
                hasGroupBy &&
                cursorMap.Count > 1 &&
                !isStreamingGroupBy &&
                !isOuterKeyStreamingGroupBy &&
                shapeCanUseHashGroupBy &&
                aggregateShape.HiddenWrappedAggs.Count == 0 &&
                !aggregateShape.HasHiddenHavingAggs &&
                !sel.From.Any(fi => (fi.Join & JoinType.Full) != 0)
        };
    }

    private static PhysicalAggregateStreamingPlan AnalyzePhysicalAggregateStreamingPlan(
        Select sel,
        DatabaseSchema schema,
        CompileContext ctx,
        List<(int cursor, int endLabel)> cursorMap,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        HashSet<int> wrappedAggColSet,
        Dictionary<int, int> filterSlotMap,
        int nGroupBy,
        bool hasGroupBy,
        bool requestedAggOrderBy,
        bool orderByMatchesGroupBy,
        int hiddenWrappedAggCount)
    {
        var plan = new PhysicalAggregateStreamingPlan();

        if (hasGroupBy && (!requestedAggOrderBy || orderByMatchesGroupBy) && cursorMap.Count == 1 && sel.Where == null
            && hiddenWrappedAggCount == 0 && wrappedAggColSet.Count == 0
            && filterSlotMap.Count == 0 && nGroupBy > 0)
        {
            bool allGroupBySimple = sel.GroupBy!.All(g => g.Kind == ExprKind.Column && g.Name != null);
            if (allGroupBySimple)
            {
                var gbCols = sel.GroupBy!.Select(g => g.Name!).ToList();
                var (_, tInfo0, _) = ctx.Tables[0];
                foreach (var idx in schema.IndexesForTable(tInfo0.Name))
                {
                    if (idx.Columns.Count >= gbCols.Count && idx.Descending.Count >= gbCols.Count &&
                        IndexUsability.IsFullColumnIndex(idx))
                    {
                        bool matches = true;
                        for (int i = 0; i < gbCols.Count; i++)
                        {
                            if (!string.Equals(idx.Columns[i], gbCols[i], StringComparison.OrdinalIgnoreCase) ||
                                (requestedAggOrderBy && idx.Descending[i]))
                            {
                                matches = false;
                                break;
                            }
                        }

                        if (matches)
                        {
                            plan.StreamingGroupByIndex = idx;
                            plan.IsStreamingGroupBy = true;
                            plan.StreamingGroupByKeyOffset = 0;
                            break;
                        }
                    }
                }
            }
        }

        if (!plan.IsStreamingGroupBy &&
            hasGroupBy &&
            (!requestedAggOrderBy || orderByMatchesGroupBy) &&
            cursorMap.Count == 1 &&
            sel.Where != null &&
            hiddenWrappedAggCount == 0 &&
            wrappedAggColSet.Count == 0 &&
            filterSlotMap.Count == 0 &&
            nGroupBy > 0)
        {
            bool allGroupBySimple = sel.GroupBy!.All(g => g.Kind == ExprKind.Column && g.Name != null);
            if (allGroupBySimple)
            {
                var tableEntry = ctx.Tables.Find(t => t.Cursor == cursorMap[0].cursor);
                if (!string.IsNullOrEmpty(tableEntry.Alias) && tableEntry.Table != null)
                {
                    var terms = CollectWhereTerms(sel.Where);
                    var qplan = SelectQueryPlan(terms, tableEntry.Alias, tableEntry.Table, schema);
                    if (qplan.Type == QueryPlan.PlanType.IndexEquality &&
                        qplan.IndexPrefixTerms is { Count: > 0 } &&
                        qplan.RemainingTerms.Count == 0)
                    {
                        var idx = schema.FindIndex(qplan.IndexName!);
                        int prefixCount = qplan.IndexPrefixTerms.Count;
                        if (idx != null && idx.Columns.Count >= prefixCount + nGroupBy)
                        {
                            bool matches = true;
                            for (int i = 0; i < nGroupBy; i++)
                            {
                                if (!string.Equals(
                                        idx.Columns[prefixCount + i],
                                        sel.GroupBy![i].Name,
                                        StringComparison.OrdinalIgnoreCase) ||
                                    (requestedAggOrderBy &&
                                     prefixCount + i < idx.Descending.Count &&
                                     idx.Descending[prefixCount + i]))
                                {
                                    matches = false;
                                    break;
                                }
                            }

                            if (matches)
                            {
                                plan.StreamingGroupByIndex = idx;
                                plan.StreamingGroupByIndexPlan = qplan;
                                plan.StreamingGroupByKeyOffset = prefixCount;
                                plan.IsStreamingGroupBy = true;
                                plan.IsEqualityPrefixStreamingGroupBy = true;
                            }
                        }
                    }
                }
            }
        }

        if (!plan.IsStreamingGroupBy &&
            hasGroupBy &&
            (!requestedAggOrderBy || orderByMatchesGroupBy) &&
            cursorMap.Count == 1 &&
            hiddenWrappedAggCount == 0 &&
            wrappedAggColSet.Count == 0 &&
            filterSlotMap.Count == 0 &&
            !sel.Distinct &&
            nGroupBy == 1 &&
            sel.GroupBy![0].Kind == ExprKind.Column)
        {
            string? groupColumnName = sel.GroupBy[0].Name;
            if (groupColumnName != null)
            {
                var tableEntry = ctx.Tables.Find(t => t.Cursor == cursorMap[0].cursor);
                var pkColumn = tableEntry.Table?.FindColumn(groupColumnName);
                if (pkColumn != null && IsIntegerPrimaryKey(pkColumn))
                {
                    plan.IsStreamingGroupBy = true;
                    plan.IsRowidStreamingGroupBy = true;
                }
            }
        }

        if (hasGroupBy && cursorMap.Count == 2
            && hiddenWrappedAggCount == 0 && wrappedAggColSet.Count == 0
            && filterSlotMap.Count == 0 && nGroupBy > 0)
        {
            var outerTblEntry = ctx.Tables.Find(t => t.Cursor == cursorMap[0].cursor);
            if (outerTblEntry.Table != null)
            {
                bool allGbOuter = true;
                bool hasOuterPk = false;
                for (int k = 0; k < nGroupBy && allGbOuter; k++)
                {
                    var gbExpr = sel.GroupBy![k];
                    if (gbExpr.Kind != ExprKind.Column || gbExpr.Name == null)
                    {
                        allGbOuter = false;
                        break;
                    }

                    var tblQual = gbExpr.TableName;
                    string outerRefName = outerTblEntry.Alias ?? outerTblEntry.Table.Name;
                    if (tblQual != null
                        && !string.Equals(tblQual, outerRefName, StringComparison.OrdinalIgnoreCase))
                    {
                        allGbOuter = false;
                        break;
                    }

                    if (tblQual == null)
                    {
                        for (int ti2 = 1; ti2 < ctx.Tables.Count && allGbOuter; ti2++)
                        {
                            if (ctx.Tables[ti2].Table?.Columns.Any(c =>
                                    string.Equals(c.Name, gbExpr.Name,
                                        StringComparison.OrdinalIgnoreCase)) == true)
                                allGbOuter = false;
                        }
                    }

                    var outerCol = outerTblEntry.Table.Columns.FirstOrDefault(c =>
                        string.Equals(c.Name, gbExpr.Name, StringComparison.OrdinalIgnoreCase));
                    if (outerCol != null && IsIntegerPrimaryKey(outerCol)) hasOuterPk = true;
                }

                plan.IsOuterKeyStreamingGroupBy = allGbOuter && hasOuterPk;
            }
        }

        plan.IsCoveringGroupBy = plan.IsStreamingGroupBy;
        if (plan.IsCoveringGroupBy)
        {
            foreach (var (_, _, na, star, _) in aggInfoList)
            {
                if (!(star || na == 0))
                {
                    plan.IsCoveringGroupBy = false;
                    break;
                }
            }

            if (plan.IsCoveringGroupBy)
            {
                foreach (var (ci2c, _) in nonAggInfoList)
                {
                    var e2c = resultExprs[ci2c].Expression;
                    if (e2c?.Kind != ExprKind.Column)
                    {
                        plan.IsCoveringGroupBy = false;
                        break;
                    }

                    bool found = false;
                    for (int k = 0; k < nGroupBy; k++)
                    {
                        if (string.Equals(sel.GroupBy![k].Name, e2c.Name, StringComparison.OrdinalIgnoreCase))
                        {
                            found = true;
                            break;
                        }
                    }

                    if (!found)
                    {
                        plan.IsCoveringGroupBy = false;
                        break;
                    }
                }
            }
        }

        if (plan.IsStreamingGroupBy && !plan.IsCoveringGroupBy)
        {
            if (!plan.IsRowidStreamingGroupBy && !plan.IsEqualityPrefixStreamingGroupBy)
            {
                plan.IsStreamingGroupBy = false;
                plan.StreamingGroupByIndex = null;
            }
        }

        return plan;
    }
}
