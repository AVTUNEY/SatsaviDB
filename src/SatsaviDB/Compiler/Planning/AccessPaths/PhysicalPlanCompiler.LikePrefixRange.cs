using System;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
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
}
