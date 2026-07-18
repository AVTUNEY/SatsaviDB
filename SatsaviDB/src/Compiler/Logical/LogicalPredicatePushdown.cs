using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class LogicalPredicatePushdown
{
    public static LogicalPlan PushDown(LogicalPlan plan)
    {
        LogicalPlanValidator.Validate(plan);
        var root = PushNode(plan.Root);
        var pushed = new LogicalPlan { Root = root };
        LogicalPlanValidator.Validate(pushed);
        return pushed;
    }

    private static LogicalPlanNode PushNode(LogicalPlanNode node)
    {
        return node.Kind switch
        {
            LogicalPlanKind.Project => PushProject(node),
            LogicalPlanKind.Limit => PushLimit(node),
            LogicalPlanKind.Sort => PushSort(node),
            LogicalPlanKind.Aggregate => PushAggregate(node),
            LogicalPlanKind.Distinct => PushDistinct(node),
            LogicalPlanKind.Filter => PushFilter(node),
            LogicalPlanKind.Join => PushJoin(node),
            LogicalPlanKind.Scan => CopyScan(node),
            _ => throw new SatsaviException($"logical predicate pushdown failure: unsupported node kind {node.Kind}"),
        };
    }

    private static LogicalPlanNode PushProject(LogicalPlanNode node)
    {
        var child = PushNode(node.Children[0]);
        var project = new LogicalPlanNode(LogicalPlanKind.Project)
        {
            Detail = node.Detail,
        }.Add(child);
        project.Projections.AddRange(node.Projections);
        project.OutputColumns.AddRange(node.OutputColumns);
        RecomputeProjectProperties(project, child);
        return project;
    }

    private static LogicalPlanNode PushLimit(LogicalPlanNode node)
    {
        var child = PushNode(node.Children[0]);
        var limit = new LogicalPlanNode(LogicalPlanKind.Limit)
        {
            Limit = node.Limit,
            Offset = node.Offset,
            Detail = node.Detail,
        }.Add(child);
        limit.OutputColumns.AddRange(child.OutputColumns);
        RecomputePassthroughProperties(limit, child);
        if (node.Limit != null)
            CollectColumns(node.Limit, limit.Properties.ReferencedColumns);
        if (node.Offset != null)
            CollectColumns(node.Offset, limit.Properties.ReferencedColumns);
        return limit;
    }

    private static LogicalPlanNode PushSort(LogicalPlanNode node)
    {
        var child = PushNode(node.Children[0]);
        var sort = new LogicalPlanNode(LogicalPlanKind.Sort)
        {
            Detail = node.Detail,
        }.Add(child);
        sort.OrderBy.AddRange(node.OrderBy);
        sort.OutputColumns.AddRange(child.OutputColumns);
        RecomputePassthroughProperties(sort, child);
        foreach (var item in node.OrderBy)
        {
            CollectColumns(item.Expression, sort.Properties.ReferencedColumns);
            AddOrdering(sort.Properties.RequiredOrdering, item);
            AddOrdering(sort.Properties.ProvidedOrdering, item);
        }
        return sort;
    }

    private static LogicalPlanNode PushAggregate(LogicalPlanNode node)
    {
        var child = PushNode(node.Children[0]);
        var aggregate = new LogicalPlanNode(LogicalPlanKind.Aggregate)
        {
            Predicate = node.Predicate,
            Detail = node.Detail,
        }.Add(child);
        aggregate.GroupBy.AddRange(node.GroupBy);
        aggregate.Aggregates.AddRange(node.Aggregates);
        aggregate.OutputColumns.AddRange(child.OutputColumns);
        RecomputePassthroughProperties(aggregate, child);
        foreach (var groupBy in node.GroupBy)
            CollectColumns(groupBy, aggregate.Properties.ReferencedColumns);
        foreach (var aggregateCall in node.Aggregates)
            CollectColumns(aggregateCall, aggregate.Properties.ReferencedColumns);
        if (node.Predicate != null)
            CollectColumns(node.Predicate, aggregate.Properties.ReferencedColumns);
        return aggregate;
    }

    private static LogicalPlanNode PushDistinct(LogicalPlanNode node)
    {
        var child = PushNode(node.Children[0]);
        var distinct = new LogicalPlanNode(LogicalPlanKind.Distinct)
        {
            Detail = node.Detail,
        }.Add(child);
        distinct.OutputColumns.AddRange(child.OutputColumns);
        RecomputePassthroughProperties(distinct, child);
        return distinct;
    }

    private static LogicalPlanNode PushFilter(LogicalPlanNode node)
    {
        var child = PushNode(node.Children[0]);
        var predicates = new List<BoundExpression>();
        if (node.Predicate != null)
            CollectAndConjuncts(node.Predicate, predicates);
        return PushPredicatesInto(child, predicates);
    }

    private static LogicalPlanNode PushJoin(LogicalPlanNode node)
    {
        var left = PushNode(node.Children[0]);
        var right = PushNode(node.Children[1]);
        return BuildJoin(node, left, right);
    }

    private static LogicalPlanNode PushPredicatesInto(LogicalPlanNode input, List<BoundExpression> predicates)
    {
        if (predicates.Count == 0)
            return input;

        if (input.Kind == LogicalPlanKind.Join && IsInnerJoin(input.JoinType))
        {
            var leftPredicates = new List<BoundExpression>();
            var rightPredicates = new List<BoundExpression>();
            var remaining = new List<BoundExpression>();

            foreach (var predicate in predicates)
            {
                if (ReferencesOnly(predicate, input.Children[0]) && ReferencesAnyColumn(predicate))
                    leftPredicates.Add(predicate);
                else if (ReferencesOnly(predicate, input.Children[1]) && ReferencesAnyColumn(predicate))
                    rightPredicates.Add(predicate);
                else
                    remaining.Add(predicate);
            }

            var left = PushPredicatesInto(input.Children[0], leftPredicates);
            var right = PushPredicatesInto(input.Children[1], rightPredicates);
            var join = BuildJoin(input, left, right);
            return remaining.Count == 0 ? join : BuildFilter(join, CombineAndConjuncts(remaining)!);
        }

        return BuildFilter(input, CombineAndConjuncts(predicates)!);
    }

    private static LogicalPlanNode CopyScan(LogicalPlanNode node)
    {
        var scan = new LogicalPlanNode(LogicalPlanKind.Scan)
        {
            Table = node.Table,
            Detail = node.Detail,
        };
        scan.OutputColumns.AddRange(node.OutputColumns);
        SyncOutputSchema(scan);
        foreach (var key in node.Properties.UniqueKeys)
            scan.Properties.UniqueKeys.Add(key);
        foreach (var ordering in node.Properties.RequiredOrdering)
            scan.Properties.RequiredOrdering.Add(ordering);
        foreach (var ordering in node.Properties.ProvidedOrdering)
            scan.Properties.ProvidedOrdering.Add(ordering);
        return scan;
    }

    private static LogicalPlanNode BuildFilter(LogicalPlanNode child, BoundExpression predicate)
    {
        var filter = new LogicalPlanNode(LogicalPlanKind.Filter)
        {
            Predicate = predicate,
            Detail = "FILTER",
        }.Add(child);
        filter.OutputColumns.AddRange(child.OutputColumns);
        RecomputePassthroughProperties(filter, child);
        CollectColumns(predicate, filter.Properties.ReferencedColumns);
        return filter;
    }

    private static LogicalPlanNode BuildJoin(LogicalPlanNode template, LogicalPlanNode left, LogicalPlanNode right)
    {
        var join = new LogicalPlanNode(LogicalPlanKind.Join)
        {
            JoinType = template.JoinType,
            Predicate = template.Predicate,
            Detail = template.Detail,
        }.Add(left).Add(right);
        join.OutputColumns.AddRange(left.OutputColumns);
        join.OutputColumns.AddRange(right.OutputColumns);
        RecomputeJoinProperties(join, left, right);
        if (template.Predicate != null)
            CollectColumns(template.Predicate, join.Properties.ReferencedColumns);
        return join;
    }

    private static void RecomputeProjectProperties(LogicalPlanNode project, LogicalPlanNode child)
    {
        SyncOutputSchema(project);
        AddDistinctColumns(project.Properties.ReferencedColumns, child.Properties.ReferencedColumns);
        foreach (var projection in project.Projections)
            CollectColumns(projection.Expression, project.Properties.ReferencedColumns);
        PropagateUniqueKeysThroughProject(child, project);
    }

    private static void RecomputePassthroughProperties(LogicalPlanNode node, LogicalPlanNode child)
    {
        SyncOutputSchema(node);
        AddDistinctColumns(node.Properties.ReferencedColumns, child.Properties.ReferencedColumns);
        foreach (var key in child.Properties.UniqueKeys)
            node.Properties.UniqueKeys.Add(key);
        foreach (var ordering in child.Properties.RequiredOrdering)
            node.Properties.RequiredOrdering.Add(ordering);
        foreach (var ordering in child.Properties.ProvidedOrdering)
            node.Properties.ProvidedOrdering.Add(ordering);
    }

    private static void RecomputeJoinProperties(LogicalPlanNode join, LogicalPlanNode left, LogicalPlanNode right)
    {
        SyncOutputSchema(join);
        AddDistinctColumns(join.Properties.ReferencedColumns, left.Properties.ReferencedColumns);
        AddDistinctColumns(join.Properties.ReferencedColumns, right.Properties.ReferencedColumns);
        foreach (var key in left.Properties.UniqueKeys)
            join.Properties.UniqueKeys.Add(key);
        foreach (var key in right.Properties.UniqueKeys)
            join.Properties.UniqueKeys.Add(key);
    }

    private static void CollectAndConjuncts(BoundExpression expression, List<BoundExpression> predicates)
    {
        if (expression.Kind == BoundExpressionKind.Binary &&
            string.Equals(expression.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expression.Args.Count == 2)
        {
            CollectAndConjuncts(expression.Args[0], predicates);
            CollectAndConjuncts(expression.Args[1], predicates);
            return;
        }

        predicates.Add(expression);
    }

    private static BoundExpression? CombineAndConjuncts(IReadOnlyList<BoundExpression> predicates)
    {
        if (predicates.Count == 0)
            return null;

        var result = predicates[0];
        for (int i = 1; i < predicates.Count; i++)
        {
            var left = result;
            var right = predicates[i];
            result = new BoundExpression
            {
                Kind = BoundExpressionKind.Binary,
                SourceKind = ExprKind.Binary,
                Name = "AND",
                Source = new Expr
                {
                    Kind = ExprKind.Binary,
                    Name = "AND",
                    Args = new List<Expr> { left.Source, right.Source },
                },
            };
            result.Args.Add(left);
            result.Args.Add(right);
        }

        return result;
    }

    private static bool ReferencesOnly(BoundExpression expression, LogicalPlanNode node)
    {
        var columns = new List<BoundColumn>();
        CollectColumns(expression, columns);
        if (columns.Count == 0)
            return false;

        foreach (var column in columns)
        {
            if (!ContainsColumn(node.OutputColumns, column))
                return false;
        }

        return true;
    }

    private static bool ReferencesAnyColumn(BoundExpression expression)
    {
        var columns = new List<BoundColumn>();
        CollectColumns(expression, columns);
        return columns.Count > 0;
    }

    private static bool IsInnerJoin(JoinType joinType)
        => joinType == JoinType.None ||
           joinType == JoinType.Inner ||
           joinType == JoinType.Cross;

    private static void SyncOutputSchema(LogicalPlanNode node)
    {
        node.Properties.OutputSchema.Clear();
        node.Properties.OutputSchema.AddRange(node.OutputColumns);
    }

    private static void CollectColumns(BoundExpression expression, List<BoundColumn> columns)
    {
        if (expression.Column != null)
            AddDistinctColumn(columns, expression.Column);
        foreach (var arg in expression.Args)
            CollectColumns(arg, columns);
    }

    private static void AddDistinctColumns(List<BoundColumn> target, IEnumerable<BoundColumn> columns)
    {
        foreach (var column in columns)
            AddDistinctColumn(target, column);
    }

    private static void AddDistinctColumn(List<BoundColumn> target, BoundColumn column)
    {
        if (!ContainsColumn(target, column))
            target.Add(column);
    }

    private static void AddOrdering(List<LogicalOrdering> target, BoundOrderBy item)
    {
        if (item.Expression.Column == null)
            return;

        target.Add(new LogicalOrdering
        {
            Column = item.Expression.Column,
            Descending = item.Descending,
        });
    }

    private static bool ContainsColumn(IEnumerable<BoundColumn> columns, BoundColumn column)
    {
        foreach (var existing in columns)
            if (SameColumn(existing, column))
                return true;
        return false;
    }

    private static void PropagateUniqueKeysThroughProject(LogicalPlanNode input, LogicalPlanNode project)
    {
        foreach (var inputKey in input.Properties.UniqueKeys)
        {
            var projectedKey = new LogicalUniqueKey();
            foreach (var keyColumn in inputKey.Columns)
            {
                BoundColumn? projectedColumn = null;
                foreach (var outputColumn in project.OutputColumns)
                {
                    if (SameColumn(outputColumn, keyColumn))
                    {
                        projectedColumn = outputColumn;
                        break;
                    }
                }

                if (projectedColumn == null)
                {
                    projectedKey.Columns.Clear();
                    break;
                }

                projectedKey.Columns.Add(projectedColumn);
            }

            if (projectedKey.Columns.Count > 0)
                project.Properties.UniqueKeys.Add(projectedKey);
        }
    }

    private static bool SameColumn(BoundColumn left, BoundColumn right)
        => left.Table.SourceIndex == right.Table.SourceIndex &&
           left.ColumnIndex == right.ColumnIndex &&
           string.Equals(left.Table.BindingName, right.Table.BindingName, StringComparison.OrdinalIgnoreCase);
}
