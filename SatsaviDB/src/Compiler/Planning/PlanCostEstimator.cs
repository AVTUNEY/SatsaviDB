using System;
using System.Linq;

namespace SatsaviDB.Compiler;

public static class PlanCostEstimator
{
    private const long DefaultTableRows = 10_000;

    public static void Estimate(PhysicalPlanNode root, DatabaseSchema schema)
    {
        EstimateNode(root, schema);
    }

    private static (long Rows, double Cost) EstimateNode(PhysicalPlanNode node, DatabaseSchema schema)
    {
        for (int i = 0; i < node.Children.Count; i++)
            EstimateNode(node.Children[i], schema);

        var estimate = node.Kind switch
        {
            PhysicalPlanKind.TableScan => EstimateTableScan(node),
            PhysicalPlanKind.RowidSeek => (1, 1d),
            PhysicalPlanKind.RowidRangeScan => EstimateRangeScan(node, fraction: 0.25),
            PhysicalPlanKind.IndexScan => EstimateIndexScan(node),
            PhysicalPlanKind.IndexSeek => EstimateIndexSeek(node, schema),
            PhysicalPlanKind.IndexRangeScan => EstimateRangeScan(node, fraction: 0.10),
            PhysicalPlanKind.IndexMultiPointScan => EstimateIndexMultiPoint(node, schema),
            PhysicalPlanKind.IndexLikePrefixRangeScan => EstimateRangeScan(node, fraction: 0.05),
            PhysicalPlanKind.ValuesScan => (Math.Max(1, ExtractFirstNumber(node.Detail)), Math.Max(1, ExtractFirstNumber(node.Detail))),
            PhysicalPlanKind.TableValuedFunctionScan => (100, 100d),
            PhysicalPlanKind.SubqueryScan => EstimatePassthrough(node),
            PhysicalPlanKind.Filter => EstimateFilter(node),
            PhysicalPlanKind.Project => EstimateProject(node),
            PhysicalPlanKind.NestedLoopJoin => EstimateJoin(node, nestedLoop: true),
            PhysicalPlanKind.IndexedJoin => EstimateIndexedJoin(node),
            PhysicalPlanKind.RowidLookupJoin => EstimateRowidLookupJoin(node),
            PhysicalPlanKind.HashJoin => EstimateHashJoin(node),
            PhysicalPlanKind.Sort => EstimateSort(node),
            PhysicalPlanKind.Aggregate => EstimateAggregate(node),
            PhysicalPlanKind.Limit => EstimateLimit(node),
            PhysicalPlanKind.Distinct => EstimateDistinct(node),
            PhysicalPlanKind.Compound => EstimateCompound(node),
            _ => EstimatePassthrough(node)
        };

        node.EstimatedRows = Math.Max(1, estimate.Rows);
        node.EstimatedCost = Math.Max(1, estimate.Cost);
        return (node.EstimatedRows, node.EstimatedCost);
    }

    private static (long Rows, double Cost) EstimateTableScan(PhysicalPlanNode node)
    {
        long rows = EstimateTableRows(node.Table);
        return (rows, rows);
    }

    private static (long Rows, double Cost) EstimateIndexScan(PhysicalPlanNode node)
    {
        long rows = EstimateTableRows(node.Table);
        return (rows, rows * 0.9);
    }

    private static (long Rows, double Cost) EstimateIndexSeek(PhysicalPlanNode node, DatabaseSchema schema)
    {
        var plan = node.AccessPath;
        var index = plan?.IndexName == null ? null : schema.FindIndex(plan.IndexName);
        if (index?.Statistics == null)
            return (Math.Max(1, EstimateTableRows(node.Table) / 100), Math.Log2(Math.Max(2, EstimateTableRows(node.Table))) + 1);

        int prefixColumns = Math.Max(1, plan?.IndexPrefixTerms?.Count ?? 1);
        long rows = index.Statistics.AverageRowsPerPrefix(prefixColumns);
        return (rows, Math.Log2(Math.Max(2, index.Statistics.RowCount)) + rows);
    }

    private static (long Rows, double Cost) EstimateIndexMultiPoint(PhysicalPlanNode node, DatabaseSchema schema)
    {
        var plan = node.AccessPath;
        var index = plan?.IndexName == null ? null : schema.FindIndex(plan.IndexName);
        long points = Math.Max(1, plan?.InValues?.Count ?? 1);
        long rowsPerPoint = index?.Statistics?.AverageRowsPerPrefix(1)
            ?? Math.Max(1, EstimateTableRows(node.Table) / 100);
        long rows = Math.Max(1, points * rowsPerPoint);
        double seekCost = Math.Log2(Math.Max(2, index?.Statistics?.RowCount ?? EstimateTableRows(node.Table)));
        return (rows, points * seekCost + rows);
    }

    private static (long Rows, double Cost) EstimateRangeScan(PhysicalPlanNode node, double fraction)
    {
        long baseRows = EstimateTableRows(node.Table);
        long rows = Math.Max(1, (long)Math.Ceiling(baseRows * fraction));
        return (rows, Math.Log2(Math.Max(2, baseRows)) + rows);
    }

    private static (long Rows, double Cost) EstimatePassthrough(PhysicalPlanNode node)
    {
        if (node.Children.Count == 0)
            return (1, 1d);
        var child = node.Children[0];
        return (child.EstimatedRows, child.EstimatedCost);
    }

    private static (long Rows, double Cost) EstimateFilter(PhysicalPlanNode node)
    {
        if (node.Children.Count == 0)
            return (1, 1d);
        var child = node.Children[0];
        long rows = Math.Max(1, child.EstimatedRows / 2);
        return (rows, child.EstimatedCost + child.EstimatedRows);
    }

    private static (long Rows, double Cost) EstimateProject(PhysicalPlanNode node)
    {
        if (node.Children.Count == 0)
            return (1, 1d);
        var child = node.Children[0];
        return (child.EstimatedRows, child.EstimatedCost + child.EstimatedRows * 0.05);
    }

    private static (long Rows, double Cost) EstimateJoin(PhysicalPlanNode node, bool nestedLoop)
    {
        if (node.Children.Count < 2)
            return EstimatePassthrough(node);
        var left = node.Children[0];
        var right = node.Children[1];
        long rows = EstimateJoinRows(left.EstimatedRows, right.EstimatedRows);
        double cost = nestedLoop
            ? left.EstimatedCost + left.EstimatedRows * right.EstimatedCost
            : left.EstimatedCost + right.EstimatedCost;
        return (rows, cost);
    }

    private static (long Rows, double Cost) EstimateIndexedJoin(PhysicalPlanNode node)
    {
        if (node.Children.Count < 2)
            return EstimatePassthrough(node);
        var left = node.Children[0];
        var right = node.Children[1];
        long rows = EstimateJoinRows(left.EstimatedRows, right.EstimatedRows);
        double seekCost = Math.Log2(Math.Max(2, right.EstimatedRows));
        return (rows, left.EstimatedCost + left.EstimatedRows * seekCost);
    }

    private static (long Rows, double Cost) EstimateRowidLookupJoin(PhysicalPlanNode node)
    {
        if (node.Children.Count < 2)
            return EstimatePassthrough(node);
        var left = node.Children[0];
        var right = node.Children[1];
        long rows = EstimateJoinRows(left.EstimatedRows, right.EstimatedRows);
        return (rows, left.EstimatedCost + left.EstimatedRows);
    }

    private static (long Rows, double Cost) EstimateHashJoin(PhysicalPlanNode node)
    {
        if (node.Children.Count < 2)
            return EstimatePassthrough(node);
        var left = node.Children[0];
        var right = node.Children[1];
        long rows = EstimateJoinRows(left.EstimatedRows, right.EstimatedRows);
        return (rows, left.EstimatedCost + right.EstimatedCost + left.EstimatedRows + right.EstimatedRows);
    }

    private static (long Rows, double Cost) EstimateSort(PhysicalPlanNode node)
    {
        if (node.Children.Count == 0)
            return (1, 1d);
        var child = node.Children[0];
        double n = Math.Max(2, child.EstimatedRows);
        return (child.EstimatedRows, child.EstimatedCost + n * Math.Log2(n));
    }

    private static (long Rows, double Cost) EstimateAggregate(PhysicalPlanNode node)
    {
        if (node.Children.Count == 0)
            return (1, 1d);
        var child = node.Children[0];
        long rows = node.Detail.Contains("global", StringComparison.OrdinalIgnoreCase)
            ? 1
            : Math.Max(1, (long)Math.Sqrt(Math.Max(1, child.EstimatedRows)));
        return (rows, child.EstimatedCost + child.EstimatedRows);
    }

    private static (long Rows, double Cost) EstimateLimit(PhysicalPlanNode node)
    {
        if (node.Children.Count == 0)
            return (1, 1d);
        var child = node.Children[0];
        long rows = Math.Min(child.EstimatedRows, 100);
        return (Math.Max(1, rows), child.EstimatedCost);
    }

    private static (long Rows, double Cost) EstimateDistinct(PhysicalPlanNode node)
    {
        if (node.Children.Count == 0)
            return (1, 1d);
        var child = node.Children[0];
        long rows = Math.Max(1, child.EstimatedRows / 2);
        return (rows, child.EstimatedCost + child.EstimatedRows);
    }

    private static (long Rows, double Cost) EstimateCompound(PhysicalPlanNode node)
    {
        if (node.Children.Count == 0)
            return (1, 1d);
        long rows = node.Children.Sum(c => Math.Max(1, c.EstimatedRows));
        double cost = node.Children.Sum(c => Math.Max(1, c.EstimatedCost));
        return (rows, cost);
    }

    private static long EstimateJoinRows(long leftRows, long rightRows)
        => Math.Max(1, Math.Min(Math.Max(1, leftRows), Math.Max(1, rightRows)));

    private static long EstimateTableRows(TableInfo? table)
    {
        if (table == null)
            return DefaultTableRows;

        var stats = SatsaviDB.GlobalConfig.Instance.Statistics.GetTableStatistics(table.Name);
        if (stats != null && stats.RowCount > 0)
            return stats.RowCount;

        return DefaultTableRows;
    }

    private static long ExtractFirstNumber(string text)
    {
        long value = 0;
        bool seen = false;
        foreach (char ch in text)
        {
            if (ch >= '0' && ch <= '9')
            {
                seen = true;
                value = value * 10 + (ch - '0');
            }
            else if (seen)
            {
                break;
            }
        }

        return seen ? value : 1;
    }
}
