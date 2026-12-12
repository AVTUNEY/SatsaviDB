using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static class CoveringIndexAnalyzer
    {
        public static bool CanCoverProjection(
            Select select,
            TableInfo table,
            IndexInfo index,
            IReadOnlyList<ColumnInfo> projectedColumns)
        {
            foreach (var column in projectedColumns)
            {
                if (!IsColumnCoveredByIndex(table, index, column))
                    return false;
            }

            if (!ExpressionCoveredByIndex(select.Where, table, index))
                return false;

            if (select.OrderBy != null)
            {
                foreach (var orderBy in select.OrderBy)
                {
                    if (!ExpressionCoveredByIndex(orderBy.Expr, table, index))
                        return false;
                }
            }

            return true;
        }

        public static bool CanCoverAggregate(Select select, TableInfo table, IndexInfo index)
        {
            if (!ExpressionCoveredByIndex(select.Where, table, index))
                return false;

            foreach (var column in select.Columns)
            {
                var expr = column.Expression;
                if (expr?.Kind != ExprKind.Function)
                    return false;

                if (expr.Args is { Count: 1 } && expr.Args[0].Kind == ExprKind.Star)
                    continue;

                if (expr.Args is not { Count: 1 } ||
                    !ExpressionCoveredByIndex(expr.Args[0], table, index))
                {
                    return false;
                }
            }

            return true;
        }

        public static bool PlanMatchesPrefix(QueryPlan plan, IndexInfo index)
        {
            if (index.Columns.Count == 0)
                return false;

            for (int i = 0; i < index.Columns.Count; i++)
                if (index.ColumnExprs.Count > i && index.ColumnExprs[i] != null)
                    return false;

            int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
            if (prefixCount > index.Columns.Count)
                return false;
            for (int i = 0; i < prefixCount; i++)
                if (!TermMatchesIndexColumn(plan.IndexPrefixTerms![i], index.Columns[i]))
                    return false;

            if (plan.Type == QueryPlan.PlanType.IndexRange)
            {
                var rangeTerm = plan.LowerBound ?? plan.UpperBound;
                if (rangeTerm == null)
                    return prefixCount > 0;
                return index.Columns.Count > prefixCount &&
                       TermMatchesIndexColumn(rangeTerm.Value, index.Columns[prefixCount]);
            }

            if (prefixCount > 0)
                return true;

            return plan.EqualityTerm != null &&
                   TermMatchesIndexColumn(plan.EqualityTerm.Value, index.Columns[0]);
        }

        public static bool ReplacementPreservesOrder(Select select, QueryPlan accessPath, IndexInfo candidate)
        {
            return PhysicalSelectCompiler.TryUseIndexForSingleColumnOrder(
                    candidate,
                    select.OrderBy,
                    select.WithTies,
                    select.Distinct,
                    out _) ||
                PhysicalSelectCompiler.TryUseIndexForEqualityPrefixOrder(
                    candidate,
                    accessPath,
                    select.OrderBy,
                    select.WithTies,
                    select.Distinct,
                    out _);
        }

        public static int FindIndexColumn(IndexInfo index, string columnName)
        {
            for (int i = 0; i < index.Columns.Count; i++)
            {
                if (index.ColumnExprs.Count > i && index.ColumnExprs[i] != null)
                    continue;
                if (SqlIdentifier.Equals(index.Columns[i], columnName))
                    return i;
            }

            return -1;
        }

        private static bool ExpressionCoveredByIndex(Expr? expr, TableInfo table, IndexInfo index)
        {
            if (expr == null)
                return true;

            if (expr.Kind == ExprKind.Column)
            {
                if (expr.Name == null)
                    return false;
                var column = table.FindColumn(expr.Name);
                if (column == null)
                    return !SqlIdentifier.IsRowidName(expr.Name) || HasIntegerPrimaryKey(table);
                return IsColumnCoveredByIndex(table, index, column);
            }

            if (expr.Kind == ExprKind.Rowid)
                return HasIntegerPrimaryKey(table);

            if (expr.Kind == ExprKind.Subquery ||
                expr.Kind == ExprKind.In_Select ||
                expr.Kind == ExprKind.Exists)
            {
                return false;
            }

            if (!ExpressionCoveredByIndex(expr.LeftExpr, table, index))
                return false;

            if (!ExpressionCoveredByIndex(expr.Filter, table, index))
                return false;

            if (expr.Args != null)
            {
                foreach (var arg in expr.Args)
                    if (!ExpressionCoveredByIndex(arg, table, index))
                        return false;
            }

            return true;
        }

        private static bool IsColumnCoveredByIndex(TableInfo table, IndexInfo index, ColumnInfo column)
        {
            if (column.DefaultExpr != null && !column.IsGenerated)
                return false;
            if (column.IsGenerated && !column.IsStored)
                return false;
            if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
                return true;
            return FindIndexColumn(index, column.Name) >= 0;
        }

        private static bool HasIntegerPrimaryKey(TableInfo table)
        {
            foreach (var column in table.Columns)
                if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
                    return true;
            return false;
        }

        private static bool TermMatchesIndexColumn(WhereTerm term, string indexColumn)
            => term.ExprSql == null &&
               SqlIdentifier.Equals(term.ColName, indexColumn);
    }
}
