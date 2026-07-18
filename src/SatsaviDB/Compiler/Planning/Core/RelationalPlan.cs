using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal enum RelationalPlanKind
{
    Scan,
    Values,
    TableValuedFunction,
    Subquery,
    Filter,
    Project,
    Join,
    Aggregate,
    Sort,
    Limit,
    Distinct,
    Compound,
}

internal sealed class RelationalPlanNode
{
    public RelationalPlanKind Kind { get; }
    public string Detail { get; }
    public List<RelationalPlanNode> Children { get; } = new();
    public Expr? Predicate { get; init; }
    public TableInfo? Table { get; init; }
    public FromItem? Source { get; init; }
    public Select? Select { get; init; }

    public RelationalPlanNode(RelationalPlanKind kind, string detail)
    {
        Kind = kind;
        Detail = detail;
    }

    public RelationalPlanNode Add(RelationalPlanNode child)
    {
        Children.Add(child);
        return this;
    }
}

internal enum PhysicalPlanKind
{
    TableScan,
    RowidSeek,
    RowidRangeScan,
    IndexScan,
    IndexSeek,
    IndexRangeScan,
    IndexMultiPointScan,
    IndexLikePrefixRangeScan,
    ValuesScan,
    TableValuedFunctionScan,
    SubqueryScan,
    Filter,
    Project,
    NestedLoopJoin,
    IndexedJoin,
    RowidLookupJoin,
    HashJoin,
    Sort,
    Aggregate,
    Limit,
    Distinct,
    Compound,
}

internal enum PhysicalAggregateStrategy
{
    None,
    Scalar,
    Streaming,
    Hash,
}

internal sealed class PhysicalPlanNode
{
    public PhysicalPlanKind Kind { get; }
    public string Detail { get; }
    public List<PhysicalPlanNode> Children { get; } = new();
    public PhysicalPlanProperties Properties { get; } = new();
    public QueryPlan? AccessPath { get; init; }
    public TableInfo? Table { get; init; }
    public Expr? Predicate { get; init; }
    public PhysicalAggregateStrategy AggregateStrategy { get; init; }
    public long EstimatedRows { get; set; } = -1;
    public double EstimatedCost { get; set; } = -1;

    public PhysicalPlanNode(PhysicalPlanKind kind, string detail)
    {
        Kind = kind;
        Detail = detail;
    }

    public PhysicalPlanNode Add(PhysicalPlanNode child)
    {
        Children.Add(child);
        return this;
    }
}

internal sealed class PhysicalPlanProperties
{
    public List<PhysicalOrdering> ProvidedOrdering { get; } = new();
    public List<PhysicalColumnReference> CoveredColumns { get; } = new();
    public List<PhysicalColumnReference> EqualityColumns { get; } = new();
    public bool ReadsFromIndex { get; set; }
}

internal sealed class PhysicalOrdering
{
    public required PhysicalColumnReference Column { get; init; }
    public bool Descending { get; init; }
}

internal readonly record struct PhysicalColumnReference(
    string TableName,
    string ColumnName,
    int ColumnIndex);

internal readonly record struct ExplainPlanRow(int Id, int Parent, string Detail);

internal sealed class JoinOrderPlan
{
    public IReadOnlyList<int> OriginalIndexes { get; }
    public double EstimatedCost { get; }
    public bool Reordered { get; }
    public string Reason { get; }

    public JoinOrderPlan(IReadOnlyList<int> originalIndexes, double estimatedCost, bool reordered, string reason)
    {
        OriginalIndexes = originalIndexes;
        EstimatedCost = estimatedCost;
        Reordered = reordered;
        Reason = reason;
    }
}

internal sealed class SelectPlan
{
    public RelationalPlanNode Logical { get; }
    public PhysicalPlanNode Physical { get; }
    public QueryPlan? SingleTableAccessPath { get; }
    public IReadOnlyList<PhysicalPlanKind> JoinStrategies { get; }
    public JoinOrderPlan? JoinOrder { get; }

    public SelectPlan(
        RelationalPlanNode logical,
        PhysicalPlanNode physical,
        QueryPlan? singleTableAccessPath,
        IReadOnlyList<PhysicalPlanKind> joinStrategies,
        JoinOrderPlan? joinOrder)
    {
        Logical = logical;
        Physical = physical;
        SingleTableAccessPath = singleTableAccessPath;
        JoinStrategies = joinStrategies;
        JoinOrder = joinOrder;
    }
}
