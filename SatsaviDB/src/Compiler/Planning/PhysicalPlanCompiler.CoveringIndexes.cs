using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static class CoveringIndexPlanner
    {
        public static bool TryFindProjectionReplacementAccessPath(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            bool needsSort,
            DatabaseSchema schema,
            out QueryPlan replacement)
        {
            replacement = accessPath;
            var currentIndex = accessPath.IndexName == null ? null : schema.FindIndex(accessPath.IndexName);
            if (currentIndex != null && CoveringIndexAnalyzer.CanCoverProjection(select, table, currentIndex, projectedColumns))
                return false;

            foreach (var candidate in schema.IndexesForTable(table.Name))
            {
                if (accessPath.IndexName != null &&
                    string.Equals(candidate.Name, accessPath.IndexName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (candidate.WhereExpr != null ||
                    !CoveringIndexAnalyzer.PlanMatchesPrefix(accessPath, candidate) ||
                    !CoveringIndexAnalyzer.CanCoverProjection(select, table, candidate, projectedColumns))
                {
                    continue;
                }

                if (!needsSort &&
                    select.OrderBy is { Count: > 0 } &&
                    !CoveringIndexAnalyzer.ReplacementPreservesOrder(select, accessPath, candidate))
                {
                    continue;
                }

                replacement = CloneAccessPathWithIndex(accessPath, candidate.Name);
                return true;
            }

            return false;
        }

        public static bool TryFindAggregateReplacementAccessPath(
            Select select,
            TableInfo table,
            QueryPlan accessPath,
            DatabaseSchema schema,
            out QueryPlan replacement)
        {
            replacement = accessPath;
            var currentIndex = accessPath.IndexName == null ? null : schema.FindIndex(accessPath.IndexName);
            if (currentIndex != null && CoveringIndexAnalyzer.CanCoverAggregate(select, table, currentIndex))
                return false;

            foreach (var candidate in schema.IndexesForTable(table.Name))
            {
                if (accessPath.IndexName != null &&
                    string.Equals(candidate.Name, accessPath.IndexName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (candidate.WhereExpr != null ||
                    !CoveringIndexAnalyzer.PlanMatchesPrefix(accessPath, candidate) ||
                    !CoveringIndexAnalyzer.CanCoverAggregate(select, table, candidate))
                {
                    continue;
                }

                replacement = CloneAccessPathWithIndex(accessPath, candidate.Name);
                return true;
            }

            return false;
        }

        public static PhysicalPlanNode CloneAccessNodeWithAccessPath(
            PhysicalPlanNode source,
            QueryPlan accessPath)
        {
            return new PhysicalPlanNode(source.Kind, source.Detail)
            {
                AccessPath = accessPath,
                Table = source.Table,
                Predicate = source.Predicate,
                AggregateStrategy = source.AggregateStrategy,
                EstimatedRows = source.EstimatedRows,
                EstimatedCost = source.EstimatedCost
            };
        }
    }

    private sealed class CoveringIndexOpener
    {
        private readonly PhysicalCompileSession _session;

        public CoveringIndexOpener(PhysicalCompileSession session)
        {
            _session = session;
        }

        public bool OpenForFilteredAggregate(
            Select select,
            TableInfo table,
            QueryPlan accessPath,
            int tableCursor,
            int indexCursor,
            out CompileContext ctx,
            out IndexInfo? index)
        {
            index = _session.Schema.FindIndex(accessPath.IndexName!);
            bool covering = index != null &&
                CoveringIndexAnalyzer.CanCoverAggregate(select, table, index);

            if (covering)
                _session.OpenReadIndex(accessPath.IndexName!, indexCursor);
            else
                _session.OpenReadTableAndIndex(table, accessPath.IndexName!, tableCursor, indexCursor);

            ctx = _session.CreateSingleTableContext(select, table, tableCursor);
            if (covering)
                CoveringIndexContextConfigurator.AddOverrides(ctx, table, index!, tableCursor, indexCursor);

            return covering;
        }

        public bool OpenForProjection(
            Select select,
            TableInfo table,
            IReadOnlyList<ColumnInfo> projectedColumns,
            QueryPlan accessPath,
            int tableCursor,
            int indexCursor,
            out CompileContext ctx,
            out IndexInfo? index)
        {
            index = _session.Schema.FindIndex(accessPath.IndexName!);
            bool covering = index != null &&
                CoveringIndexAnalyzer.CanCoverProjection(select, table, index, projectedColumns);

            if (covering)
                _session.OpenReadIndex(accessPath.IndexName!, indexCursor);
            else
                _session.OpenReadTableAndIndex(table, accessPath.IndexName!, tableCursor, indexCursor);

            ctx = _session.CreateSingleTableContext(select, table, tableCursor);
            if (covering)
                CoveringIndexContextConfigurator.AddOverrides(ctx, table, index!, tableCursor, indexCursor);

            return covering;
        }
    }

    private static bool IsLikePrefixBackedIndexRange(QueryPlan accessPath)
    {
        if (accessPath.Type != QueryPlan.PlanType.IndexRange)
            return false;

        foreach (var term in accessPath.UsedTerms)
            if (term.Op == "LIKE_PREFIX")
                return true;

        return false;
    }

    private static bool IsSingleLikePrefixPredicateCoveredByRange(Expr? where, QueryPlan accessPath)
    {
        if (where == null ||
            accessPath.Type != QueryPlan.PlanType.IndexRange ||
            accessPath.LowerBound == null ||
            accessPath.UpperBound == null)
        {
            return false;
        }

        if (!TryGetSimpleLikePrefixPredicate(where, out var columnName, out var tableAlias, out var prefix))
            return false;

        if (!HasMatchingLikePrefixUsedTerm(accessPath, columnName, tableAlias, prefix))
            return false;

        var lower = accessPath.LowerBound.Value;
        var upper = accessPath.UpperBound.Value;
        return lower.ValueExpr.Kind == ExprKind.Lit_String &&
            upper.ValueExpr.Kind == ExprKind.Lit_String &&
            string.Equals(lower.ValueExpr.StrVal, prefix, StringComparison.Ordinal) &&
            string.Equals(upper.ValueExpr.StrVal, IncrementString(prefix), StringComparison.Ordinal);
    }

    private static bool TryGetSimpleLikePrefixPredicate(
        Expr expr,
        out string columnName,
        out string tableName,
        out string prefix)
    {
        columnName = "";
        tableName = "";
        prefix = "";

        if (expr.Kind != ExprKind.Like ||
            expr.Negated ||
            expr.Args is not { Count: 2 })
        {
            return false;
        }

        var lhs = expr.Args[0];
        var rhs = expr.Args[1];
        if (lhs.Kind != ExprKind.Column ||
            lhs.Name == null ||
            rhs.Kind != ExprKind.Lit_String ||
            !TryGetSimpleAsciiLikePrefix(rhs.StrVal ?? "", out prefix))
        {
            return false;
        }

        columnName = lhs.Name;
        tableName = lhs.TableName ?? "";
        return true;
    }

    private static bool TryGetSimpleAsciiLikePrefix(string pattern, out string prefix)
    {
        prefix = "";
        if (pattern.Length == 0 || pattern[^1] != '%')
            return false;

        for (int i = 0; i < pattern.Length - 1; i++)
            if (pattern[i] is '%' or '_')
                return false;

        prefix = pattern[..^1];
        return prefix.Length > 0;
    }

    private static bool HasMatchingLikePrefixUsedTerm(
        QueryPlan accessPath,
        string columnName,
        string tableAlias,
        string prefix)
    {
        foreach (var term in accessPath.UsedTerms)
        {
            if (term.Op == "LIKE_PREFIX" &&
                string.Equals(term.ColName, columnName, StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrEmpty(term.TableAlias) ||
                 string.IsNullOrEmpty(tableAlias) ||
                 string.Equals(term.TableAlias, tableAlias, StringComparison.OrdinalIgnoreCase)) &&
                term.ValueExpr.Kind == ExprKind.Lit_String &&
                string.Equals(term.ValueExpr.StrVal, prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static QueryPlan CloneAccessPathWithIndex(QueryPlan source, string indexName)
    {
        var clone = new QueryPlan
        {
            Type = source.Type,
            EqualityTerm = source.EqualityTerm,
            LowerBound = source.LowerBound,
            UpperBound = source.UpperBound,
            LowerOp = source.LowerOp,
            UpperOp = source.UpperOp,
            IndexName = indexName,
            IndexPrefixTerms = source.IndexPrefixTerms == null ? null : new List<WhereTerm>(source.IndexPrefixTerms),
            InValues = source.InValues == null ? null : new List<Expr>(source.InValues),
            LikePrefixes = source.LikePrefixes == null ? null : new List<string>(source.LikePrefixes)
        };
        clone.UsedTerms.AddRange(source.UsedTerms);
        clone.RemainingTerms.AddRange(source.RemainingTerms);
        return clone;
    }

    private static bool CanUseReverseRowidRangeOrder(
        Select select,
        TableInfo table,
        QueryPlan accessPath)
    {
        if (accessPath.Type != QueryPlan.PlanType.RowidRange ||
            select.OrderBy is not { Count: 1 } ||
            !select.OrderBy[0].Desc ||
            select.WithTies)
        {
            return false;
        }

        var orderExpr = select.OrderBy[0].Expr;
        if (orderExpr.Kind != ExprKind.Column || orderExpr.Name == null)
            return false;

        var orderColumn = table.FindColumn(orderExpr.Name);
        return orderColumn != null && QueryPlanningHelpers.IsIntegerPrimaryKey(orderColumn);
    }

    private static bool CanUseReverseIndexRangeOrder(
        Select select,
        TableInfo table,
        IndexInfo index,
        QueryPlan accessPath)
    {
        if (accessPath.Type != QueryPlan.PlanType.IndexRange ||
            accessPath.IndexPrefixTerms is { Count: > 0 } ||
            select.OrderBy is not { Count: 1 } ||
            !select.OrderBy[0].Desc ||
            select.WithTies)
        {
            return false;
        }

        var orderExpr = select.OrderBy[0].Expr;
        if (orderExpr.Kind != ExprKind.Column || orderExpr.Name == null)
            return false;

        var orderColumn = table.FindColumn(orderExpr.Name);
        if (orderColumn == null)
            return false;

        if (accessPath.LowerBound != null &&
            !string.Equals(accessPath.LowerBound.Value.ColName, orderColumn.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (accessPath.UpperBound != null &&
            !string.Equals(accessPath.UpperBound.Value.ColName, orderColumn.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        int indexColumn = CoveringIndexAnalyzer.FindIndexColumn(index, orderColumn.Name);
        if (indexColumn != 0)
            return false;

        return index.Descending.Count <= indexColumn || !index.Descending[indexColumn];
    }

    private static bool CanUseReverseIndexEqualityPrefixOrder(
        Select select,
        IndexInfo index,
        QueryPlan accessPath)
    {
        return SelectCompiler.TryUseIndexForEqualityPrefixOrder(
                index,
                accessPath,
                select.OrderBy,
                select.WithTies,
                select.Distinct,
                out bool reverseScan) &&
            reverseScan;
    }

    private static bool CanStreamIndexMultiPointInOrder(
        Select select,
        TableInfo table,
        QueryPlan accessPath,
        DatabaseSchema schema)
    {
        return accessPath.IndexName != null &&
            schema.FindIndex(accessPath.IndexName) is { } index &&
            SelectCompiler.TryOrderLiteralInValuesForIndexOrder(
                index,
                table,
                select.OrderBy,
                accessPath.InValues,
                select.WithTies,
                select.Distinct,
                out _);
    }
}
