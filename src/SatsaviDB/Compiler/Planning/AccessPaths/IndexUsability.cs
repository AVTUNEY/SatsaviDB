using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class IndexUsability
{
    public static bool HasExpressionColumns(IndexInfo index)
    {
        for (int i = 0; i < index.ColumnExprs.Count; i++)
        {
            if (index.ColumnExprs[i] != null)
                return true;
        }

        for (int i = 0; i < index.ColumnIndexes.Count; i++)
        {
            if (index.ColumnIndexes[i] < 0)
                return true;
        }

        return false;
    }

    public static bool IsFullColumnIndex(IndexInfo index)
        => index.WhereExpr == null && !HasExpressionColumns(index);

    public static bool IsPartialPredicateImplied(IndexInfo index, Expr? where, string alias)
    {
        if (index.WhereExpr == null)
            return true;

        return IsPartialPredicateImplied(index, QueryPlanningHelpers.CollectWhereTerms(where), alias);
    }

    public static bool IsPartialPredicateImplied(IndexInfo index, IReadOnlyList<WhereTerm> queryTerms, string alias)
    {
        if (index.WhereExpr == null)
            return true;

        return IsConjunctImplied(index.WhereExpr, queryTerms, alias);
    }

    private static bool IsConjunctImplied(Expr conjunct, IReadOnlyList<WhereTerm> queryTerms, string alias)
    {
        if (conjunct.Kind == ExprKind.Binary &&
            string.Equals(conjunct.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            conjunct.Args is { Count: 2 })
        {
            return IsConjunctImplied(conjunct.Args[0], queryTerms, alias) &&
                   IsConjunctImplied(conjunct.Args[1], queryTerms, alias);
        }

        if (conjunct.Kind == ExprKind.IsNotNull &&
            conjunct.Args is { Count: 1 } &&
            conjunct.Args[0].Kind == ExprKind.Column &&
            conjunct.Args[0].Collation == null)
        {
            return HasNonNullImplyingTerm(conjunct.Args[0].Name ?? "", queryTerms, alias);
        }

        if (!IsSimpleComparisonShape(conjunct))
            return false;

        var indexTerms = QueryPlanningHelpers.CollectWhereTerms(conjunct);
        if (indexTerms.Count == 0)
            return false;

        foreach (var indexTerm in indexTerms)
        {
            if (indexTerm.ExprSql != null ||
                indexTerm.Op == "LIKE_PREFIX" ||
                !ContainsMatchingTerm(indexTerm, queryTerms, alias))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSimpleComparisonShape(Expr conjunct)
    {
        if (conjunct.Collation != null || conjunct.Args == null)
            return false;

        foreach (var arg in conjunct.Args)
        {
            if (arg.Collation != null)
                return false;
        }

        return conjunct.Kind switch
        {
            ExprKind.Binary => conjunct.Name is "=" or "<" or "<=" or ">" or ">=",
            ExprKind.IsNull => true,
            ExprKind.In_List => !conjunct.Negated,
            ExprKind.Between => !conjunct.Negated,
            _ => false,
        };
    }

    private static bool HasNonNullImplyingTerm(string columnName, IReadOnlyList<WhereTerm> queryTerms, string alias)
    {
        foreach (var term in queryTerms)
        {
            if (term.ExprSql != null || !SameColumn(term, columnName, alias))
                continue;

            if (term.Op is "=" or "<" or "<=" or ">" or ">=" or "IN" or "LIKE_PREFIX")
                return true;
        }

        return false;
    }

    private static bool ContainsMatchingTerm(WhereTerm indexTerm, IReadOnlyList<WhereTerm> queryTerms, string alias)
    {
        foreach (var term in queryTerms)
        {
            if (term.ExprSql != null ||
                term.Op != indexTerm.Op ||
                !SameColumn(term, indexTerm.ColName, alias))
            {
                continue;
            }

            if (SameValue(term.ValueExpr, indexTerm.ValueExpr))
                return true;
        }

        return false;
    }

    private static bool SameColumn(WhereTerm term, string columnName, string alias)
    {
        if (!string.Equals(term.ColName, columnName, StringComparison.OrdinalIgnoreCase))
            return false;

        return string.IsNullOrEmpty(term.TableAlias) ||
               string.Equals(term.TableAlias, alias, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SameValue(Expr? left, Expr? right)
    {
        if (left == null || right == null)
            return false;

        if (left.Kind != right.Kind || left.Collation != null || right.Collation != null)
            return false;

        switch (left.Kind)
        {
            case ExprKind.Lit_Int:
                return left.IntVal == right.IntVal;
            case ExprKind.Lit_Float:
                return left.FloatVal.Equals(right.FloatVal);
            case ExprKind.Lit_String:
            case ExprKind.Lit_Blob:
                return string.Equals(left.StrVal, right.StrVal, StringComparison.Ordinal);
            case ExprKind.Lit_Null:
                return true;
            case ExprKind.In_List:
                return SameInList(left, right);
            default:
                return false;
        }
    }

    private static bool SameInList(Expr left, Expr right)
    {
        if (left.Negated || right.Negated || left.Args == null || right.Args == null ||
            left.Args.Count != right.Args.Count || left.Args.Count < 2)
        {
            return false;
        }

        if (left.Args[0].Kind != ExprKind.Column || right.Args[0].Kind != ExprKind.Column ||
            left.Args[0].Collation != null || right.Args[0].Collation != null ||
            !string.Equals(left.Args[0].Name, right.Args[0].Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        for (int i = 1; i < left.Args.Count; i++)
        {
            if (!SameValue(left.Args[i], right.Args[i]))
                return false;
        }

        return true;
    }
}
