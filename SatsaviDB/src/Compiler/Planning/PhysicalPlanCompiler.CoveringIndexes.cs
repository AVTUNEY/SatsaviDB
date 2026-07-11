using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Vdbe;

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
            if (currentIndex != null && CanUseCoveringIndex(select, table, currentIndex, projectedColumns))
                return false;

            foreach (var candidate in schema.IndexesForTable(table.Name))
            {
                if (accessPath.IndexName != null &&
                    string.Equals(candidate.Name, accessPath.IndexName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (candidate.WhereExpr != null ||
                    !PlanMatchesIndexPrefix(accessPath, candidate) ||
                    !CanUseCoveringIndex(select, table, candidate, projectedColumns))
                {
                    continue;
                }

                if (!needsSort &&
                    select.OrderBy is { Count: > 0 } &&
                    !ReplacementPreservesIndexOrder(select, accessPath, candidate))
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
            if (currentIndex != null && CanUseCoveringIndexForAggregate(select, table, currentIndex))
                return false;

            foreach (var candidate in schema.IndexesForTable(table.Name))
            {
                if (accessPath.IndexName != null &&
                    string.Equals(candidate.Name, accessPath.IndexName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (candidate.WhereExpr != null ||
                    !PlanMatchesIndexPrefix(accessPath, candidate) ||
                    !CanUseCoveringIndexForAggregate(select, table, candidate))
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
                CanUseCoveringIndexForAggregate(select, table, index);

            if (covering)
                _session.OpenReadIndex(accessPath.IndexName!, indexCursor);
            else
                _session.OpenReadTableAndIndex(table, accessPath.IndexName!, tableCursor, indexCursor);

            ctx = _session.CreateSingleTableContext(select, table, tableCursor);
            if (covering)
                AddCoveringIndexOverrides(ctx, table, index!, tableCursor, indexCursor);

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
                CanUseCoveringIndex(select, table, index, projectedColumns);

            if (covering)
                _session.OpenReadIndex(accessPath.IndexName!, indexCursor);
            else
                _session.OpenReadTableAndIndex(table, accessPath.IndexName!, tableCursor, indexCursor);

            ctx = _session.CreateSingleTableContext(select, table, tableCursor);
            if (covering)
                AddCoveringIndexOverrides(ctx, table, index!, tableCursor, indexCursor);

            return covering;
        }
    }

    private static bool CanUseCoveringIndex(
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

    private static bool CanUseCoveringIndexForAggregate(Select select, TableInfo table, IndexInfo index)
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

    private static bool ReplacementPreservesIndexOrder(Select select, QueryPlan accessPath, IndexInfo candidate)
    {
        return SelectCompiler.TryUseIndexForSingleColumnOrder(
                candidate,
                select.OrderBy,
                select.WithTies,
                select.Distinct,
                out _) ||
            SelectCompiler.TryUseIndexForEqualityPrefixOrder(
                candidate,
                accessPath,
                select.OrderBy,
                select.WithTies,
                select.Distinct,
                out _);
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

    private static bool TryEmitCoveredIndexResidualTerms(
        IReadOnlyList<WhereTerm> terms,
        IndexInfo index,
        TableInfo table,
        int indexCursor,
        VdbeBuilder b,
        int falseLabel)
    {
        if (terms.Count == 0)
            return false;

        foreach (var term in terms)
        {
            if (term.Op is not ("=" or "==") ||
                term.ExprSql != null ||
                term.ValueExpr.Kind != ExprKind.Lit_String ||
                term.ValueExpr.Collation != null)
            {
                return false;
            }

            var column = table.FindColumn(term.ColName);
            if (column == null || column.Collation != null)
                return false;

            int indexColumn = FindIndexColumn(index, column.Name);
            if (indexColumn < 0)
                return false;

            b.AddOp4(Opcode.IndexColumnStringNe, indexCursor, falseLabel, indexColumn,
                new P4Union { Blob = Encoding.UTF8.GetBytes(term.ValueExpr.StrVal ?? "") }, P4Type.Blob);
        }

        return true;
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
            return column == null || IsColumnCoveredByIndex(table, index, column);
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

    private static int FindIndexColumn(IndexInfo index, string columnName)
    {
        for (int i = 0; i < index.Columns.Count; i++)
        {
            if (index.ColumnExprs.Count > i && index.ColumnExprs[i] != null)
                continue;
            if (string.Equals(index.Columns[i], columnName, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    private static void AddCoveringIndexOverrides(
        CompileContext ctx,
        TableInfo table,
        IndexInfo index,
        int tableCursor,
        int indexCursor)
    {
        ctx.ColumnReadOverrides ??= new Dictionary<(int Cursor, int Column), CompileContext.ColumnReadOverride>();
        for (int i = 0; i < table.Columns.Count; i++)
        {
            var column = table.Columns[i];
            if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
            {
                ctx.ColumnReadOverrides[(tableCursor, i)] =
                    new CompileContext.ColumnReadOverride(indexCursor, -1, true);
                continue;
            }

            int indexColumn = FindIndexColumn(index, column.Name);
            if (indexColumn >= 0)
            {
                ctx.ColumnReadOverrides[(tableCursor, i)] =
                    new CompileContext.ColumnReadOverride(indexCursor, indexColumn, false);
            }
        }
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

        int indexColumn = FindIndexColumn(index, orderColumn.Name);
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
