using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class PlanInvariantValidator
{
    public static void Validate(Select select, SelectPlan plan, DatabaseSchema schema)
    {
        if (select == null)
            throw new SatsaviException("planner invariant validation failure: select is null");

        if (plan == null)
            throw new SatsaviException("planner invariant validation failure: select plan is null");

        ValidateJoinOrder(select.From, plan.JoinOrder);
        ValidateJoinStrategies(select.From, plan.JoinStrategies);
        ValidateSingleTableAccessPath(select, schema, plan.SingleTableAccessPath);
        ValidatePhysicalPlan(select, plan.Physical, plan.JoinStrategies);
    }

    private static void ValidateJoinOrder(IReadOnlyList<FromItem> from, JoinOrderPlan? joinOrder)
    {
        int tableCount = from.Count;
        if (tableCount <= 1)
            return;

        if (joinOrder == null)
            throw new SatsaviException("planner invariant validation failure: expected join order plan for multi-table query");

        if (joinOrder.OriginalIndexes.Count != tableCount)
            throw new SatsaviException(
                $"planner invariant validation failure: join order length {joinOrder.OriginalIndexes.Count} != from count {tableCount}");

        var seen = new bool[tableCount];
        for (int i = 0; i < joinOrder.OriginalIndexes.Count; i++)
        {
            int tableIndex = joinOrder.OriginalIndexes[i];
            if (tableIndex < 0 || tableIndex >= tableCount)
                throw new SatsaviException($"planner invariant validation failure: join order index {tableIndex} is out of range");

            if (seen[tableIndex])
                throw new SatsaviException($"planner invariant validation failure: duplicate table index {tableIndex} in join order");

            seen[tableIndex] = true;
        }

        for (int i = 0; i < tableCount; i++)
            if (!seen[i])
                throw new SatsaviException($"planner invariant validation failure: join order missing table index {i}");

        if (!joinOrder.Reordered)
            return;

        if (joinOrder.OriginalIndexes.Count != tableCount)
            return;

        bool identity = true;
        for (int i = 0; i < tableCount; i++)
        {
            if (joinOrder.OriginalIndexes[i] != i)
            {
                identity = false;
                break;
            }
        }

        if (identity)
            throw new SatsaviException("planner invariant validation failure: join planner marked reordered but order is identity");
    }

    private static void ValidateJoinStrategies(IReadOnlyList<FromItem> from, IReadOnlyList<PhysicalPlanKind> joinStrategies)
    {
        int expectedLength = Math.Max(1, from.Count);
        if (joinStrategies == null)
            throw new SatsaviException("planner invariant validation failure: join strategies missing");

        if (joinStrategies.Count != expectedLength)
            throw new SatsaviException(
                $"planner invariant validation failure: join strategy length {joinStrategies.Count} != expected {expectedLength}");

        if (from.Count <= 1)
            return;

        for (int i = 1; i < from.Count; i++)
        {
            var strategy = joinStrategies[i];
            Expr? joinCond = BuildJoinCondition(from[i]);
            bool hasJoinCondition = joinCond != null;

            switch (strategy)
            {
                case PhysicalPlanKind.RowidLookupJoin:
                case PhysicalPlanKind.IndexedJoin:
                case PhysicalPlanKind.HashJoin:
                    if (!hasJoinCondition)
                        throw new SatsaviException(
                            $"planner invariant validation failure: join strategy {strategy} at position {i} requires a join condition");
                    break;
            }

            if ((strategy == PhysicalPlanKind.HashJoin || strategy == PhysicalPlanKind.IndexedJoin)
                && !ContainsJoinPredicate(joinCond))
            {
                throw new SatsaviException(
                    $"planner invariant validation failure: join strategy {strategy} at position {i} requires an equality predicate");
            }
        }
    }

    private static Expr? BuildJoinCondition(FromItem item)
    {
        Expr? result = item.JoinOn;
        if (item.JoinUsing == null)
            return result;

        foreach (var col in item.JoinUsing)
        {
            var lhs = new Expr { Kind = ExprKind.Column, Name = col };
            var rhs = new Expr { Kind = ExprKind.Column, Name = col };
            var eq = new Expr { Kind = ExprKind.Binary, Name = "=", Args = new List<Expr> { lhs, rhs } };
            result = result == null ? eq
                : new Expr { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { result, eq } };
        }

        return result;
    }

    private static bool ContainsJoinPredicate(Expr? expr)
    {
        if (expr == null)
            return false;

        if (expr.Kind == ExprKind.Binary && expr.Name == "=")
            return true;

        if (expr.Kind == ExprKind.Binary && expr.Name == "AND" && expr.Args != null && expr.Args.Count == 2)
            return ContainsJoinPredicate(expr.Args[0]) || ContainsJoinPredicate(expr.Args[1]);

        if (expr.Args == null)
            return false;

        foreach (var arg in expr.Args)
            if (ContainsJoinPredicate(arg))
                return true;

        return false;
    }

    private static void ValidateSingleTableAccessPath(Select select, DatabaseSchema schema, QueryPlan? singleTableAccessPath)
    {
        if (select.From.Count != 1)
            return;

        var item = select.From[0];
        bool isSingleBaseTable = item.TableName != null
                                 && item.SubSelect == null
                                 && item.ValuesList == null
                                 && item.FuncName == null
                                 && schema.FindTable(item.TableName, item.SchemaName ?? "main") != null;

        if (!isSingleBaseTable)
            return;

        if (select.Where == null)
        {
            if (singleTableAccessPath != null)
                throw new SatsaviException("planner invariant validation failure: single-table where is absent but access path was planned");

            return;
        }

        if (singleTableAccessPath == null)
            throw new SatsaviException("planner invariant validation failure: single-table access path missing for single table where query");
    }

    private static void ValidatePhysicalPlan(Select select, PhysicalPlanNode physical, IReadOnlyList<PhysicalPlanKind> joinStrategies)
    {
        ValidatePhysicalNodeKinds(physical);

        if (select.Prior != null || select.CompoundOp != CompoundOp.None)
            return;

        var observedJoinKinds = new List<PhysicalPlanKind>();
        CollectOuterJoinKinds(physical, observedJoinKinds);
        int expectedJoinCount = Math.Max(0, select.From.Count - 1);

        if (observedJoinKinds.Count != expectedJoinCount)
            throw new SatsaviException(
                $"planner invariant validation failure: physical join count {observedJoinKinds.Count} != expected {expectedJoinCount}");

        observedJoinKinds.Reverse();
        for (int i = 0; i < expectedJoinCount; i++)
        {
            var expectedKind = i + 1 < joinStrategies.Count ? joinStrategies[i + 1] : PhysicalPlanKind.NestedLoopJoin;
            if (observedJoinKinds[i] != expectedKind)
                throw new SatsaviException(
                    $"planner invariant validation failure: physical join kind {observedJoinKinds[i]} at step {i} does not match planned strategy {expectedKind}");
        }
    }

    private static void ValidatePhysicalNodeKinds(PhysicalPlanNode node)
    {
        int childCount = node.Children.Count;

        int expectedChildren = node.Kind switch
        {
            PhysicalPlanKind.TableScan or
            PhysicalPlanKind.ValuesScan or
            PhysicalPlanKind.TableValuedFunctionScan or
            PhysicalPlanKind.RowidSeek or
            PhysicalPlanKind.RowidRangeScan or
            PhysicalPlanKind.IndexScan or
            PhysicalPlanKind.IndexSeek or
            PhysicalPlanKind.IndexRangeScan or
            PhysicalPlanKind.IndexMultiPointScan or
            PhysicalPlanKind.IndexLikePrefixRangeScan => 0,
            PhysicalPlanKind.SubqueryScan => 1,
            PhysicalPlanKind.Sort or
            PhysicalPlanKind.Filter or
            PhysicalPlanKind.Project or
            PhysicalPlanKind.Aggregate or
            PhysicalPlanKind.Limit or
            PhysicalPlanKind.Distinct => 1,
            PhysicalPlanKind.NestedLoopJoin or
            PhysicalPlanKind.IndexedJoin or
            PhysicalPlanKind.RowidLookupJoin or
            PhysicalPlanKind.HashJoin => 2,
            _ => -1,
        };

        if (expectedChildren >= 0 && childCount != expectedChildren)
            throw new SatsaviException(
                $"planner invariant failure: physical plan node '{node.Kind}' has {childCount} child(ren), expected {expectedChildren}");

        if (node.Kind == PhysicalPlanKind.Aggregate &&
            node.AggregateStrategy == PhysicalAggregateStrategy.None)
        {
            throw new SatsaviException("planner invariant failure: aggregate physical plan node has no strategy");
        }

        if (node.Kind != PhysicalPlanKind.Aggregate &&
            node.AggregateStrategy != PhysicalAggregateStrategy.None)
        {
            throw new SatsaviException(
                $"planner invariant failure: non-aggregate physical plan node '{node.Kind}' has aggregate strategy {node.AggregateStrategy}");
        }

        foreach (var child in node.Children)
            ValidatePhysicalNodeKinds(child);
    }

    private static void CollectOuterJoinKinds(PhysicalPlanNode node, List<PhysicalPlanKind> kinds)
    {
        switch (node.Kind)
        {
            case PhysicalPlanKind.SubqueryScan:
            case PhysicalPlanKind.TableScan:
            case PhysicalPlanKind.ValuesScan:
            case PhysicalPlanKind.TableValuedFunctionScan:
                return;
            case PhysicalPlanKind.NestedLoopJoin:
            case PhysicalPlanKind.IndexedJoin:
            case PhysicalPlanKind.RowidLookupJoin:
            case PhysicalPlanKind.HashJoin:
                kinds.Add(node.Kind);
                if (node.Children.Count > 0)
                    CollectOuterJoinKinds(node.Children[0], kinds);
                return;
            case PhysicalPlanKind.Sort:
            case PhysicalPlanKind.Filter:
            case PhysicalPlanKind.Project:
            case PhysicalPlanKind.Aggregate:
            case PhysicalPlanKind.Limit:
            case PhysicalPlanKind.Distinct:
                if (node.Children.Count > 0)
                    CollectOuterJoinKinds(node.Children[0], kinds);
                return;
            default:
                if (node.Children.Count == 0)
                    return;

                foreach (var child in node.Children)
                    CollectOuterJoinKinds(child, kinds);
                return;
        }
    }
}
