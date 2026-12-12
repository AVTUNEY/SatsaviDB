using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Execution;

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

    public static void Compile(
        Select select,
        VdbeBuilder builder,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike)
    {
        if (TryCompile(select, builder, schema, pool, caseSensitiveLike, out _))
            return;

        if (select.Prior != null)
        {
            CompoundSelectCompiler.Compile(select, builder, schema);
            return;
        }

        PhysicalSelectCompiler.EmitSelect(select, builder, schema, pool, caseSensitiveLike);
    }

    internal static void CompileFallback(
        Select select,
        VdbeBuilder builder,
        DatabaseSchema schema,
        StringInterningPool? pool = null,
        bool caseSensitiveLike = false)
    {
        if (select.Prior != null)
        {
            CompoundSelectCompiler.Compile(select, builder, schema);
            return;
        }

        PhysicalSelectCompiler.EmitSelect(select, builder, schema, pool, caseSensitiveLike);
    }

    public static bool TryCompile(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike)
        => TryCompile(select, b, schema, pool, caseSensitiveLike, out _);

    public static bool TryCompile(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike,
        out string? rejectionReason)
    {
        rejectionReason = null;
        SelectNormalizer.ResolveOrdinalsOverStar(select, schema);
        if (HasOrdinalOverStar(select))
        {
            rejectionReason = "ORDER BY ordinal over an unexpanded *";
            return false;
        }

        var planningSelect = ResolveOrderByOutputReferences(select);

        if (TryCompileConstantRowProjection(planningSelect, b, schema))
            return true;

        if (TryCompileConstantDerivedTableProjection(planningSelect, b, schema))
            return true;

        if (TryCompileValuesSourceProjection(planningSelect, b, schema))
            return true;

        if (TryCompileTableValuedFunctionCountStar(planningSelect, b, schema))
            return true;

        if (TryCompileTableValuedFunctionProjection(planningSelect, b, schema))
            return true;

        if (TryCompileSubquerySourceProjection(planningSelect, b, schema))
            return true;

        planningSelect = SelectNormalizer.NormalizeForCompilation(select, schema, caseSensitiveLike);
        planningSelect = ResolveOrderByOutputReferences(planningSelect);

        if (TryCompileCaseBucketCount(planningSelect, b, schema))
            return true;

        if (!CanCompileSimpleTableProjection(planningSelect))
        {
            rejectionReason ??= DescribeUnsupportedSimpleProjectionShape(planningSelect);
            return false;
        }

        BoundSelect bound;
        PhysicalPlanNode physical;
        var session = new PhysicalCompileSession(b, schema);
        try
        {
            SelectPlanningResult planning = SelectPlanningPipeline.Plan(
                planningSelect, schema, caseSensitiveLike);
            bound = planning.BoundSelect;
            physical = planning.PhysicalPlan;
        }
        catch (SatsaviException ex)
        {
            rejectionReason = $"logical/physical planning failed: {ex.Message}";
            return false;
        }

        if (PhysicalSelectCompiler.HasCollatedAggregate(planningSelect, schema))
        {
            rejectionReason = "aggregate over a collated argument requires the general aggregate path";
            return false;
        }

        if (AggregatePlanner.TryMatchGroupedAggregate(planningSelect, physical, out var groupedAggregateAccessNode) &&
            TryResolveSingleTable(planningSelect, schema, groupedAggregateAccessNode, out var groupedAggregateTable) &&
            AggregatePlanner.TryBuildGroupAggSpec(
                planningSelect,
                groupedAggregateTable,
                out var groupAggSpec,
                out var groupOrderByResultColumns))
        {
            new AggregateEmitter(session).EmitGroupedAggregate(
                planningSelect,
                groupedAggregateTable,
                groupAggSpec,
                groupOrderByResultColumns);
            return true;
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
        {
            rejectionReason = $"physical root shape {physical.Kind} is not a simple projection access path";
            return false;
        }

        if (!TryResolveSingleTable(planningSelect, schema, accessNode, out var table))
        {
            rejectionReason = "physical access path does not resolve to one base table";
            return false;
        }
        var from = planningSelect.From[0];

        if (!TryBuildProjectionColumns(planningSelect, from, table, out var executionSelect, out var projectedColumns))
        {
            rejectionReason = HasWindowFunction(planningSelect)
                ? "window SELECT is not supported by physical-plan codegen"
                : HasAggregateFunction(planningSelect)
                    ? "aggregate SELECT shape is not supported by physical-plan codegen"
                    : "projection list cannot be mapped to physical single-table columns";
            return false;
        }

        if (executionSelect.OrderBy is { Count: > 0 })
        {
            foreach (var item in executionSelect.OrderBy)
            {
                if (!CanCompileSingleTableExpression(item.Expr, from, table))
                {
                    rejectionReason = "ORDER BY expression is not supported by physical single-table codegen";
                    return false;
                }
            }
        }

        if (needsSort &&
            executionSelect.Distinct &&
            HasCoveringDistinctOrderIndex(table, projectedColumns, schema))
        {
            rejectionReason = "ordered DISTINCT requires the specialized covering-index emitter";
            return false;
        }

        if (executionSelect.Distinct && executionSelect.Offset != null && !needsSort)
        {
            rejectionReason = "DISTINCT with OFFSET must skip rows after de-duplication";
            return false;
        }

        if (executionSelect.Distinct &&
            accessKind is (AccessKind.IndexMultiPointScan or AccessKind.IndexLikePrefixRangeScan))
        {
            rejectionReason = "DISTINCT over several index ranges requires one de-duplication set";
            return false;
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
                {
                    rejectionReason = "rowid seek access path is missing equality term";
                    return false;
                }
                new TableAccessEmitter(session).EmitRowidSeekProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.RowidRangeScan:
                if (accessPath == null)
                {
                    rejectionReason = "rowid range access path is missing range metadata";
                    return false;
                }
                new TableAccessEmitter(session).EmitRowidRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.IndexScan:
                if (accessPath?.IndexName == null)
                {
                    rejectionReason = "index scan access path is missing index name";
                    return false;
                }
                new IndexAccessEmitter(session).EmitIndexScanProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.IndexSeek:
                if (accessPath == null)
                {
                    rejectionReason = "index seek access path is missing metadata";
                    return false;
                }
                if (TryEmitCoveredIndexProjection(
                    executionSelect,
                    table,
                    projectedColumns,
                    accessPath,
                    needsSort && !canUseReverseIndexEqualityPrefixOrder,
                    session))
                    return true;
                new IndexAccessEmitter(session).EmitIndexSeekProjection(executionSelect, table, projectedColumns, accessPath, needsSort, canUseReverseIndexEqualityPrefixOrder);
                return true;
            case AccessKind.IndexRangeScan:
                if (accessPath == null)
                {
                    rejectionReason = "index range access path is missing metadata";
                    return false;
                }
                if (TryEmitCoveredIndexProjection(executionSelect, table, projectedColumns, accessPath, needsSort, session))
                    return true;
                new IndexAccessEmitter(session).EmitIndexRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.IndexMultiPointScan:
                if (accessPath == null)
                {
                    rejectionReason = "index IN access path is missing metadata";
                    return false;
                }
                if (needsSort && CanStreamIndexMultiPointInOrder(executionSelect, table, accessPath, schema))
                {
                    rejectionReason = "ordered IN index stream requires the specialized multi-point emitter";
                    return false;
                }
                new IndexAccessEmitter(session).EmitIndexMultiPointProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            case AccessKind.IndexLikePrefixRangeScan:
                if (accessPath == null)
                {
                    rejectionReason = "LIKE prefix access path is missing metadata";
                    return false;
                }
                new IndexAccessEmitter(session).EmitIndexLikePrefixRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort);
                return true;
            default:
                rejectionReason = $"unsupported physical access kind {accessKind}";
                return false;
        }
    }

    private static string DescribeUnsupportedSimpleProjectionShape(Select select)
    {
        if (select.Prior != null || select.CompoundOp != CompoundOp.None)
            return "compound SELECT requires CompoundSelectCompiler";
        if (select.Ctes is { Count: > 0 })
            return "CTE SELECT is not supported by physical-plan codegen";
        if (select.Distinct)
            return "DISTINCT SELECT is not supported by physical-plan codegen";
        if (select.GroupBy is { Count: > 0 } || select.Having != null)
            return "GROUP BY/HAVING SELECT is not supported by physical-plan codegen";
        if (select.WindowDefs is { Count: > 0 } || HasWindowFunction(select))
            return "window SELECT is not supported by physical-plan codegen";
        if (select.From.Count == 0)
            return "constant SELECT shape was not accepted by physical-plan codegen";
        if (select.From.Count != 1)
            return "multi-source SELECT is not supported by physical-plan codegen";
        if (select.Columns.Count == 0)
            return "SELECT without result columns is not supported by physical-plan codegen";
        if (!CanCompileSimpleLimit(select))
            return "LIMIT/OFFSET expression is not supported by physical-plan codegen";

        var from = select.From[0];
        if (from.SubSelect != null)
            return "subquery table source is not supported by physical-plan codegen";
        if (from.ValuesList != null)
            return "VALUES table source is not supported by physical-plan codegen";
        if (from.FuncName != null)
            return "table-valued function source is not supported by physical-plan codegen";
        if (from.Join != JoinType.None || from.JoinOn != null || from.JoinUsing != null)
            return "JOIN source is not supported by physical-plan codegen";
        if (from.TableName == null)
            return "anonymous table source is not supported by physical-plan codegen";

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star)
                continue;
            if (column.Expression == null)
                return "computed result column is missing an expression";
            if (HasWindowFunction(column.Expression))
                return "window SELECT is not supported by physical-plan codegen";
            if (column.Expression.Kind == ExprKind.Function &&
                SqlCompilerUtilities.AggNames.Contains(column.Expression.Name ?? ""))
            {
                return "aggregate SELECT shape is not supported by physical-plan codegen";
            }
        }

        return "simple SELECT shape is not supported by physical-plan codegen";
    }

    private static bool HasWindowFunction(Select select)
    {
        foreach (var column in select.Columns)
        {
            if (HasWindowFunction(column.Expression))
                return true;
        }

        if (select.Where != null && HasWindowFunction(select.Where))
            return true;

        if (select.Having != null && HasWindowFunction(select.Having))
            return true;

        if (select.OrderBy != null)
        {
            foreach (var order in select.OrderBy)
            {
                if (HasWindowFunction(order.Expr))
                    return true;
            }
        }

        return false;
    }

    private static bool HasWindowFunction(Expr? expression)
    {
        if (expression == null)
            return false;
        if (expression.Over != null)
            return true;
        if (expression.LeftExpr != null && HasWindowFunction(expression.LeftExpr))
            return true;
        if (expression.Filter != null && HasWindowFunction(expression.Filter))
            return true;
        if (expression.Args != null)
        {
            foreach (var arg in expression.Args)
            {
                if (HasWindowFunction(arg))
                    return true;
            }
        }
        return expression.SubSelect != null && HasWindowFunction(expression.SubSelect);
    }

    private static bool HasAggregateFunction(Select select)
    {
        foreach (var column in select.Columns)
        {
            if (HasAggregateFunction(column.Expression))
                return true;
        }

        if (select.Having != null && HasAggregateFunction(select.Having))
            return true;

        if (select.OrderBy != null)
        {
            foreach (var order in select.OrderBy)
            {
                if (HasAggregateFunction(order.Expr))
                    return true;
            }
        }

        return false;
    }

    private static bool HasAggregateFunction(Expr? expression)
    {
        if (expression == null)
            return false;
        if (expression.Kind == ExprKind.Function &&
            SqlCompilerUtilities.AggNames.Contains(expression.Name ?? ""))
        {
            return true;
        }
        if (expression.LeftExpr != null && HasAggregateFunction(expression.LeftExpr))
            return true;
        if (expression.Filter != null && HasAggregateFunction(expression.Filter))
            return true;
        if (expression.Args != null)
        {
            foreach (var arg in expression.Args)
            {
                if (HasAggregateFunction(arg))
                    return true;
            }
        }
        return expression.SubSelect != null && HasAggregateFunction(expression.SubSelect);
    }

}
