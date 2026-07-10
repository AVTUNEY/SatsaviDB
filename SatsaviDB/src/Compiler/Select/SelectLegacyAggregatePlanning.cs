using System;
using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private sealed class LegacyAggregateStreamingPlan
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

    private static LegacyAggregateStreamingPlan AnalyzeLegacyAggregateStreamingPlan(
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
        var plan = new LegacyAggregateStreamingPlan();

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
                    if (idx.Columns.Count >= gbCols.Count && idx.Descending.Count >= gbCols.Count)
                    {
                        bool matches = true;
                        for (int i = 0; i < gbCols.Count; i++)
                        {
                            if (!string.Equals(idx.Columns[i], gbCols[i], StringComparison.OrdinalIgnoreCase))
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
                                        StringComparison.OrdinalIgnoreCase))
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
