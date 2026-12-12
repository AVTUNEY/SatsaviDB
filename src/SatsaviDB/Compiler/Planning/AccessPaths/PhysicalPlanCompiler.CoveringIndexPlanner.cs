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

            foreach (var candidate in schema.IndexesForTable(table))
            {
                if (candidate.HasCollatedKeyColumns) continue;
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

            foreach (var candidate in schema.IndexesForTable(table))
            {
                if (candidate.HasCollatedKeyColumns) continue;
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
    }
}
