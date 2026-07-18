using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal enum LogicalPlanKind
{
    Scan,
    Filter,
    Project,
    Join,
    Sort,
    Limit,
    Aggregate,
    Distinct,
}

internal sealed class LogicalPlanNode
{
    public LogicalPlanKind Kind { get; }
    public List<LogicalPlanNode> Children { get; } = new();
    public List<BoundProjection> Projections { get; } = new();
    public List<BoundExpression> GroupBy { get; } = new();
    public List<BoundExpression> Aggregates { get; } = new();
    public List<BoundOrderBy> OrderBy { get; } = new();
    public List<BoundColumn> OutputColumns { get; } = new();
    public LogicalPlanProperties Properties { get; } = new();
    public BoundTable? Table { get; init; }
    public JoinType JoinType { get; init; }
    public BoundExpression? Predicate { get; init; }
    public BoundExpression? Limit { get; init; }
    public BoundExpression? Offset { get; init; }
    public string Detail { get; init; } = "";

    public LogicalPlanNode(LogicalPlanKind kind)
    {
        Kind = kind;
    }

    public LogicalPlanNode Add(LogicalPlanNode child)
    {
        Children.Add(child);
        return this;
    }
}

internal sealed class LogicalPlan
{
    public required LogicalPlanNode Root { get; init; }
}

internal sealed class LogicalPlanProperties
{
    public List<BoundColumn> OutputSchema { get; } = new();
    public List<BoundColumn> ReferencedColumns { get; } = new();
    public List<LogicalOrdering> RequiredOrdering { get; } = new();
    public List<LogicalOrdering> ProvidedOrdering { get; } = new();
    public List<LogicalUniqueKey> UniqueKeys { get; } = new();
}

internal sealed class LogicalOrdering
{
    public required BoundColumn Column { get; init; }
    public bool Descending { get; init; }
}

internal sealed class LogicalUniqueKey
{
    public List<BoundColumn> Columns { get; } = new();
}

internal static class LogicalPlanBuilder
{
    public static LogicalPlan Build(BoundSelect select)
    {
        BoundQueryValidator.Validate(select);

        LogicalPlanNode input = BuildFrom(select);

        if (select.Where != null)
        {
            input = new LogicalPlanNode(LogicalPlanKind.Filter)
            {
                Predicate = select.Where,
                Detail = "FILTER",
            }.Add(input);
            CopyOutputColumns(input.Children[0], input);
            CopyProperties(input.Children[0], input);
            AddReferencedColumns(input.Properties.ReferencedColumns, select.Where);
        }

        if (select.GroupBy.Count > 0 || select.Aggregates.Count > 0 || select.Having != null)
        {
            var aggregate = new LogicalPlanNode(LogicalPlanKind.Aggregate)
            {
                Predicate = select.Having,
                Detail = select.GroupBy.Count == 0 ? "AGGREGATE global" : $"AGGREGATE {select.GroupBy.Count} group key(s)",
            }.Add(input);
            aggregate.GroupBy.AddRange(select.GroupBy);
            aggregate.Aggregates.AddRange(select.Aggregates);
            CopyOutputColumns(input, aggregate);
            CopyProperties(input, aggregate);
            foreach (var groupBy in select.GroupBy)
                AddReferencedColumns(aggregate.Properties.ReferencedColumns, groupBy);
            foreach (var aggregateCall in select.Aggregates)
                AddReferencedColumns(aggregate.Properties.ReferencedColumns, aggregateCall);
            if (select.Having != null)
                AddReferencedColumns(aggregate.Properties.ReferencedColumns, select.Having);
            input = aggregate;
        }

        if (select.Distinct)
        {
            var distinct = new LogicalPlanNode(LogicalPlanKind.Distinct)
            {
                Detail = "DISTINCT",
            }.Add(input);
            CopyOutputColumns(input, distinct);
            CopyProperties(input, distinct);
            input = distinct;
        }

        if (select.OrderBy.Count > 0)
        {
            var sort = new LogicalPlanNode(LogicalPlanKind.Sort)
            {
                Detail = $"SORT {select.OrderBy.Count} key(s)",
            }.Add(input);
            sort.OrderBy.AddRange(select.OrderBy);
            CopyOutputColumns(input, sort);
            CopyProperties(input, sort);
            foreach (var item in select.OrderBy)
            {
                AddReferencedColumns(sort.Properties.ReferencedColumns, item.Expression);
                AddOrdering(sort.Properties.RequiredOrdering, item);
                AddOrdering(sort.Properties.ProvidedOrdering, item);
            }

            input = sort;
        }

        if (select.Limit != null || select.Offset != null)
        {
            var limit = new LogicalPlanNode(LogicalPlanKind.Limit)
            {
                Limit = select.Limit,
                Offset = select.Offset,
                Detail = "LIMIT/OFFSET",
            }.Add(input);
            CopyOutputColumns(input, limit);
            CopyProperties(input, limit);
            if (select.Limit != null)
                AddReferencedColumns(limit.Properties.ReferencedColumns, select.Limit);
            if (select.Offset != null)
                AddReferencedColumns(limit.Properties.ReferencedColumns, select.Offset);
            input = limit;
        }

        var project = new LogicalPlanNode(LogicalPlanKind.Project)
        {
            Detail = $"PROJECT {select.Projections.Count} column(s)",
        }.Add(input);
        project.Projections.AddRange(select.Projections);
        foreach (var projection in select.Projections)
            CollectOutputColumns(projection.Expression, project.OutputColumns);
        SyncOutputSchema(project);
        AddDistinctColumns(project.Properties.ReferencedColumns, input.Properties.ReferencedColumns);
        foreach (var projection in select.Projections)
            AddReferencedColumns(project.Properties.ReferencedColumns, projection.Expression);
        PropagateUniqueKeysThroughProject(input, project);

        var plan = new LogicalPlan { Root = project };
        LogicalPlanValidator.Validate(plan);
        return plan;
    }

    private static LogicalPlanNode BuildFrom(BoundSelect select)
    {
        LogicalPlanNode input = BuildScan(select.From[0]);
        for (int i = 1; i < select.From.Count; i++)
        {
            var right = BuildScan(select.From[i]);
            var join = new LogicalPlanNode(LogicalPlanKind.Join)
            {
                JoinType = select.From[i].JoinType,
                Predicate = select.From[i].JoinPredicate,
                Detail = $"JOIN {select.From[i].BindingName}",
            };
            join.Add(input).Add(right);
            CopyOutputColumns(input, join);
            CopyOutputColumns(right, join);
            CopyProperties(input, join);
            CopyProperties(right, join);
            if (select.From[i].JoinPredicate != null)
                AddReferencedColumns(join.Properties.ReferencedColumns, select.From[i].JoinPredicate!);
            input = join;
        }

        return input;
    }

    private static LogicalPlanNode BuildScan(BoundTable table)
    {
        var scan = new LogicalPlanNode(LogicalPlanKind.Scan)
        {
            Table = table,
            Detail = $"SCAN {table.BindingName}",
        };

        for (int i = 0; i < table.Table.Columns.Count; i++)
        {
            var column = table.Table.Columns[i];
            scan.OutputColumns.Add(new BoundColumn
            {
                Table = table,
                Column = column,
                ColumnName = column.Name,
                ColumnIndex = i,
                TypeName = column.TypeName,
                Nullable = !column.NotNull && !column.PrimaryKey,
            });
        }

        SyncOutputSchema(scan);
        AddScanUniqueKeys(scan);
        return scan;
    }

    private static void CopyOutputColumns(LogicalPlanNode from, LogicalPlanNode to)
    {
        to.OutputColumns.AddRange(from.OutputColumns);
        SyncOutputSchema(to);
    }

    private static void CopyProperties(LogicalPlanNode from, LogicalPlanNode to)
    {
        AddDistinctColumns(to.Properties.ReferencedColumns, from.Properties.ReferencedColumns);
        foreach (var ordering in from.Properties.RequiredOrdering)
            to.Properties.RequiredOrdering.Add(ordering);
        foreach (var ordering in from.Properties.ProvidedOrdering)
            to.Properties.ProvidedOrdering.Add(ordering);
        foreach (var key in from.Properties.UniqueKeys)
            to.Properties.UniqueKeys.Add(key);
    }

    private static void SyncOutputSchema(LogicalPlanNode node)
    {
        node.Properties.OutputSchema.Clear();
        node.Properties.OutputSchema.AddRange(node.OutputColumns);
    }

    private static void CollectOutputColumns(BoundExpression expression, List<BoundColumn> columns)
    {
        if (expression.Column != null)
            columns.Add(expression.Column);

        foreach (var arg in expression.Args)
            CollectOutputColumns(arg, columns);
    }

    private static void AddReferencedColumns(List<BoundColumn> target, BoundExpression expression)
    {
        var columns = new List<BoundColumn>();
        CollectOutputColumns(expression, columns);
        AddDistinctColumns(target, columns);
    }

    private static void AddDistinctColumns(List<BoundColumn> target, IEnumerable<BoundColumn> columns)
    {
        foreach (var column in columns)
        {
            bool exists = false;
            foreach (var existing in target)
            {
                if (SameColumn(existing, column))
                {
                    exists = true;
                    break;
                }
            }

            if (!exists)
                target.Add(column);
        }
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

    private static void AddScanUniqueKeys(LogicalPlanNode scan)
    {
        var pk = scan.Table?.Table.PkColumnIndex ?? -1;
        if (pk < 0 && scan.Table != null)
        {
            for (int i = 0; i < scan.Table.Table.Columns.Count; i++)
            {
                if (scan.Table.Table.Columns[i].PrimaryKey)
                {
                    pk = i;
                    break;
                }
            }
        }

        if (pk < 0)
            return;

        foreach (var column in scan.OutputColumns)
        {
            if (column.ColumnIndex == pk)
            {
                var key = new LogicalUniqueKey();
                key.Columns.Add(column);
                scan.Properties.UniqueKeys.Add(key);
                return;
            }
        }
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
           string.Equals(left.Table.BindingName, right.Table.BindingName, System.StringComparison.OrdinalIgnoreCase);
}

internal static class LogicalPlanValidator
{
    public static void Validate(LogicalPlan plan)
    {
        if (plan == null)
            throw new SatsaviException("logical plan invariant failure: plan is null");
        ValidateNode(plan.Root, isRoot: true);
    }

    private static void ValidateNode(LogicalPlanNode node, bool isRoot)
    {
        int expectedChildren = node.Kind switch
        {
            LogicalPlanKind.Scan => 0,
            LogicalPlanKind.Filter => 1,
            LogicalPlanKind.Project => 1,
            LogicalPlanKind.Join => 2,
            LogicalPlanKind.Sort => 1,
            LogicalPlanKind.Limit => 1,
            LogicalPlanKind.Aggregate => 1,
            LogicalPlanKind.Distinct => 1,
            _ => -1,
        };

        if (expectedChildren >= 0 && node.Children.Count != expectedChildren)
            throw new SatsaviException(
                $"logical plan invariant failure: {node.Kind} has {node.Children.Count} child(ren), expected {expectedChildren}");

        if (node.Kind == LogicalPlanKind.Scan && node.Table == null)
            throw new SatsaviException("logical plan invariant failure: scan has no table");
        if (node.Kind == LogicalPlanKind.Filter && node.Predicate == null)
            throw new SatsaviException("logical plan invariant failure: filter has no predicate");
        if (node.Kind == LogicalPlanKind.Project && node.Projections.Count == 0)
            throw new SatsaviException("logical plan invariant failure: project has no projections");
        if (node.Kind == LogicalPlanKind.Sort && node.OrderBy.Count == 0)
            throw new SatsaviException("logical plan invariant failure: sort has no order keys");
        if (node.Kind == LogicalPlanKind.Limit && node.Limit == null && node.Offset == null)
            throw new SatsaviException("logical plan invariant failure: limit has neither limit nor offset");
        if (node.Kind == LogicalPlanKind.Aggregate &&
            node.GroupBy.Count == 0 &&
            node.Aggregates.Count == 0 &&
            node.Predicate == null)
        {
            throw new SatsaviException("logical plan invariant failure: aggregate has no group keys or aggregate calls");
        }
        if (isRoot && node.Kind != LogicalPlanKind.Project)
            throw new SatsaviException("logical plan invariant failure: root must be project");

        foreach (var column in node.OutputColumns)
        {
            if (!column.IsHiddenRowid &&
                (column.ColumnIndex < 0 || column.ColumnIndex >= column.Table.Table.Columns.Count))
            {
                throw new SatsaviException("logical plan invariant failure: output column index out of range");
            }
        }

        if (node.Properties.OutputSchema.Count != node.OutputColumns.Count)
            throw new SatsaviException("logical plan invariant failure: output schema does not match output columns");

        foreach (var key in node.Properties.UniqueKeys)
        {
            if (key.Columns.Count == 0)
                throw new SatsaviException("logical plan invariant failure: empty unique key");
            foreach (var keyColumn in key.Columns)
            {
                bool inOutput = false;
                foreach (var outputColumn in node.OutputColumns)
                {
                    if (outputColumn.Table.SourceIndex == keyColumn.Table.SourceIndex &&
                        outputColumn.ColumnIndex == keyColumn.ColumnIndex)
                    {
                        inOutput = true;
                        break;
                    }
                }

                if (!inOutput)
                    throw new SatsaviException("logical plan invariant failure: unique key column is not in output schema");
            }
        }

        foreach (var child in node.Children)
            ValidateNode(child, isRoot: false);
    }
}

internal static class LogicalProjectionPruner
{
    public static LogicalPlan Prune(LogicalPlan plan)
    {
        LogicalPlanValidator.Validate(plan);
        var root = PruneNode(plan.Root, plan.Root.Properties.OutputSchema);
        var pruned = new LogicalPlan { Root = root };
        LogicalPlanValidator.Validate(pruned);
        return pruned;
    }

    private static LogicalPlanNode PruneNode(LogicalPlanNode node, IReadOnlyList<BoundColumn> requiredColumns)
    {
        return node.Kind switch
        {
            LogicalPlanKind.Project => PruneProject(node),
            LogicalPlanKind.Limit => PruneLimit(node, requiredColumns),
            LogicalPlanKind.Sort => PruneSort(node, requiredColumns),
            LogicalPlanKind.Aggregate => PruneAggregate(node, requiredColumns),
            LogicalPlanKind.Distinct => PruneDistinct(node, requiredColumns),
            LogicalPlanKind.Filter => PruneFilter(node, requiredColumns),
            LogicalPlanKind.Join => PruneJoin(node, requiredColumns),
            LogicalPlanKind.Scan => PruneScan(node, requiredColumns),
            _ => throw new SatsaviException($"logical projection pruning failure: unsupported node kind {node.Kind}"),
        };
    }

    private static LogicalPlanNode PruneProject(LogicalPlanNode node)
    {
        var childRequired = new List<BoundColumn>();
        AddDistinctColumns(childRequired, node.Properties.ReferencedColumns);

        var child = PruneNode(node.Children[0], childRequired);
        var project = new LogicalPlanNode(LogicalPlanKind.Project)
        {
            Detail = node.Detail,
        }.Add(child);
        project.Projections.AddRange(node.Projections);
        foreach (var projection in node.Projections)
            CollectColumns(projection.Expression, project.OutputColumns);

        RecomputeProjectProperties(project, child);
        return project;
    }

    private static LogicalPlanNode PruneLimit(LogicalPlanNode node, IReadOnlyList<BoundColumn> requiredColumns)
    {
        var childRequired = new List<BoundColumn>();
        AddDistinctColumns(childRequired, requiredColumns);
        if (node.Limit != null)
            CollectColumns(node.Limit, childRequired);
        if (node.Offset != null)
            CollectColumns(node.Offset, childRequired);

        var child = PruneNode(node.Children[0], childRequired);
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

    private static LogicalPlanNode PruneSort(LogicalPlanNode node, IReadOnlyList<BoundColumn> requiredColumns)
    {
        var childRequired = new List<BoundColumn>();
        AddDistinctColumns(childRequired, requiredColumns);
        foreach (var item in node.OrderBy)
            CollectColumns(item.Expression, childRequired);

        var child = PruneNode(node.Children[0], childRequired);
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

    private static LogicalPlanNode PruneAggregate(LogicalPlanNode node, IReadOnlyList<BoundColumn> requiredColumns)
    {
        var childRequired = new List<BoundColumn>();
        AddDistinctColumns(childRequired, requiredColumns);
        foreach (var groupBy in node.GroupBy)
            CollectColumns(groupBy, childRequired);
        foreach (var aggregate in node.Aggregates)
            CollectColumns(aggregate, childRequired);
        if (node.Predicate != null)
            CollectColumns(node.Predicate, childRequired);

        var child = PruneNode(node.Children[0], childRequired);
        var aggregateNode = new LogicalPlanNode(LogicalPlanKind.Aggregate)
        {
            Predicate = node.Predicate,
            Detail = node.Detail,
        }.Add(child);
        aggregateNode.GroupBy.AddRange(node.GroupBy);
        aggregateNode.Aggregates.AddRange(node.Aggregates);
        aggregateNode.OutputColumns.AddRange(child.OutputColumns);
        RecomputePassthroughProperties(aggregateNode, child);
        foreach (var groupBy in node.GroupBy)
            CollectColumns(groupBy, aggregateNode.Properties.ReferencedColumns);
        foreach (var aggregate in node.Aggregates)
            CollectColumns(aggregate, aggregateNode.Properties.ReferencedColumns);
        if (node.Predicate != null)
            CollectColumns(node.Predicate, aggregateNode.Properties.ReferencedColumns);
        return aggregateNode;
    }

    private static LogicalPlanNode PruneDistinct(LogicalPlanNode node, IReadOnlyList<BoundColumn> requiredColumns)
    {
        var child = PruneNode(node.Children[0], requiredColumns);
        var distinct = new LogicalPlanNode(LogicalPlanKind.Distinct)
        {
            Detail = node.Detail,
        }.Add(child);
        distinct.OutputColumns.AddRange(child.OutputColumns);
        RecomputePassthroughProperties(distinct, child);
        return distinct;
    }

    private static LogicalPlanNode PruneFilter(LogicalPlanNode node, IReadOnlyList<BoundColumn> requiredColumns)
    {
        var childRequired = new List<BoundColumn>();
        AddDistinctColumns(childRequired, requiredColumns);
        if (node.Predicate != null)
            CollectColumns(node.Predicate, childRequired);

        var child = PruneNode(node.Children[0], childRequired);
        var filter = new LogicalPlanNode(LogicalPlanKind.Filter)
        {
            Predicate = node.Predicate,
            Detail = node.Detail,
        }.Add(child);
        filter.OutputColumns.AddRange(child.OutputColumns);

        RecomputePassthroughProperties(filter, child);
        if (node.Predicate != null)
            CollectColumns(node.Predicate, filter.Properties.ReferencedColumns);
        return filter;
    }

    private static LogicalPlanNode PruneJoin(LogicalPlanNode node, IReadOnlyList<BoundColumn> requiredColumns)
    {
        var allRequired = new List<BoundColumn>();
        AddDistinctColumns(allRequired, requiredColumns);
        if (node.Predicate != null)
            CollectColumns(node.Predicate, allRequired);

        var leftRequired = new List<BoundColumn>();
        var rightRequired = new List<BoundColumn>();
        SplitJoinRequiredColumns(node.Children[0], node.Children[1], allRequired, leftRequired, rightRequired);

        var left = PruneNode(node.Children[0], leftRequired);
        var right = PruneNode(node.Children[1], rightRequired);
        var join = new LogicalPlanNode(LogicalPlanKind.Join)
        {
            JoinType = node.JoinType,
            Predicate = node.Predicate,
            Detail = node.Detail,
        }.Add(left).Add(right);
        join.OutputColumns.AddRange(left.OutputColumns);
        join.OutputColumns.AddRange(right.OutputColumns);

        RecomputeJoinProperties(join, left, right);
        if (node.Predicate != null)
            CollectColumns(node.Predicate, join.Properties.ReferencedColumns);
        return join;
    }

    private static LogicalPlanNode PruneScan(LogicalPlanNode node, IReadOnlyList<BoundColumn> requiredColumns)
    {
        if (node.Table == null)
            throw new SatsaviException("logical projection pruning failure: scan has no table");

        var scan = new LogicalPlanNode(LogicalPlanKind.Scan)
        {
            Table = node.Table,
            Detail = node.Detail,
        };

        foreach (var column in node.OutputColumns)
        {
            if (ContainsColumn(requiredColumns, column))
                scan.OutputColumns.Add(column);
        }

        SyncOutputSchema(scan);
        AddScanUniqueKeys(scan);
        return scan;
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

    private static void SplitJoinRequiredColumns(
        LogicalPlanNode left,
        LogicalPlanNode right,
        IReadOnlyList<BoundColumn> required,
        List<BoundColumn> leftRequired,
        List<BoundColumn> rightRequired)
    {
        foreach (var column in required)
        {
            if (ContainsColumn(left.OutputColumns, column))
                AddDistinctColumn(leftRequired, column);
            if (ContainsColumn(right.OutputColumns, column))
                AddDistinctColumn(rightRequired, column);
        }
    }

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

    private static void AddScanUniqueKeys(LogicalPlanNode scan)
    {
        var pk = scan.Table?.Table.PkColumnIndex ?? -1;
        if (pk < 0 && scan.Table != null)
        {
            for (int i = 0; i < scan.Table.Table.Columns.Count; i++)
            {
                if (scan.Table.Table.Columns[i].PrimaryKey)
                {
                    pk = i;
                    break;
                }
            }
        }

        if (pk < 0)
            return;

        foreach (var column in scan.OutputColumns)
        {
            if (column.ColumnIndex == pk)
            {
                var key = new LogicalUniqueKey();
                key.Columns.Add(column);
                scan.Properties.UniqueKeys.Add(key);
                return;
            }
        }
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
           string.Equals(left.Table.BindingName, right.Table.BindingName, System.StringComparison.OrdinalIgnoreCase);
}
