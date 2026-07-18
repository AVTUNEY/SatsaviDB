using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static bool IsForwardRowidOrderColumn(string columnName, TableInfo table)
    {
        if (string.Equals(columnName, "rowid", StringComparison.OrdinalIgnoreCase))
            return true;

        var column = table.FindColumn(columnName);
        return column != null && QueryPlanningHelpers.IsIntegerPrimaryKey(column);
    }

    private static bool TryPlanOuterIndexScan(
        Expr? outerWhere,
        CompileContext ctx,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        int outerCursor,
        out QueryPlan plan)
    {
        plan = new QueryPlan();
        if (outerWhere == null)
            return false;

        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            var (alias, table, cursor) = ctx.Tables[i];
            if (cursor != outerCursor || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
                continue;

            var terms = CollectWhereTerms(outerWhere);
            if (terms.Count == 0)
            {
                var orInTerm = TryExtractOrAsInList(outerWhere);
                if (orInTerm != null)
                    terms.Add(orInTerm.Value);
            }

            if (terms.Count == 0)
                return false;

            var candidate = SelectQueryPlan(terms, alias ?? table.Name, table, schema, caseSensitiveLike);
            if (candidate.Type is not (
                QueryPlan.PlanType.IndexEquality or
                QueryPlan.PlanType.IndexRange or
                QueryPlan.PlanType.IndexIsNull or
                QueryPlan.PlanType.IndexMultiPoint))
                return false;
            if (candidate.Type == QueryPlan.PlanType.IndexMultiPoint &&
                (candidate.InValues == null || candidate.InValues.Count == 0))
                return false;
            if (candidate.IndexName == null || schema.FindIndex(candidate.IndexName) == null)
                return false;

            plan = candidate;
            return true;
        }

        return false;
    }

    private static bool TryPlanOuterRowidScan(
        Expr? outerWhere,
        CompileContext ctx,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        int outerCursor,
        out QueryPlan plan)
    {
        plan = new QueryPlan();
        if (outerWhere == null)
            return false;

        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            var (alias, table, cursor) = ctx.Tables[i];
            if (cursor != outerCursor || table.IsFts5 || table.IsRTree || table.IsFts5Vocab || table.WithoutRowid)
                continue;

            var terms = CollectWhereTerms(outerWhere);
            if (terms.Count == 0)
                return false;

            var candidate = SelectQueryPlan(terms, alias ?? table.Name, table, schema, caseSensitiveLike);
            if (candidate.Type is not (QueryPlan.PlanType.RowidEquality or QueryPlan.PlanType.RowidRange))
                return false;

            plan = candidate;
            return true;
        }

        return false;
    }

    private static bool CanUseCoveredOuterIndexJoinScan(
        IndexInfo index,
        TableInfo table,
        int outerCursor,
        Expr? where,
        Expr? lateWhere,
        Expr?[] joinOnConds,
        List<OrderByItem>? orderBy,
        List<ResultColumn> resultExprs,
        CompileContext ctx)
    {
        if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, where, ctx) ||
            !CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, lateWhere, ctx))
            return false;

        for (int i = 1; i < joinOnConds.Length; i++)
            if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, joinOnConds[i], ctx))
                return false;

        if (orderBy != null)
        {
            for (int i = 0; i < orderBy.Count; i++)
                if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, orderBy[i].Expr, ctx))
                    return false;
        }

        for (int i = 0; i < resultExprs.Count; i++)
            if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, resultExprs[i].Expression, ctx))
                return false;

        return true;
    }

    private static bool CanUseCoveredAggregateJoinScan(
        IndexInfo index,
        TableInfo table,
        int cursor,
        Expr? where,
        Expr? lateWhere,
        Expr?[] joinOnConds,
        List<OrderByItem>? orderBy,
        List<ResultColumn> resultExprs,
        Select sel,
        CompileContext ctx)
    {
        if (!CanUseCoveredOuterIndexJoinScan(index, table, cursor, where, lateWhere, joinOnConds, orderBy, resultExprs, ctx))
            return false;

        if (sel.GroupBy != null)
        {
            for (int i = 0; i < sel.GroupBy.Count; i++)
                if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, sel.GroupBy[i], ctx))
                    return false;
        }

        if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, sel.Having, ctx))
            return false;

        return true;
    }

    private static IndexInfo? FindCoveringReplacementIndex(
        DatabaseSchema schema,
        TableInfo table,
        QueryPlan plan,
        List<ResultColumn> resultExprs,
        Expr? where,
        List<OrderByItem>? orderBy,
        bool withTies,
        bool distinct,
        CompileContext ctx)
    {
        foreach (var candidate in schema.IndexesForTable(table.Name))
        {
            if (string.Equals(candidate.Name, plan.IndexName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (candidate.WhereExpr != null)
                continue;
            if (!PlanMatchesIndexPrefix(plan, candidate))
                continue;
            if (!CanUseCoveredIndexResult(candidate, table, resultExprs, ctx))
                continue;
            if (!CanEvaluatePredicateFromCoveredIndex(candidate, table, where, ctx))
                continue;

            if (orderBy != null &&
                !TryUseIndexForSingleColumnOrder(candidate, orderBy, withTies, distinct, out _) &&
                !TryUseIndexForEqualityPrefixOrder(candidate, plan, orderBy, withTies, distinct, out _))
            {
                continue;
            }

            return candidate;
        }

        return null;
    }

    private static bool PlanMatchesIndexPrefix(QueryPlan plan, IndexInfo index)
    {
        if (index.Columns.Count == 0)
            return false;
        for (int i = 0; i < index.Columns.Count; i++)
            if (index.ColumnExprs.Count > i && index.ColumnExprs[i] != null)
                return false;

        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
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

    private static bool TermMatchesIndexColumn(WhereTerm term, string indexColumn)
        => term.ExprSql == null &&
           string.Equals(term.ColName, indexColumn, StringComparison.OrdinalIgnoreCase);

    private static bool CoveredCacheNeedsRowid(TableInfo table, HashSet<int>? requiredColumns)
    {
        if (requiredColumns == null)
            return true;

        for (int i = 0; i < table.Columns.Count; i++)
            if (IsIntegerPrimaryKey(table.Columns[i]))
                return requiredColumns.Contains(i);

        return false;
    }

    private static bool CanEvaluateCursorRefsFromCoveredIndex(
        IndexInfo index,
        TableInfo table,
        int cursor,
        Expr? expr,
        CompileContext ctx)
    {
        if (expr == null)
            return true;

        if (expr.Kind == ExprKind.Column)
        {
            var (colCursor, _, _) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
            return colCursor != cursor || IsCoveredColumnRef(index, table, expr, ctx);
        }

        if (expr.Kind == ExprKind.Rowid)
        {
            if (expr.TableName == null)
                return false;
            var (rowidCursor, _, _) = ctx.ResolveColumnFull(expr.TableName, "rowid");
            if (rowidCursor != cursor)
                return true;
            for (int i = 0; i < table.Columns.Count; i++)
                if (IsIntegerPrimaryKey(table.Columns[i]))
                    return true;
            return false;
        }

        if (expr.Kind == ExprKind.Subquery || expr.Kind == ExprKind.In_Select || expr.Kind == ExprKind.Exists)
            return false;

        if (expr.LeftExpr != null && !CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, expr.LeftExpr, ctx))
            return false;

        if (expr.Filter != null && !CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, expr.Filter, ctx))
            return false;

        if (expr.Args != null)
        {
            for (int i = 0; i < expr.Args.Count; i++)
                if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, expr.Args[i], ctx))
                    return false;
        }

        return true;
    }
}
