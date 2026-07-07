using System.Collections.Generic;

namespace SatsaviDB.Compiler;

public enum LogicalPlanKind
{
    Scan,
    Filter,
    Project,
    Join,
}

public sealed class LogicalPlanNode
{
    public LogicalPlanKind Kind { get; }
    public List<LogicalPlanNode> Children { get; } = new();
    public List<BoundProjection> Projections { get; } = new();
    public List<BoundColumn> OutputColumns { get; } = new();
    public LogicalPlanProperties Properties { get; } = new();
    public BoundTable? Table { get; init; }
    public JoinType JoinType { get; init; }
    public BoundExpression? Predicate { get; init; }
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

public sealed class LogicalPlan
{
    public required LogicalPlanNode Root { get; init; }
}

public sealed class LogicalPlanProperties
{
    public List<BoundColumn> OutputSchema { get; } = new();
    public List<BoundColumn> ReferencedColumns { get; } = new();
    public List<LogicalOrdering> RequiredOrdering { get; } = new();
    public List<LogicalOrdering> ProvidedOrdering { get; } = new();
    public List<LogicalUniqueKey> UniqueKeys { get; } = new();
}

public sealed class LogicalOrdering
{
    public required BoundColumn Column { get; init; }
    public bool Descending { get; init; }
}

public sealed class LogicalUniqueKey
{
    public List<BoundColumn> Columns { get; } = new();
}

public static class LogicalPlanBuilder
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

public static class LogicalPlanValidator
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
        if (isRoot && node.Kind != LogicalPlanKind.Project)
            throw new SatsaviException("logical plan invariant failure: root must be project");

        foreach (var column in node.OutputColumns)
        {
            if (column.ColumnIndex < 0 || column.ColumnIndex >= column.Table.Table.Columns.Count)
                throw new SatsaviException("logical plan invariant failure: output column index out of range");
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
