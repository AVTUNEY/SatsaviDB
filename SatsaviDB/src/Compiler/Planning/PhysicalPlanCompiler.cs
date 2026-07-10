using System;
using System.Collections.Generic;
using SatsaviDB.Functions;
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
        try
        {
            bound = new Binder(schema).BindSelect(planningSelect);
            physical = LogicalPhysicalPlanBuilder.Build(bound, schema, caseSensitiveLike);
        }
        catch (SatsaviException)
        {
            return false;
        }

        if (TryMatchSimpleCountStarAggregate(planningSelect, physical, out var aggregateAccessNode) &&
            TryResolveSingleTable(planningSelect, schema, aggregateAccessNode, out var aggregateTable))
        {
            EmitSimpleCountStarAggregate(planningSelect, aggregateTable, b, schema);
            return true;
        }

        if (TryMatchSimpleTableAggregate(planningSelect, physical, out var tableAggregateAccessNode) &&
            TryResolveSingleTable(planningSelect, schema, tableAggregateAccessNode, out var tableAggregateTable) &&
            TryBuildTableAggSpec(planningSelect, tableAggregateTable, out var tableAggSpec))
        {
            EmitSimpleTableAggregate(planningSelect, tableAggregateTable, tableAggSpec, b);
            return true;
        }

        if (TryMatchSimpleFilteredAggregate(planningSelect, physical, out var filteredAggregateAccessNode, out var filteredAggregateAccessKind) &&
            TryResolveSingleTable(planningSelect, schema, filteredAggregateAccessNode, out var filteredAggregateTable) &&
            CanCompileAggregateProjection(planningSelect, filteredAggregateTable))
        {
            if (filteredAggregateAccessNode.AccessPath is { IndexName: not null } filteredAggregateAccessPath &&
                filteredAggregateAccessKind is (AccessKind.IndexSeek or AccessKind.IndexRangeScan or
                    AccessKind.IndexMultiPointScan or AccessKind.IndexLikePrefixRangeScan) &&
                TryFindCoveringAggregateReplacementAccessPath(
                    planningSelect,
                    filteredAggregateTable,
                    filteredAggregateAccessPath,
                    schema,
                    out var coveringAggregateAccessPath))
            {
                filteredAggregateAccessNode = CloneAccessNodeWithAccessPath(
                    filteredAggregateAccessNode,
                    coveringAggregateAccessPath);
            }

            if (IsCountStarSelect(planningSelect) &&
                TryEmitIndexedFilteredCountStarAggregate(
                    planningSelect,
                    filteredAggregateTable,
                    filteredAggregateAccessNode,
                    filteredAggregateAccessKind,
                    b,
                    schema))
            {
                return true;
            }

            EmitSimpleFilteredAggregate(planningSelect, filteredAggregateTable, filteredAggregateAccessNode, filteredAggregateAccessKind, b, schema);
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
            TryFindCoveringReplacementAccessPath(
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
                EmitSimpleTableProjection(executionSelect, table, projectedColumns, needsSort, b, schema);
                return true;
            case AccessKind.RowidSeek:
                if (accessPath?.EqualityTerm == null)
                    return false;
                EmitSimpleRowidSeekProjection(executionSelect, table, projectedColumns, accessPath, needsSort, b, schema);
                return true;
            case AccessKind.RowidRangeScan:
                if (accessPath == null)
                    return false;
                EmitSimpleRowidRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort, b, schema);
                return true;
            case AccessKind.IndexScan:
                if (accessPath?.IndexName == null)
                    return false;
                EmitSimpleIndexScanProjection(executionSelect, table, projectedColumns, accessPath, needsSort, b, schema);
                return true;
            case AccessKind.IndexSeek:
                if (accessPath == null)
                    return false;
                EmitSimpleIndexSeekProjection(executionSelect, table, projectedColumns, accessPath, needsSort, canUseReverseIndexEqualityPrefixOrder, b, schema);
                return true;
            case AccessKind.IndexRangeScan:
                if (accessPath == null)
                    return false;
                EmitSimpleIndexRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort, b, schema);
                return true;
            case AccessKind.IndexMultiPointScan:
                if (accessPath == null)
                    return false;
                if (needsSort && CanStreamIndexMultiPointInOrder(executionSelect, table, accessPath, schema))
                    return false;
                EmitSimpleIndexMultiPointProjection(executionSelect, table, projectedColumns, accessPath, needsSort, b, schema);
                return true;
            case AccessKind.IndexLikePrefixRangeScan:
                if (accessPath == null)
                    return false;
                EmitSimpleIndexLikePrefixRangeProjection(executionSelect, table, projectedColumns, accessPath, needsSort, b, schema);
                return true;
            default:
                return false;
        }
    }

    private static bool CanCompileSimpleTableProjection(Select select)
    {
        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Ctes is { Count: > 0 } ||
            select.Distinct ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.WindowDefs is { Count: > 0 })
        {
            return false;
        }

        if (select.From.Count != 1 || select.Columns.Count == 0)
            return false;
        if (!CanCompileSimpleLimit(select))
            return false;

        var from = select.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            from.Join != JoinType.None ||
            from.JoinOn != null ||
            from.JoinUsing != null)
        {
            return false;
        }

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star)
                continue;
            if (column.Expression == null)
                return false;
        }

        return true;
    }

    private static Select ResolveOrderByOutputReferences(Select select)
    {
        if (select.OrderBy == null || select.OrderBy.Count == 0)
            return select;

        List<OrderByItem>? rewrittenOrderBy = null;

        for (int i = 0; i < select.OrderBy.Count; i++)
        {
            var item = select.OrderBy[i];
            var expression = ResolveOrderByOutputReference(item.Expr, select.Columns);
            if (!ReferenceEquals(expression, item.Expr))
            {
                rewrittenOrderBy ??= CopyOrderByPrefix(select.OrderBy, i);
                rewrittenOrderBy.Add(CopyOrderByItem(item, expression));
            }
            else if (rewrittenOrderBy != null)
            {
                rewrittenOrderBy.Add(CopyOrderByItem(item, item.Expr));
            }
        }

        return rewrittenOrderBy == null ? select : CopySelectWithOrderBy(select, rewrittenOrderBy);
    }

    private static Expr ResolveOrderByOutputReference(Expr expression, IReadOnlyList<ResultColumn> columns)
    {
        if (expression.Kind == ExprKind.Lit_Int)
        {
            long ordinal = expression.IntVal;
            if (ordinal >= 1 && ordinal <= columns.Count && columns[(int)ordinal - 1].Expression != null)
                return columns[(int)ordinal - 1].Expression!;
            return expression;
        }

        if (expression.Kind != ExprKind.Column || expression.TableName != null || string.IsNullOrEmpty(expression.Name))
            return expression;

        foreach (var column in columns)
        {
            if (column.Alias != null &&
                string.Equals(column.Alias, expression.Name, StringComparison.OrdinalIgnoreCase) &&
                column.Expression != null)
            {
                return column.Expression;
            }
        }

        return expression;
    }

    private static List<OrderByItem> CopyOrderByPrefix(IReadOnlyList<OrderByItem> orderBy, int count)
    {
        var copy = new List<OrderByItem>(orderBy.Count);
        for (int i = 0; i < count; i++)
            copy.Add(CopyOrderByItem(orderBy[i], orderBy[i].Expr));
        return copy;
    }

    private static OrderByItem CopyOrderByItem(OrderByItem item, Expr expression)
        => new()
        {
            Expr = expression,
            Desc = item.Desc,
            NullsLast = item.NullsLast,
        };

    private static bool CanCompileSingleTableExpression(Expr? expression, FromItem from, TableInfo table)
    {
        if (expression == null)
            return true;

        if (expression.Kind is ExprKind.Subquery or ExprKind.In_Select or ExprKind.Exists)
            return false;

        if (expression.Kind == ExprKind.Function &&
            (expression.Over != null || expression.Filter != null || SqlCompilerUtilities.AggNames.Contains(expression.Name ?? "")))
        {
            return false;
        }

        if (expression.Kind == ExprKind.Column)
        {
            if (expression.Name == null || table.FindColumn(expression.Name) == null)
                return false;

            if (expression.TableName != null &&
                !string.Equals(expression.TableName, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(expression.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!CanCompileSingleTableExpression(expression.LeftExpr, from, table))
            return false;
        if (!CanCompileSingleTableExpression(expression.Filter, from, table))
            return false;

        if (expression.Args != null)
            foreach (var arg in expression.Args)
                if (!CanCompileSingleTableExpression(arg, from, table))
                    return false;

        return true;
    }

    private static bool TryBuildProjectionColumns(
        Select select,
        FromItem from,
        TableInfo table,
        out Select executionSelect,
        out List<ColumnInfo> projectedColumns)
    {
        executionSelect = select;
        projectedColumns = new List<ColumnInfo>(select.Columns.Count);
        var expandedColumns = new List<ResultColumn>();
        bool expandedStar = false;

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.Expression?.Kind == ExprKind.Star || column.TableStar != null)
            {
                expandedStar = true;
                var tableStar = column.TableStar ?? column.Expression?.TableName;
                if (!string.IsNullOrEmpty(tableStar) &&
                    !string.Equals(tableStar, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(tableStar, table.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                foreach (var expandedColumn in table.Columns)
                {
                    expandedColumns.Add(new ResultColumn
                    {
                        Expression = new Expr
                        {
                            Kind = ExprKind.Column,
                            TableName = from.Alias ?? from.TableName,
                            Name = expandedColumn.Name,
                        },
                        Alias = expandedColumn.Name,
                    });
                    projectedColumns.Add(expandedColumn);
                }
                continue;
            }

            if (column.Expression?.Kind != ExprKind.Column || column.Expression.Name == null)
            {
                if (column.Expression == null ||
                    !CanCompileSingleTableExpression(column.Expression, from, table))
                {
                    return false;
                }

                expandedColumns.Add(column);
                projectedColumns.Add(new ColumnInfo
                {
                    Name = column.Alias ?? StatementSerializer.ExprToSql(column.Expression),
                    Index = -1,
                    DefaultExpr = column.Expression,
                });
                continue;
            }

            if (column.Expression.TableName != null &&
                !string.Equals(column.Expression.TableName, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(column.Expression.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var tableColumn = table.FindColumn(column.Expression.Name);
            if (tableColumn == null)
            {
                return false;
            }

            expandedColumns.Add(column);
            projectedColumns.Add(tableColumn);
        }

        if (expandedStar)
            executionSelect = CopySelectWithColumns(select, expandedColumns);
        return true;
    }

    private static Select CopySelectWithColumns(Select select, List<ResultColumn> columns)
        => new()
        {
            OriginalSql = select.OriginalSql,
            Distinct = select.Distinct,
            All = select.All,
            Columns = columns,
            From = select.From,
            Where = select.Where,
            GroupBy = select.GroupBy,
            Having = select.Having,
            OrderBy = select.OrderBy,
            Limit = select.Limit,
            Offset = select.Offset,
            WithTies = select.WithTies,
            CompoundOp = select.CompoundOp,
            Prior = select.Prior,
            Ctes = select.Ctes,
            WindowDefs = select.WindowDefs,
        };

    private static Select CopySelectWithOrderBy(Select select, List<OrderByItem> orderBy)
        => new()
        {
            OriginalSql = select.OriginalSql,
            Distinct = select.Distinct,
            All = select.All,
            Columns = select.Columns,
            From = select.From,
            Where = select.Where,
            GroupBy = select.GroupBy,
            Having = select.Having,
            OrderBy = orderBy,
            Limit = select.Limit,
            Offset = select.Offset,
            WithTies = select.WithTies,
            CompoundOp = select.CompoundOp,
            Prior = select.Prior,
            Ctes = select.Ctes,
            WindowDefs = select.WindowDefs,
        };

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

    private static bool TryMatchSimpleCountStarAggregate(
        Select select,
        PhysicalPlanNode node,
        out PhysicalPlanNode accessNode)
    {
        accessNode = null!;
        if (select.Where != null ||
            select.OrderBy is { Count: > 0 } ||
            select.Limit != null ||
            select.Offset != null ||
            !IsCountStarSelect(select))
        {
            return false;
        }

        if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
            return false;

        var aggregate = node.Children[0];
        if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
            aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
            aggregate.Children.Count != 1)
        {
            return false;
        }

        var child = aggregate.Children[0];
        if (child.Kind != PhysicalPlanKind.TableScan || child.Table == null)
            return false;

        accessNode = child;
        return true;
    }

    private static bool TryMatchSimpleTableAggregate(
        Select select,
        PhysicalPlanNode node,
        out PhysicalPlanNode accessNode)
    {
        accessNode = null!;
        if (select.Where != null ||
            select.OrderBy is { Count: > 0 } ||
            select.Limit != null ||
            select.Offset != null)
        {
            return false;
        }

        if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
            return false;

        var aggregate = node.Children[0];
        if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
            aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
            aggregate.Children.Count != 1)
        {
            return false;
        }

        var child = aggregate.Children[0];
        if (child.Kind != PhysicalPlanKind.TableScan || child.Table == null)
            return false;

        accessNode = child;
        return true;
    }

    private static bool TryMatchSimpleFilteredAggregate(
        Select select,
        PhysicalPlanNode node,
        out PhysicalPlanNode accessNode,
        out AccessKind accessKind)
    {
        accessNode = null!;
        accessKind = AccessKind.TableScan;
        if (select.Where == null ||
            select.OrderBy is { Count: > 0 } ||
            select.Limit != null ||
            select.Offset != null)
        {
            return false;
        }

        if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
            return false;

        var aggregate = node.Children[0];
        if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
            aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
            aggregate.Children.Count != 1)
        {
            return false;
        }

        var child = aggregate.Children[0];
        if (child.Kind == PhysicalPlanKind.Filter)
        {
            if (child.Children.Count != 1)
                return false;

            child = child.Children[0];
        }

        return TryMatchAccessNode(child, out accessNode, out accessKind);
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

    private static bool CanCompileAggregateProjection(Select select, TableInfo table)
    {
        var alias = select.From[0].Alias ?? select.From[0].TableName;
        foreach (var column in select.Columns)
        {
            var expr = column.Expression;
            if (expr?.Kind != ExprKind.Function ||
                expr.Over != null ||
                expr.Filter != null ||
                expr.Distinct ||
                ToFastAggregateKind(expr.Name) == SatsaviAggFastKind.None)
            {
                return false;
            }

            if (expr.Args is { Count: 1 } && expr.Args[0].Kind == ExprKind.Star)
            {
                if (!string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase))
                    return false;
                continue;
            }

            if (expr.Args is not { Count: 1 } || expr.Args[0].Kind != ExprKind.Column)
                return false;

            var colExpr = expr.Args[0];
            if (!string.IsNullOrEmpty(colExpr.TableName) &&
                !string.Equals(colExpr.TableName, alias, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(colExpr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (table.FindColumn(colExpr.Name ?? "") == null)
                return false;
        }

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

    private static bool IsCountStarSelect(Select select)
    {
        if (select.Columns.Count != 1)
            return false;

        var column = select.Columns[0];
        return !column.IsStar &&
            column.TableStar == null &&
            IsCountStarExpr(column.Expression);
    }

    private static bool IsCountStarExpr(Expr? expr)
        => expr?.Kind == ExprKind.Function &&
           string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase) &&
           expr.Over == null &&
           expr.Filter == null &&
           !expr.Distinct &&
           expr.Args is { Count: 1 } &&
           expr.Args[0].Kind == ExprKind.Star;

    private static void EmitSimpleCountStarAggregate(
        Select select,
        TableInfo table,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        OpenReadTable(table, tableCursor, b);

        int countCursor = tableCursor;
        var fullIndex = FindFirstFullIndex(schema, table);
        if (fullIndex != null)
        {
            const int indexCursor = 1;
            countCursor = indexCursor;
            OpenReadIndex(fullIndex.Name, indexCursor, b);
        }

        int resultReg = b.AllocReg(1);
        b.AddOp2(Opcode.Count, countCursor, resultReg);
        b.AddOp2(Opcode.ResultRow, resultReg, 1);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        b.SetColName(0, 0, select.Columns[0].Alias ?? "COUNT(*)");
    }

    private static IndexInfo? FindFirstFullIndex(DatabaseSchema schema, TableInfo table)
    {
        foreach (var index in schema.IndexesForTable(table.Name))
        {
            if (index.WhereExpr == null)
                return index;
        }

        return null;
    }

    private static bool TryBuildTableAggSpec(
        Select select,
        TableInfo table,
        out TableAggSpec spec)
    {
        spec = null!;
        var funcs = new TableAggFuncSpec[select.Columns.Count];
        var columnSlots = new Dictionary<int, int>();
        var columnIndexes = new List<int>();
        var alias = select.From[0].Alias ?? select.From[0].TableName;

        for (int i = 0; i < select.Columns.Count; i++)
        {
            var expr = select.Columns[i].Expression;
            if (expr?.Kind != ExprKind.Function ||
                expr.Over != null ||
                expr.Filter != null ||
                expr.Distinct)
            {
                return false;
            }

            var kind = ToFastAggregateKind(expr.Name);
            if (kind == SatsaviAggFastKind.None)
                return false;

            int argCount;
            int columnIndex;
            if (kind == SatsaviAggFastKind.Count &&
                expr.Args is { Count: 1 } &&
                expr.Args[0].Kind == ExprKind.Star)
            {
                argCount = 0;
                columnIndex = -1;
            }
            else
            {
                if (expr.Args is not { Count: 1 } || expr.Args[0].Kind != ExprKind.Column)
                    return false;

                var colExpr = expr.Args[0];
                if (!string.IsNullOrEmpty(colExpr.TableName) &&
                    !string.Equals(colExpr.TableName, alias, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(colExpr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                var column = table.FindColumn(colExpr.Name ?? "");
                if (column == null)
                    return false;

                columnIndex = column.Index;
                argCount = 1;
            }

            int argSlot = -1;
            if (argCount > 0 && !columnSlots.TryGetValue(columnIndex, out argSlot))
            {
                argSlot = columnIndexes.Count;
                columnSlots[columnIndex] = argSlot;
                columnIndexes.Add(columnIndex);
            }

            funcs[i] = new TableAggFuncSpec
            {
                FastKind = kind,
                ArgCount = argCount,
                ColumnIndex = columnIndex,
                ArgSlot = argSlot,
                ResultColumnIndex = i
            };
        }

        spec = new TableAggSpec
        {
            Functions = funcs,
            ColumnIndexes = columnIndexes.ToArray()
        };
        return true;
    }

    private static SatsaviAggFastKind ToFastAggregateKind(string? name)
        => name?.ToLowerInvariant() switch
        {
            "count" => SatsaviAggFastKind.Count,
            "sum" => SatsaviAggFastKind.Sum,
            "total" => SatsaviAggFastKind.Total,
            "avg" => SatsaviAggFastKind.Avg,
            "min" => SatsaviAggFastKind.Min,
            "max" => SatsaviAggFastKind.Max,
            _ => SatsaviAggFastKind.None
        };

    private static void EmitSimpleTableAggregate(
        Select select,
        TableInfo table,
        TableAggSpec spec,
        VdbeBuilder b)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        OpenReadTable(table, tableCursor, b);

        int resultBase = b.AllocReg(select.Columns.Count);
        b.AddOp4(Opcode.TableAgg, tableCursor, resultBase, select.Columns.Count,
            new P4Union { P = spec }, P4Type.TableAggSpec);
        b.AddOp2(Opcode.ResultRow, resultBase, select.Columns.Count);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(select.Columns.Count);
        for (int i = 0; i < select.Columns.Count; i++)
            b.SetColName(i, 0, select.Columns[i].Alias ?? StatementSerializer.ExprToSql(select.Columns[i].Expression));
    }

    private static void EmitSimpleFilteredAggregate(
        Select select,
        TableInfo table,
        PhysicalPlanNode accessNode,
        AccessKind accessKind,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        switch (accessKind)
        {
            case AccessKind.TableScan:
                EmitFilteredAggregateTableScan(select, table, b, schema);
                break;
            case AccessKind.RowidSeek:
                if (accessNode.AccessPath?.EqualityTerm == null)
                    return;
                EmitFilteredAggregateRowidSeek(select, table, accessNode.AccessPath, b, schema);
                break;
            case AccessKind.RowidRangeScan:
                if (accessNode.AccessPath == null)
                    return;
                EmitFilteredAggregateRowidRange(select, table, accessNode.AccessPath, b, schema);
                break;
            case AccessKind.IndexSeek:
                if (accessNode.AccessPath == null)
                    return;
                EmitFilteredAggregateIndexSeek(select, table, accessNode.AccessPath, b, schema);
                break;
            case AccessKind.IndexRangeScan:
                if (accessNode.AccessPath == null)
                    return;
                EmitFilteredAggregateIndexRange(select, table, accessNode.AccessPath, b, schema);
                break;
            case AccessKind.IndexScan:
                if (accessNode.AccessPath?.IndexName == null)
                    return;
                EmitFilteredAggregateIndexScan(select, table, accessNode.AccessPath, b, schema);
                break;
            case AccessKind.IndexMultiPointScan:
                if (accessNode.AccessPath == null)
                    return;
                EmitFilteredAggregateIndexMultiPoint(select, table, accessNode.AccessPath, b, schema);
                break;
            case AccessKind.IndexLikePrefixRangeScan:
                if (accessNode.AccessPath == null)
                    return;
                EmitFilteredAggregateIndexLikePrefixRange(select, table, accessNode.AccessPath, b, schema);
                break;
        }
    }

    private static bool TryEmitIndexedFilteredCountStarAggregate(
        Select select,
        TableInfo table,
        PhysicalPlanNode accessNode,
        AccessKind accessKind,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (accessKind is not (AccessKind.IndexSeek or AccessKind.IndexRangeScan) ||
            accessNode.AccessPath is not { } accessPath ||
            accessPath.IndexName == null ||
            accessPath.RemainingTerms.Count != 0 ||
            schema.FindIndex(accessPath.IndexName) == null)
        {
            return false;
        }

        EmitProgramHeader(b);

        const int tableCursor = 0;
        const int indexCursor = 1;
        OpenReadIndex(accessPath.IndexName, indexCursor, b);

        var ctx = CreateSingleTableContext(select, table, tableCursor, b, schema);
        int countReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, countReg);

        int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
        int keyCols = IndexSeekKeyColumnCount(accessPath);
        int keyReg = ctx.AllocTemp(keyCols);
        int exitLabel = b.MakeLabel();

        if (accessPath.Type == QueryPlan.PlanType.IndexEquality)
        {
            CompileIndexEqualityKey(accessPath, keyReg, ctx);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, exitLabel, keyReg, keyCols);
        }
        else if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
        {
            CompileIndexEqualityKey(accessPath, keyReg, ctx);
            b.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
        }
        else if (accessPath.LowerBound != null)
        {
            CompileIndexPrefix(accessPath, keyReg, ctx);
            ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
            var seekOp = accessPath.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
            b.AddOp4Int(seekOp, indexCursor, exitLabel, keyReg, keyCols);
        }
        else if (prefixKeyCols > 0)
        {
            CompileIndexPrefix(accessPath, keyReg, ctx);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, exitLabel, keyReg, prefixKeyCols);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, indexCursor, exitLabel);
        }

        var stopSpec = BuildIndexCountRangeStopSpec(accessPath, keyReg, keyCols, prefixKeyCols, ctx);
        b.AddOp4(Opcode.IndexCountRange, indexCursor, countReg, 0,
            new P4Union { Ai = stopSpec },
            P4Type.IntArray);

        b.ResolveLabel(exitLabel);
        b.AddOp2(Opcode.ResultRow, countReg, 1);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(1);
        b.SetColName(0, 0, select.Columns[0].Alias ?? "COUNT(*)");
        return true;
    }

    private static int[] BuildIndexCountRangeStopSpec(
        QueryPlan accessPath,
        int keyReg,
        int keyCols,
        int prefixKeyCols,
        CompileContext ctx)
    {
        int stopReg = -1;
        int stopCols = 0;
        int stopMode = 0;

        if (accessPath.Type is QueryPlan.PlanType.IndexEquality or QueryPlan.PlanType.IndexIsNull)
        {
            stopReg = keyReg;
            stopCols = keyCols;
            stopMode = 1;
        }
        else if (accessPath.UpperBound != null)
        {
            int upperReg = ctx.AllocTemp(keyCols);
            CompileIndexPrefix(accessPath, upperReg, ctx);
            ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg + prefixKeyCols, ctx);
            stopReg = upperReg;
            stopCols = keyCols;
            stopMode = accessPath.UpperOp == "<=" ? 1 : 2;
        }
        else if (prefixKeyCols > 0)
        {
            int prefixStopReg = ctx.AllocTemp(prefixKeyCols);
            CompileIndexPrefix(accessPath, prefixStopReg, ctx);
            stopReg = prefixStopReg;
            stopCols = prefixKeyCols;
            stopMode = 1;
        }

        return new[] { stopReg, stopCols, stopMode };
    }

    private static void EmitFilteredAggregateTableScan(
        Select select,
        TableInfo table,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int cursor = 0;
        OpenReadTable(table, cursor, b);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        int resultBase = b.AllocReg(select.Columns.Count);
        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        int skipRowLabel = b.MakeLabel();

        EmitFilteredAggregateCurrentRow(select, resultBase, ctx, b, skipRowLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitAggregateFinal(select, resultBase, b);
    }

    private static void EmitFilteredAggregateRowidSeek(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int cursor = 0;
        OpenReadTable(table, cursor, b);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        int rowidReg = ctx.AllocTemp();
        ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, rowidReg, ctx);

        int resultBase = b.AllocReg(select.Columns.Count);
        int endLabel = b.MakeLabel();
        b.AddOp3(Opcode.NotExists, cursor, endLabel, rowidReg);

        int skipRowLabel = b.MakeLabel();
        EmitFilteredAggregateCurrentRow(select, resultBase, ctx, b, skipRowLabel);
        b.ResolveLabel(endLabel);
        EmitAggregateFinal(select, resultBase, b);
    }

    private static void EmitFilteredAggregateRowidRange(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int cursor = 0;
        OpenReadTable(table, cursor, b);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        int resultBase = b.AllocReg(select.Columns.Count);
        int endLabel = b.MakeLabel();

        int loopTop = EmitRowidRangePosition(accessPath, cursor, ctx, b, endLabel);

        int skipRowLabel = b.MakeLabel();
        EmitFilteredAggregateCurrentRow(select, resultBase, ctx, b, skipRowLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitAggregateFinal(select, resultBase, b);
    }

    private static void EmitFilteredAggregateIndexSeek(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int tableCursor = 0;
        const int indexCursor = 1;
        bool covering = OpenIndexForFilteredAggregate(
            select, table, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out var index);

        int resultBase = b.AllocReg(select.Columns.Count);
        int endLabel = b.MakeLabel();

        int loopTop = EmitIndexEqualityPosition(accessPath, indexCursor, ctx, b, endLabel);
        EmitFilteredAggregateIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, b, covering);
        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitAggregateFinal(select, resultBase, b);
    }

    private static void EmitFilteredAggregateIndexScan(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int tableCursor = 0;
        const int indexCursor = 1;
        bool covering = OpenIndexForFilteredAggregate(
            select, table, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out var index);

        int resultBase = b.AllocReg(select.Columns.Count);
        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        EmitFilteredAggregateIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, b, covering);
        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitAggregateFinal(select, resultBase, b);
    }

    private static void EmitFilteredAggregateIndexMultiPoint(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int tableCursor = 0;
        const int indexCursor = 1;
        bool covering = OpenIndexForFilteredAggregate(
            select, table, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out var index);

        int resultBase = b.AllocReg(select.Columns.Count);
        int keyReg = ctx.AllocTemp();

        foreach (var valueExpr in accessPath.InValues!)
        {
            int nextValueLabel = b.MakeLabel();
            ExprCompiler.Compile(valueExpr, keyReg, ctx);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, nextValueLabel, keyReg, 1);

            int loopTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGT, indexCursor, nextValueLabel, keyReg, 1);
            EmitFilteredAggregateIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, b, covering);
            b.AddOp2(Opcode.Next, indexCursor, loopTop);
            b.ResolveLabel(nextValueLabel);
        }

        EmitAggregateFinal(select, resultBase, b);
    }

    private static void EmitFilteredAggregateIndexLikePrefixRange(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int tableCursor = 0;
        const int indexCursor = 1;
        bool covering = OpenIndexForFilteredAggregate(
            select, table, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out var index);

        int resultBase = b.AllocReg(select.Columns.Count);
        int lowerReg = ctx.AllocTemp();
        int upperReg = ctx.AllocTemp();

        foreach (var prefix in accessPath.LikePrefixes!)
        {
            string? upperPrefix = IncrementString(prefix);
            if (upperPrefix == null)
                continue;

            int nextPrefixLabel = b.MakeLabel();
            b.AddOp4Str(Opcode.String8, 0, lowerReg, 0, prefix);
            b.AddOp4Str(Opcode.String8, 0, upperReg, 0, upperPrefix);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, nextPrefixLabel, lowerReg, 1);

            int loopTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGE, indexCursor, nextPrefixLabel, upperReg, 1);
            EmitFilteredAggregateIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, b, covering);
            b.AddOp2(Opcode.Next, indexCursor, loopTop);
            b.ResolveLabel(nextPrefixLabel);
        }

        EmitAggregateFinal(select, resultBase, b);
    }

    private static void EmitFilteredAggregateIndexRange(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        EmitProgramHeader(b);

        const int tableCursor = 0;
        const int indexCursor = 1;
        bool covering = OpenIndexForFilteredAggregate(
            select, table, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out var index);

        int resultBase = b.AllocReg(select.Columns.Count);
        int endLabel = b.MakeLabel();

        int loopTop = EmitIndexRangePosition(accessPath, indexCursor, ctx, b, endLabel);

        EmitFilteredAggregateIndexRow(select, table, accessPath, index, tableCursor, indexCursor, resultBase, ctx, b, covering);
        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitAggregateFinal(select, resultBase, b);
    }

    private static void EmitFilteredAggregateIndexRow(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        IndexInfo? index,
        int tableCursor,
        int indexCursor,
        int resultBase,
        CompileContext ctx,
        VdbeBuilder b,
        bool covering)
    {
        int skipRowLabel = b.MakeLabel();
        if (!covering)
        {
            int rowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
            b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
        }

        if (covering &&
            accessPath.Type == QueryPlan.PlanType.IndexLikePrefixRange &&
            TryEmitCoveredAggregateResidual(accessPath, index, table, indexCursor, b, skipRowLabel))
        {
            EmitAggregateSteps(select, resultBase, ctx, b);
            b.ResolveLabel(skipRowLabel);
            return;
        }

        EmitFilteredAggregateCurrentRow(select, resultBase, ctx, b, skipRowLabel);
    }

    private static bool TryEmitCoveredAggregateResidual(
        QueryPlan accessPath,
        IndexInfo? index,
        TableInfo table,
        int indexCursor,
        VdbeBuilder b,
        int skipRowLabel)
    {
        if (accessPath.RemainingTerms.Count == 0)
            return true;

        return index != null &&
            TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index, table, indexCursor, b, skipRowLabel);
    }

    private static void EmitFilteredAggregateCurrentRow(
        Select select,
        int resultBase,
        CompileContext ctx,
        VdbeBuilder b,
        int skipRowLabel)
    {
        EmitWherePredicate(select, ctx, b, skipRowLabel);
        EmitAggregateSteps(select, resultBase, ctx, b);
        b.ResolveLabel(skipRowLabel);
    }

    private static void EmitWherePredicate(
        Select select,
        CompileContext ctx,
        VdbeBuilder b,
        int skipRowLabel)
    {
        if (select.Where == null)
            return;

        int condReg = ctx.AllocTemp();
        ExprCompiler.Compile(select.Where, condReg, ctx);
        b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
    }

    private static void EmitAggregateSteps(
        Select select,
        int resultBase,
        CompileContext ctx,
        VdbeBuilder b)
    {
        for (int i = 0; i < select.Columns.Count; i++)
        {
            var expr = select.Columns[i].Expression!;
            string functionName = expr.Name ?? "count";
            bool countStar = string.Equals(functionName, "COUNT", StringComparison.OrdinalIgnoreCase) &&
                expr.Args is { Count: 1 } &&
                expr.Args[0].Kind == ExprKind.Star;
            int argCount = countStar ? 0 : expr.Args?.Count ?? 0;
            int argBase = argCount > 0 ? ctx.AllocTemp(argCount) : 0;
            for (int arg = 0; arg < argCount; arg++)
                ExprCompiler.Compile(expr.Args![arg], argBase + arg, ctx);

            b.AddOp4Str(Opcode.AggStep, argCount, argBase, resultBase + i, functionName);
        }
    }

    private static void EmitAggregateFinal(
        Select select,
        int resultBase,
        VdbeBuilder b)
    {
        for (int i = 0; i < select.Columns.Count; i++)
        {
            var expr = select.Columns[i].Expression!;
            b.AddOp4Str(Opcode.AggFinal, resultBase + i, resultBase + i, 0, expr.Name ?? "count");
        }

        b.AddOp2(Opcode.ResultRow, resultBase, select.Columns.Count);
        b.AddOp0(Opcode.Halt);
        b.SetNumCols(select.Columns.Count);
        for (int i = 0; i < select.Columns.Count; i++)
            b.SetColName(i, 0, select.Columns[i].Alias ?? StatementSerializer.ExprToSql(select.Columns[i].Expression));
    }

    private static void EmitProgramHeader(VdbeBuilder b)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);
    }

    private static void EmitSimpleTableProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int cursor = 0;
        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        b.AllocCursor(cursor + 1);
        bool isAttached = !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
        if (isAttached)
            b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{table.Schema}.{table.Name}");
        else
            b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);

        int endLabel = b.MakeLabel();
        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        b.AddOp2(Opcode.Rewind, cursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        int skipRowLabel = b.MakeLabel();

        if (select.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, cursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleRowidSeekProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int cursor = 0;
        int rootPage = table.RootPage > 0 ? table.RootPage : 1;
        b.AllocCursor(cursor + 1);
        bool isAttached = !string.Equals(table.Schema, "main", StringComparison.OrdinalIgnoreCase);
        if (isAttached)
            b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{table.Schema}.{table.Name}");
        else
            b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        int rowidReg = ctx.AllocTemp();
        ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, rowidReg, ctx);

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        b.AddOp3(Opcode.NotExists, cursor, endLabel, rowidReg);

        int skipRowLabel = b.MakeLabel();
        if (select.Where != null && accessPath.RemainingTerms.Count > 0)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, cursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleRowidRangeProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int cursor = 0;
        OpenReadTable(table, cursor, b);

        var ctx = CreateSingleTableContext(select, table, cursor, b, schema);
        bool reverseRangeScan = needsSort && CanUseReverseRowidRangeOrder(select, table, accessPath);
        if (reverseRangeScan)
            needsSort = false;

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);

        int loopTop = EmitRowidRangePosition(accessPath, cursor, ctx, b, endLabel, reverseRangeScan);

        int skipRowLabel = b.MakeLabel();
        if (select.Where != null)
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, cursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleIndexSeekProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        bool reverseEqualityPrefixScan,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        const int indexCursor = 1;
        if (reverseEqualityPrefixScan)
            needsSort = false;
        bool covering = OpenIndexForProjection(
            select, table, projectedColumns, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out var index);

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);

        int loopTop = EmitIndexEqualityPosition(accessPath, indexCursor, ctx, b, endLabel, reverseEqualityPrefixScan);

        int skipRowLabel = b.MakeLabel();
        if (!covering)
        {
            int rowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
            b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
        }

        if (select.Where != null &&
            (!covering ||
             !TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index!, table, indexCursor, b, skipRowLabel)))
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, tableCursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(reverseEqualityPrefixScan ? Opcode.Prev : Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleIndexScanProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        const int indexCursor = 1;
        bool covering = OpenIndexForProjection(
            select, table, projectedColumns, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out _);

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        int loopTop = b.Vdbe.NOp;

        int skipRowLabel = b.MakeLabel();
        if (!covering)
        {
            int rowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
            b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, tableCursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleIndexMultiPointProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        const int indexCursor = 1;
        bool covering = OpenIndexForProjection(
            select, table, projectedColumns, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out var index);

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        int keyReg = ctx.AllocTemp();
        int rowidReg = covering ? -1 : ctx.AllocTemp();

        foreach (var valueExpr in accessPath.InValues!)
        {
            int nextValueLabel = b.MakeLabel();
            ExprCompiler.Compile(valueExpr, keyReg, ctx);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, nextValueLabel, keyReg, 1);

            int loopTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGT, indexCursor, nextValueLabel, keyReg, 1);

            int skipRowLabel = b.MakeLabel();
            if (!covering)
            {
                b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
                b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
            }

            if (select.Where != null &&
                accessPath.RemainingTerms.Count > 0 &&
                (!covering ||
                 !TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index!, table, indexCursor, b, skipRowLabel)))
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(select.Where, condReg, ctx);
                b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
            }

            EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
            EmitOutputColumns(select, projectedColumns, tableCursor, sort, b, ctx, skipRowLabel);
            EmitLimitAfterRow(limit, sort, b, endLabel);
            b.ResolveLabel(skipRowLabel);
            b.AddOp2(Opcode.Next, indexCursor, loopTop);
            b.ResolveLabel(nextValueLabel);
        }

        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void EmitSimpleIndexLikePrefixRangeProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        const int indexCursor = 1;
        bool covering = OpenIndexForProjection(
            select, table, projectedColumns, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out var index);

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        int lowerReg = ctx.AllocTemp();
        int upperReg = ctx.AllocTemp();
        int rowidReg = covering ? -1 : ctx.AllocTemp();

        foreach (var prefix in accessPath.LikePrefixes!)
        {
            string? upperPrefix = IncrementString(prefix);
            if (upperPrefix == null)
                continue;

            int nextPrefixLabel = b.MakeLabel();
            b.AddOp4Str(Opcode.String8, 0, lowerReg, 0, prefix);
            b.AddOp4Str(Opcode.String8, 0, upperReg, 0, upperPrefix);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, nextPrefixLabel, lowerReg, 1);

            int loopTop = b.Vdbe.NOp;
            b.AddOp4Int(Opcode.IdxGE, indexCursor, nextPrefixLabel, upperReg, 1);

            int skipRowLabel = b.MakeLabel();
            if (!covering)
            {
                b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
                b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
            }

            if (select.Where != null &&
                accessPath.RemainingTerms.Count > 0 &&
                (!covering ||
                 !TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index!, table, indexCursor, b, skipRowLabel)))
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(select.Where, condReg, ctx);
                b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
            }

            EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
            EmitOutputColumns(select, projectedColumns, tableCursor, sort, b, ctx, skipRowLabel);
            EmitLimitAfterRow(limit, sort, b, endLabel);
            b.ResolveLabel(skipRowLabel);
            b.AddOp2(Opcode.Next, indexCursor, loopTop);
            b.ResolveLabel(nextPrefixLabel);
        }

        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void CompileIndexEqualityKey(QueryPlan accessPath, int destReg, CompileContext ctx)
    {
        if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
        {
            int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
            CompileIndexPrefix(accessPath, destReg, ctx);
            ctx.Builder.AddOp2(Opcode.Null, 0, destReg + prefixKeyCols);
        }
        else if (accessPath.IndexPrefixTerms is { Count: > 0 })
        {
            CompileIndexPrefix(accessPath, destReg, ctx);
        }
        else
        {
            ExprCompiler.Compile(accessPath.EqualityTerm!.Value.ValueExpr, destReg, ctx);
        }
    }

    private static void EmitSimpleIndexRangeProjection(
        Select select,
        TableInfo table,
        IReadOnlyList<ColumnInfo> projectedColumns,
        QueryPlan accessPath,
        bool needsSort,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        int initAddr = b.AddOp1(Opcode.Init, 0);
        b.JumpHere(initAddr);
        b.AddOp4Str(Opcode.Noop, 0, 0, 0, Marker);
        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        const int tableCursor = 0;
        const int indexCursor = 1;
        var index = schema.FindIndex(accessPath.IndexName!);
        bool reverseRangeScan = needsSort &&
            index != null &&
            CanUseReverseIndexRangeOrder(select, table, index, accessPath);
        if (reverseRangeScan)
            needsSort = false;

        bool covering = OpenIndexForProjection(
            select, table, projectedColumns, accessPath, b, schema, tableCursor, indexCursor, out var ctx, out index);

        int endLabel = b.MakeLabel();
        var sort = EmitSortSetup(select, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        int loopTop = EmitIndexRangePosition(accessPath, indexCursor, ctx, b, endLabel, reverseRangeScan);

        int skipRowLabel = b.MakeLabel();
        if (!covering)
        {
            int rowidReg = ctx.AllocTemp();
            b.AddOp2(Opcode.IdxRowid, indexCursor, rowidReg);
            b.AddOp3(Opcode.NotExists, tableCursor, skipRowLabel, rowidReg);
        }

        bool skipCoveredLikePredicate = IsSingleLikePrefixPredicateCoveredByRange(select.Where, accessPath);
        if (select.Where != null &&
            !skipCoveredLikePredicate &&
            (!covering ||
             !TryEmitCoveredIndexResidualTerms(accessPath.RemainingTerms, index!, table, indexCursor, b, skipRowLabel)))
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(select, projectedColumns, tableCursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, indexCursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(select, projectedColumns, b);
    }

    private static void CompileIndexPrefix(QueryPlan accessPath, int destReg, CompileContext ctx)
    {
        if (accessPath.IndexPrefixTerms == null)
            return;

        for (int i = 0; i < accessPath.IndexPrefixTerms.Count; i++)
            ExprCompiler.Compile(accessPath.IndexPrefixTerms[i].ValueExpr, destReg + i, ctx);
    }

    private static int EmitIndexEqualityPosition(
        QueryPlan accessPath,
        int indexCursor,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel,
        bool reverseEqualityPrefixScan = false)
    {
        int keyCols = IndexSeekKeyColumnCount(accessPath);
        int keyReg = ctx.AllocTemp(keyCols);
        if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
        {
            CompileIndexEqualityKey(accessPath, keyReg, ctx);
            b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        }
        else
        {
            CompileIndexEqualityKey(accessPath, keyReg, ctx);
            b.AddOp4Int(reverseEqualityPrefixScan ? Opcode.SeekLE : Opcode.SeekGE, indexCursor, endLabel, keyReg, keyCols);
        }

        int loopTop = b.Vdbe.NOp;
        b.AddOp4Int(reverseEqualityPrefixScan ? Opcode.IdxLT : Opcode.IdxGT, indexCursor, endLabel, keyReg, keyCols);
        return loopTop;
    }

    private static int IndexSeekKeyColumnCount(QueryPlan accessPath)
    {
        int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
        if (accessPath.Type == QueryPlan.PlanType.IndexIsNull)
            return prefixKeyCols + 1;

        return accessPath.Type == QueryPlan.PlanType.IndexEquality && prefixKeyCols > 0
            ? prefixKeyCols
            : prefixKeyCols + 1;
    }

    private static string? IncrementString(string s)
    {
        if (s.Length == 0)
            return null;

        var chars = s.ToCharArray();
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i]++;
                return new string(chars, 0, i + 1);
            }
        }

        return null;
    }

    private static int EmitRowidRangePosition(
        QueryPlan accessPath,
        int cursor,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel,
        bool reverseRangeScan = false)
    {
        if (reverseRangeScan)
        {
            if (accessPath.UpperBound != null)
            {
                int reverseUpperReg = ctx.AllocTemp();
                ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, reverseUpperReg, ctx);
                b.AddOp4Int(accessPath.UpperOp == "<=" ? Opcode.SeekLE : Opcode.SeekLT, cursor, endLabel, reverseUpperReg, 1);
            }
            else
            {
                b.AddOp2(Opcode.Last, cursor, endLabel);
            }

            int reverseLoopTop = b.Vdbe.NOp;
            if (accessPath.LowerBound != null)
            {
                int lowerReg = ctx.AllocTemp();
                ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg, ctx);
                int reverseCurrentRowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Rowid, cursor, reverseCurrentRowidReg);
                var stopOpcode = accessPath.LowerOp == ">=" ? Opcode.Lt : Opcode.Le;
                b.AddOp3(stopOpcode, reverseCurrentRowidReg, endLabel, lowerReg);
            }

            return reverseLoopTop;
        }

        if (accessPath.LowerBound != null)
        {
            int lowerReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg, ctx);
            b.AddOp4Int(accessPath.LowerOp == ">" ? Opcode.SeekGT : Opcode.SeekGE, cursor, endLabel, lowerReg, 1);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, cursor, endLabel);
        }

        int upperReg = -1;
        if (accessPath.UpperBound != null)
        {
            upperReg = ctx.AllocTemp();
            ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg, ctx);
        }

        int loopTop = b.Vdbe.NOp;
        int currentRowidReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Rowid, cursor, currentRowidReg);
        if (upperReg >= 0)
        {
            var stopOpcode = accessPath.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
            b.AddOp3(stopOpcode, currentRowidReg, endLabel, upperReg);
        }

        return loopTop;
    }

    private static int EmitIndexRangePosition(
        QueryPlan accessPath,
        int indexCursor,
        CompileContext ctx,
        VdbeBuilder b,
        int endLabel,
        bool reverseRangeScan = false)
    {
        int prefixKeyCols = accessPath.IndexPrefixTerms?.Count ?? 0;
        int keyCols = prefixKeyCols + 1;
        int keyReg = ctx.AllocTemp(keyCols);

        if (reverseRangeScan)
        {
            if (accessPath.UpperBound != null)
            {
                CompileIndexPrefix(accessPath, keyReg, ctx);
                ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
                var seekOp = accessPath.UpperOp == "<=" ? Opcode.SeekLE : Opcode.SeekLT;
                b.AddOp4Int(seekOp, indexCursor, endLabel, keyReg, keyCols);
            }
            else
            {
                b.AddOp2(Opcode.Last, indexCursor, endLabel);
            }

            int reverseLoopTop = b.Vdbe.NOp;
            if (accessPath.LowerBound != null)
            {
                int lowerReg = ctx.AllocTemp(keyCols);
                CompileIndexPrefix(accessPath, lowerReg, ctx);
                ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, lowerReg + prefixKeyCols, ctx);
                var stopOp = accessPath.LowerOp == ">=" ? Opcode.IdxLT : Opcode.IdxLE;
                b.AddOp4Int(stopOp, indexCursor, endLabel, lowerReg, keyCols);
            }

            return reverseLoopTop;
        }

        if (accessPath.LowerBound != null)
        {
            CompileIndexPrefix(accessPath, keyReg, ctx);
            ExprCompiler.Compile(accessPath.LowerBound.Value.ValueExpr, keyReg + prefixKeyCols, ctx);
            var seekOp = accessPath.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
            b.AddOp4Int(seekOp, indexCursor, endLabel, keyReg, keyCols);
        }
        else if (prefixKeyCols > 0)
        {
            CompileIndexPrefix(accessPath, keyReg, ctx);
            b.AddOp4Int(Opcode.SeekGE, indexCursor, endLabel, keyReg, prefixKeyCols);
        }
        else
        {
            b.AddOp2(Opcode.Rewind, indexCursor, endLabel);
        }

        int loopTop = b.Vdbe.NOp;
        if (accessPath.UpperBound != null)
        {
            int upperReg = ctx.AllocTemp(keyCols);
            CompileIndexPrefix(accessPath, upperReg, ctx);
            ExprCompiler.Compile(accessPath.UpperBound.Value.ValueExpr, upperReg + prefixKeyCols, ctx);
            var stopOp = accessPath.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
            b.AddOp4Int(stopOp, indexCursor, endLabel, upperReg, keyCols);
        }
        else if (prefixKeyCols > 0)
        {
            int prefixStopReg = ctx.AllocTemp(prefixKeyCols);
            CompileIndexPrefix(accessPath, prefixStopReg, ctx);
            b.AddOp4Int(Opcode.IdxGT, indexCursor, endLabel, prefixStopReg, prefixKeyCols);
        }

        return loopTop;
    }

}
