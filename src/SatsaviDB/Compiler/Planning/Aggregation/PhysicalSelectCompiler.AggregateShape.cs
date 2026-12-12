using SatsaviDB.Functions;
using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalAggregateShape
    {
        public List<(int ci, string fn, int na, bool star, int slot)> AggInfoList = [];
        public List<(int ci, int slot)> NonAggInfoList = [];
        public int TotalAggSlots;
        public int TotalNonAggSlots;
        public List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)> HiddenWrappedAggs = [];
        public Dictionary<string, int> HiddenWrappedAggKeyMap = new(ExpressionText.Comparer);
        public HashSet<int> WrappedAggColSet = [];
        public int HiddenWrappedArgSlots;
        public Dictionary<string, int> GroupKeyExprSlots = new(ExpressionText.Comparer);
        public List<(int ci, int slot)> GroupedStoredNonAggInfoList = [];
        public Dictionary<int, int> GroupedNonAggGroupKeyMap = [];
        public int TotalStoredNonAggSlots;
        public int[] GroupKeyResultColumns = [];
        public bool AllGroupKeysProjected;
        public bool HasHiddenHavingAggs;
        public Dictionary<int, int> FilterSlotMap = [];
        public int TotalFilterSlots;
        public int TotalDataCols;
        public int TotalSorterCols;
    }

    private static PhysicalAggregateShape AnalyzePhysicalAggregateShape(
        Select sel,
        List<ResultColumn> resultExprs,
        int nCols,
        bool hasGroupBy,
        int nGroupBy,
        CompileContext ctx)
    {
        var shape = new PhysicalAggregateShape();

        ClassifyAggregateResultColumns(resultExprs, nCols, shape, ctx);
        FindHiddenWrappedAggregates(resultExprs, shape, ctx);
        BuildGroupedNonAggregateLayout(sel, resultExprs, hasGroupBy, nGroupBy, shape);
        DetectHiddenHavingAggregates(sel, resultExprs, shape, ctx);
        AssignAggregateFilterSlots(resultExprs, shape);

        shape.TotalDataCols = shape.TotalAggSlots + shape.TotalStoredNonAggSlots
                              + shape.HiddenWrappedArgSlots + shape.TotalFilterSlots;
        shape.TotalSorterCols = nGroupBy + shape.TotalDataCols;

        return shape;
    }

    private static void ClassifyAggregateResultColumns(
        List<ResultColumn> resultExprs,
        int nCols,
        PhysicalAggregateShape shape,
        CompileContext ctx)
    {
        shape.AggInfoList = new List<(int ci, string fn, int na, bool star, int slot)>(nCols);
        shape.NonAggInfoList = new List<(int ci, int slot)>(nCols);

        for (int i = 0; i < nCols; i++)
        {
            var ex = resultExprs[i].Expression;
            if (IsAggCall(ex))
            {
                var aggregateExpr = ex!;
                string fn = AggregateImplementationName(aggregateExpr, ctx);
                bool star = SqlIdentifier.Equals(fn, "COUNT")
                            && aggregateExpr.Args?.Count == 1 && aggregateExpr.Args[0].Kind == ExprKind.Star;
                int na = star ? 0 : (aggregateExpr.Args?.Count ?? 0);
                shape.AggInfoList.Add((i, fn, na, star, shape.TotalAggSlots));
                shape.TotalAggSlots += na;
            }
            else
            {
                shape.NonAggInfoList.Add((i, shape.TotalNonAggSlots));
                shape.TotalNonAggSlots++;
            }
        }
    }

    private static void FindHiddenWrappedAggregates(
        List<ResultColumn> resultExprs,
        PhysicalAggregateShape shape,
        CompileContext ctx)
    {
        var aggExprKeySet = BuildAggregateExpressionKeySet(resultExprs, shape.AggInfoList);
        var nestedAggExprs = new List<Expr>();

        foreach (var (ciW, _) in shape.NonAggInfoList)
        {
            nestedAggExprs.Clear();
            CollectAggCalls(resultExprs[ciW].Expression, nestedAggExprs);
            if (nestedAggExprs.Count == 0)
                continue;

            shape.WrappedAggColSet.Add(ciW);
            foreach (var nestedAgg in nestedAggExprs)
                AddHiddenWrappedAggregate(nestedAgg, aggExprKeySet, shape, ctx);
        }
    }

    private static HashSet<string> BuildAggregateExpressionKeySet(
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList)
    {
        var aggExprKeySet = new HashSet<string>(ExpressionText.Comparer);
        foreach (var (ci, _, _, _, _) in aggInfoList)
            aggExprKeySet.Add(StatementSerializer.ExprToSql(resultExprs[ci].Expression));
        return aggExprKeySet;
    }

    private static void AddHiddenWrappedAggregate(
        Expr aggregateExpr,
        HashSet<string> projectedAggregateKeys,
        PhysicalAggregateShape shape,
        CompileContext ctx)
    {
        string key = StatementSerializer.ExprToSql(aggregateExpr);
        if (shape.HiddenWrappedAggKeyMap.ContainsKey(key))
            return;

        if (projectedAggregateKeys.Contains(key))
        {
            shape.HiddenWrappedAggKeyMap[key] = -1;
            return;
        }

        string fn = AggregateImplementationName(aggregateExpr, ctx);
        bool star = SqlIdentifier.Equals(fn, "COUNT")
                    && aggregateExpr.Args?.Count == 1 && aggregateExpr.Args[0].Kind == ExprKind.Star;
        int nArgs = star ? 0 : (aggregateExpr.Args?.Count ?? 0);

        shape.HiddenWrappedAggKeyMap[key] = shape.HiddenWrappedAggs.Count;
        shape.HiddenWrappedAggs.Add((fn, nArgs, star, shape.HiddenWrappedArgSlots, 0, aggregateExpr));
        shape.HiddenWrappedArgSlots += nArgs;
    }

    private static string AggregateImplementationName(Expr expression, CompileContext ctx)
    {
        string name = AggregateImplementationName(expression);
        string? suffix = AggregateCollationSuffix(expression, ctx);
        return suffix == null ? name : name + suffix;
    }

    internal static bool HasCollatedAggregate(Select select, DatabaseSchema schema)
    {
        CompileContext? ctx = null;
        foreach (var column in select.Columns)
            if (column.Expression != null && ContainsCollatedAggregate(column.Expression, select, schema, ref ctx))
                return true;
        return select.Having != null && ContainsCollatedAggregate(select.Having, select, schema, ref ctx);
    }

    private static bool ContainsCollatedAggregate(Expr expr, Select select, DatabaseSchema schema, ref CompileContext? ctx)
    {
        if (expr.Kind == ExprKind.Function && expr.Over == null && IsCollatableAggregate(expr))
        {
            ctx ??= ExprCompiler.BuildSelectScope(select, new CompileContext { Schema = schema });
            if (AggregateCollationSuffix(expr, ctx) != null)
                return true;
        }
        if (expr.Args != null)
            foreach (var arg in expr.Args)
                if (ContainsCollatedAggregate(arg, select, schema, ref ctx))
                    return true;
        return false;
    }

    private static bool IsCollatableAggregate(Expr expression)
    {
        if (expression.Args is not { Count: 1 } || expression.Args[0].Kind == ExprKind.Star)
            return false;
        string? upper = expression.Name?.ToUpperInvariant();
        return upper is "MIN" or "MAX" ||
               (expression.Distinct && DistinctImplementationName(upper) != null);
    }

    internal static string? AggregateCollationSuffix(Expr expression, CompileContext ctx)
    {
        if (!IsCollatableAggregate(expression))
            return null;
        string? collation = ExprCompiler.GetOrderByCollation(expression.Args![0], ctx);
        if (IndexInfo.IsBinaryCollation(collation))
            return null;
        return collation!.ToUpperInvariant() switch
        {
            "NOCASE" => "__nocase",
            "RTRIM" => "__rtrim",
            _ => null,
        };
    }

    private static string AggregateImplementationName(Expr expression)
    {
        if (expression.Distinct && expression.Args is { Count: 1 })
            return DistinctImplementationName(expression.Name?.ToUpperInvariant()) ?? expression.Name ?? "count";

        return expression.Name ?? "count";
    }

    private static string? DistinctImplementationName(string? upperName)
        => upperName switch
        {
            "COUNT" => "__count_distinct",
            "SUM" => "__sum_distinct",
            "TOTAL" => "__total_distinct",
            "AVG" => "__avg_distinct",
            "GROUP_CONCAT" or "JSON_GROUP_ARRAY" or "MEDIAN" or "FIRST" or "LAST"
                => AggregateFunctions.DistinctWrapperPrefix + upperName.ToLowerInvariant(),
            _ => null,
        };

    private static void BuildGroupedNonAggregateLayout(
        Select sel,
        List<ResultColumn> resultExprs,
        bool hasGroupBy,
        int nGroupBy,
        PhysicalAggregateShape shape)
    {
        if (hasGroupBy)
        {
            for (int k = 0; k < nGroupBy; k++)
                shape.GroupKeyExprSlots[StatementSerializer.ExprToSql(sel.GroupBy![k])] = k;
        }

        shape.GroupedStoredNonAggInfoList = new List<(int ci, int slot)>(shape.NonAggInfoList.Count);
        foreach (var (ci, _) in shape.NonAggInfoList)
        {
            var expr = resultExprs[ci].Expression;
            if (!shape.WrappedAggColSet.Contains(ci)
                && expr != null
                && shape.GroupKeyExprSlots.TryGetValue(StatementSerializer.ExprToSql(expr), out int groupKeySlot))
            {
                shape.GroupedNonAggGroupKeyMap[ci] = groupKeySlot;
                continue;
            }

            shape.GroupedStoredNonAggInfoList.Add((ci, shape.TotalStoredNonAggSlots));
            shape.TotalStoredNonAggSlots++;
        }

        shape.GroupKeyResultColumns = new int[nGroupBy];
        Array.Fill(shape.GroupKeyResultColumns, -1);
        foreach (var (ci, groupKeySlot) in shape.GroupedNonAggGroupKeyMap)
            if ((uint)groupKeySlot < (uint)shape.GroupKeyResultColumns.Length
                && shape.GroupKeyResultColumns[groupKeySlot] < 0)
                shape.GroupKeyResultColumns[groupKeySlot] = ci;

        shape.AllGroupKeysProjected = shape.GroupedNonAggGroupKeyMap.Count <= nGroupBy;
        for (int k = 0; k < shape.GroupKeyResultColumns.Length; k++)
        {
            if (shape.GroupKeyResultColumns[k] >= 0)
                continue;

            shape.AllGroupKeysProjected = false;
            break;
        }
    }

    private static void DetectHiddenHavingAggregates(
        Select sel,
        List<ResultColumn> resultExprs,
        PhysicalAggregateShape shape,
        CompileContext ctx)
    {
        if (sel.Having == null && sel.OrderBy == null)
            return;

        var aggExprKeySet = BuildAggregateExpressionKeySet(resultExprs, shape.AggInfoList);
        var havingAggExprs = new List<Expr>();
        if (sel.OrderBy != null)
        {
            foreach (var item in sel.OrderBy)
                CollectAggCalls(item.Expr, havingAggExprs);
        }
        CollectAggCalls(sel.Having, havingAggExprs);
        foreach (var aggExpr in havingAggExprs)
        {
            if (aggExprKeySet.Contains(StatementSerializer.ExprToSql(aggExpr)))
                continue;

            shape.HasHiddenHavingAggs = true;
            AddHiddenWrappedAggregate(aggExpr, aggExprKeySet, shape, ctx);
        }
    }

    private static void AssignAggregateFilterSlots(
        List<ResultColumn> resultExprs,
        PhysicalAggregateShape shape)
    {
        foreach (var (ci, _, _, _, _) in shape.AggInfoList)
            if (resultExprs[ci].Expression?.Filter != null)
                shape.FilterSlotMap[ci] = shape.TotalFilterSlots++;
    }
}
