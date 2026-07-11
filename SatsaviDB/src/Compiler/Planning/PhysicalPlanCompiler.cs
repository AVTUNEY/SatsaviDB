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

        if (TryCompileConstantRowProjection(planningSelect, b, schema))
            return true;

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

        bool canUseReverseIndexEqualityPrefixOrder =
            accessKind == AccessKind.IndexSeek &&
            accessPath?.IndexName != null &&
            schema.FindIndex(accessPath.IndexName) is { } reverseSeekIndex &&
            CanUseReverseIndexEqualityPrefixOrder(executionSelect, reverseSeekIndex, accessPath);

        if (accessKind == AccessKind.TableScan &&
            !needsSort &&
            TryEmitIsNullRowidScanProjection(executionSelect, table, projectedColumns, session))
        {
            return true;
        }

        if (accessKind == AccessKind.TableScan &&
            !needsSort &&
            TryEmitIndexedOrRowidProjection(executionSelect, table, projectedColumns, session))
        {
            return true;
        }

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
                if (TryEmitCoveredIndexProjection(executionSelect, table, projectedColumns, accessPath, needsSort, session))
                    return true;
                new IndexAccessEmitter(session).EmitIndexSeekProjection(executionSelect, table, projectedColumns, accessPath, needsSort, canUseReverseIndexEqualityPrefixOrder);
                return true;
            case AccessKind.IndexRangeScan:
                if (accessPath == null)
                    return false;
                if (TryEmitCoveredIndexProjection(executionSelect, table, projectedColumns, accessPath, needsSort, session))
                    return true;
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

}
