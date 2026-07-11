using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private const string Marker = "physical-plan compiler";

    private enum AccessKind
    {
        TableScan,
        RowidSeek,
        RowidRangeScan,
        IndexScan,
        IndexSeek,
        IndexRangeScan,
        IndexMultiPointScan,
        IndexLikePrefixRangeScan,
    }

    public static bool TryCompile(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike)
    {
        var planningSelect = ResolveOrderByOutputReferences(select);

        if (!CanCompileSimpleTableProjection(planningSelect))
            return false;

        BoundSelect bound;
        PhysicalPlanNode physical;
        var session = new PhysicalCompileSession(b, schema);
        try
        {
            bound = new Binder(schema).BindSelect(planningSelect);
            physical = LogicalPhysicalPlanBuilder.Build(bound, schema, caseSensitiveLike);
        }
        catch (SatsaviException)
        {
            return false;
        }

        if (AggregatePlanner.TryMatchCountStarAggregate(planningSelect, physical, out var aggregateAccessNode) &&
            TryResolveSingleTable(planningSelect, schema, aggregateAccessNode, out var aggregateTable))
        {
            new AggregateEmitter(session).EmitCountStarAggregate(planningSelect, aggregateTable);
            return true;
        }

        if (AggregatePlanner.TryMatchTableAggregate(planningSelect, physical, out var tableAggregateAccessNode) &&
            TryResolveSingleTable(planningSelect, schema, tableAggregateAccessNode, out var tableAggregateTable) &&
            AggregatePlanner.TryBuildTableAggSpec(planningSelect, tableAggregateTable, out var tableAggSpec))
        {
            new AggregateEmitter(session).EmitTableAggregate(planningSelect, tableAggregateTable, tableAggSpec);
            return true;
        }

        if (AggregatePlanner.TryMatchFilteredAggregate(planningSelect, physical, out var filteredAggregateAccessNode, out var filteredAggregateAccessKind) &&
            TryResolveSingleTable(planningSelect, schema, filteredAggregateAccessNode, out var filteredAggregateTable) &&
            AggregatePlanner.CanCompileProjection(planningSelect, filteredAggregateTable))
        {
            if (filteredAggregateAccessNode.AccessPath is { IndexName: not null } filteredAggregateAccessPath &&
                filteredAggregateAccessKind is (AccessKind.IndexSeek or AccessKind.IndexRangeScan or
                    AccessKind.IndexMultiPointScan or AccessKind.IndexLikePrefixRangeScan) &&
                CoveringIndexPlanner.TryFindAggregateReplacementAccessPath(
                    planningSelect,
                    filteredAggregateTable,
                    filteredAggregateAccessPath,
                    schema,
                    out var coveringAggregateAccessPath))
            {
                filteredAggregateAccessNode = CoveringIndexPlanner.CloneAccessNodeWithAccessPath(
                    filteredAggregateAccessNode,
                    coveringAggregateAccessPath);
            }

            if (AggregatePlanner.IsCountStarSelect(planningSelect) &&
                new AggregateEmitter(session).TryEmitIndexedFilteredCountStarAggregate(
                    planningSelect,
                    filteredAggregateTable,
                    filteredAggregateAccessNode,
                    filteredAggregateAccessKind))
            {
                return true;
            }

            new AggregateEmitter(session).EmitFilteredAggregate(
                planningSelect,
                filteredAggregateTable,
                filteredAggregateAccessNode,
                filteredAggregateAccessKind);
            return true;
        }

        if (!TryMatchSimpleProjectionAccess(physical, out var accessNode, out var accessKind, out var needsSort))
            return false;

        if (!TryResolveSingleTable(planningSelect, schema, accessNode, out var table))
            return false;
        var from = planningSelect.From[0];

        if (!TryBuildProjectionColumns(planningSelect, from, table, out var executionSelect, out var projectedColumns))
            return false;

        if (executionSelect.OrderBy is { Count: > 0 })
        {
            foreach (var item in executionSelect.OrderBy)
            {
                if (!CanCompileSingleTableExpression(item.Expr, from, table))
                    return false;
            }
        }

        var accessPath = accessNode.AccessPath;
        if (accessPath?.IndexName != null &&
            accessKind is (AccessKind.IndexSeek or AccessKind.IndexRangeScan or
                AccessKind.IndexMultiPointScan or AccessKind.IndexLikePrefixRangeScan) &&
            CoveringIndexPlanner.TryFindProjectionReplacementAccessPath(
                executionSelect,
                table,
                projectedColumns,
                accessPath,
                needsSort,
                schema,
                out var coveringAccessPath))
        {
            accessPath = coveringAccessPath;
        }

        bool canUseReverseIndexRangeOrder =
            accessKind == AccessKind.IndexRangeScan &&
            accessPath?.IndexName != null &&
            schema.FindIndex(accessPath.IndexName) is { } reverseRangeIndex &&
            CanUseReverseIndexRangeOrder(executionSelect, table, reverseRangeIndex, accessPath);
        bool canUseReverseIndexEqualityPrefixOrder =
            accessKind == AccessKind.IndexSeek &&
            accessPath?.IndexName != null &&
            schema.FindIndex(accessPath.IndexName) is { } reverseSeekIndex &&
            CanUseReverseIndexEqualityPrefixOrder(executionSelect, reverseSeekIndex, accessPath);
        bool canUseReverseRowidRangeOrder =
            accessKind == AccessKind.RowidRangeScan &&
            accessPath != null &&
            CanUseReverseRowidRangeOrder(executionSelect, table, accessPath);

        switch (accessKind)
        {
            case AccessKind.TableScan:
                new TableAccessEmitter(session).EmitTableProjection(executionSelect, table, projectedColumns, needsSort);
                return true;
            case AccessKind.RowidSeek:
                if (accessPath?.EqualityTerm == null)
                    return false;
                new TableAccessEmitter(session).EmitRowidSeekProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.RowidRangeScan:
                if (accessPath == null)
                    return false;
                new TableAccessEmitter(session).EmitRowidRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.IndexScan:
                if (accessPath?.IndexName == null)
                    return false;
                new IndexAccessEmitter(session).EmitIndexScanProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.IndexSeek:
                if (accessPath == null)
                    return false;
                new IndexAccessEmitter(session).EmitIndexSeekProjection(executionSelect, table, projectedColumns, accessPath, needsSort, canUseReverseIndexEqualityPrefixOrder);
                return true;
            case AccessKind.IndexRangeScan:
                if (accessPath == null)
                    return false;
                new IndexAccessEmitter(session).EmitIndexRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.IndexMultiPointScan:
                if (accessPath == null)
                    return false;
                if (needsSort && CanStreamIndexMultiPointInOrder(executionSelect, table, accessPath, schema))
                    return false;
                new IndexAccessEmitter(session).EmitIndexMultiPointProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.IndexLikePrefixRangeScan:
                if (accessPath == null)
                    return false;
                new IndexAccessEmitter(session).EmitIndexLikePrefixRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            default:
                return false;
        }
    }

    private static bool TryMatchSimpleProjectionAccess(
        PhysicalPlanNode node,
        out PhysicalPlanNode accessNode,
        out AccessKind accessKind,
        out bool needsSort)
    {
        accessNode = null!;
        accessKind = AccessKind.TableScan;
        needsSort = false;
        if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
            return false;

        var child = node.Children[0];
        if (child.Kind == PhysicalPlanKind.Limit)
        {
            if (child.Children.Count != 1)
                return false;

            child = child.Children[0];
        }

        if (child.Kind == PhysicalPlanKind.Sort)
        {
            if (child.Children.Count != 1)
                return false;

            needsSort = true;
            child = child.Children[0];
        }

        if (child.Kind == PhysicalPlanKind.Filter)
        {
            if (child.Children.Count != 1)
                return false;

            child = child.Children[0];
        }

        return TryMatchAccessNode(child, out accessNode, out accessKind);
    }

    private static bool TryMatchAccessNode(
        PhysicalPlanNode child,
        out PhysicalPlanNode accessNode,
        out AccessKind accessKind)
    {
        accessNode = null!;
        accessKind = AccessKind.TableScan;

        if (child.Kind == PhysicalPlanKind.TableScan && child.Table != null)
        {
            accessNode = child;
            accessKind = AccessKind.TableScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.RowidSeek &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.RowidEquality &&
            child.AccessPath.EqualityTerm != null)
        {
            accessNode = child;
            accessKind = AccessKind.RowidSeek;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.RowidRangeScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.RowidRange &&
            (child.AccessPath.LowerBound != null || child.AccessPath.UpperBound != null))
        {
            accessNode = child;
            accessKind = AccessKind.RowidRangeScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.FullScan &&
            child.AccessPath.IndexName != null)
        {
            accessNode = child;
            accessKind = AccessKind.IndexScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexSeek &&
            child.Table != null &&
            child.AccessPath?.Type is QueryPlan.PlanType.IndexEquality or QueryPlan.PlanType.IndexIsNull &&
            child.AccessPath.IndexName != null)
        {
            accessNode = child;
            accessKind = AccessKind.IndexSeek;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexRangeScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.IndexRange &&
            child.AccessPath.IndexName != null &&
            (child.AccessPath.LowerBound != null || child.AccessPath.UpperBound != null))
        {
            accessNode = child;
            accessKind = AccessKind.IndexRangeScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexMultiPointScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.IndexMultiPoint &&
            child.AccessPath.IndexName != null &&
            child.AccessPath.InValues is { Count: > 0 })
        {
            accessNode = child;
            accessKind = AccessKind.IndexMultiPointScan;
            return true;
        }

        if (child.Kind == PhysicalPlanKind.IndexLikePrefixRangeScan &&
            child.Table != null &&
            child.AccessPath?.Type == QueryPlan.PlanType.IndexLikePrefixRange &&
            child.AccessPath.IndexName != null &&
            child.AccessPath.LikePrefixes is { Count: > 0 })
        {
            accessNode = child;
            accessKind = AccessKind.IndexLikePrefixRangeScan;
            return true;
        }

        return false;
    }

    private static bool TryResolveSingleTable(
        Select select,
        DatabaseSchema schema,
        PhysicalPlanNode accessNode,
        out TableInfo table)
    {
        table = null!;
        var from = select.From[0];
        var resolved = schema.FindTable(from.TableName!, from.SchemaName ?? "main");
        if (resolved == null || resolved != accessNode.Table)
            return false;
        if (resolved.RootPage <= 0 || resolved.IsView || resolved.IsFts5 || resolved.IsRTree || resolved.IsFts5Vocab)
            return false;

        table = resolved;
        return true;
    }

    private static bool CanCompileSimpleLimit(Select select)
    {
        if (select.WithTies)
            return false;

        if (select.Limit != null && !IsNonNegativeIntegerLiteral(select.Limit))
            return false;

        if (select.Offset != null && !IsNonNegativeIntegerLiteral(select.Offset))
            return false;

        return select.Offset == null || select.Limit != null;
    }

    private static bool IsNonNegativeIntegerLiteral(Expr expr)
        => expr.Kind == ExprKind.Lit_Int && expr.IntVal >= 0;

    private static void EmitProgramHeader(VdbeBuilder b)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);
    }

}
