using System;
using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

public static class QueryOptimizer
{
    public static Select Optimize(Select select)
    {
        var optimized = select;

        optimized = FlattenNonCorrelatedSubqueries(optimized);

        optimized = HoistScalarSubqueries(optimized);

        optimized = OptimizeInSubqueries(optimized);

        // Reorder WHERE predicates by cost for better short-circuit evaluation
        optimized = ReorderPredicates(optimized);

        return optimized;
    }

    private static Select FlattenNonCorrelatedSubqueries(Select select)
    {
        if (select.Where == null)
            return select;

        var where = OptimizeWhereExpr(select.Where, select);

        if (where != select.Where)
        {
            select.Where = where;
        }
        return select;
    }

    private static Expr OptimizeWhereExpr(Expr expr, Select select)
    {
        if (expr == null)
            return expr;

        switch (expr.Kind)
        {
            case ExprKind.In_Select:
                return OptimizeInSelectExpr(expr, select);

            case ExprKind.Binary when string.Equals(expr.Name, "LIKE", StringComparison.OrdinalIgnoreCase):
                return OptimizeLikeExpr(expr);

            case ExprKind.Binary when string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase):
                if (expr.Args?.Count >= 2)
                {
                    var left = OptimizeWhereExpr(expr.Args[0], select);
                    var right = OptimizeWhereExpr(expr.Args[1], select);

                    if (left != expr.Args[0] || right != expr.Args[1])
                    {
                        return new Expr
                        {
                            Kind = ExprKind.Binary,
                            Name = "AND",
                            Args = new List<Expr> { left, right }
                        };
                    }
                }
                break;

            case ExprKind.Subquery:
                if (expr.SubSelect != null)
                {
                    expr.SubSelect = Optimize(expr.SubSelect);
                }
                break;
        }

        return expr;
    }

    private static Expr OptimizeLikeExpr(Expr likeExpr)
    {
        if (likeExpr.Args?.Count != 2)
            return likeExpr;

        var patternExpr = likeExpr.Args[1];
        if (patternExpr.Kind != ExprKind.Lit_String)
            return likeExpr;

        var pattern = patternExpr.StrVal;
        
        var prefixResult = ClauseOptimizer.DetectLikePrefix(pattern);
        if (!prefixResult.HasValue || !prefixResult.Value.isPrefix)
            return likeExpr;

        var prefix = prefixResult.Value.prefix;
        
        // Convert LIKE 'prefix%' to >= 'prefix' AND < 'prefix~'
        // This allows the optimizer to use range indexes
        var converted = ClauseOptimizer.ConvertLikePrefixToRange(likeExpr, prefix);
        return converted ?? likeExpr;
    }

    private static Expr OptimizeInSelectExpr(Expr expr, Select outerSelect)
    {
        if (expr.SubSelect == null)
            return expr;

        bool isCorrelated = IsSubqueryCorrelated(expr.SubSelect, outerSelect);

        if (!isCorrelated)
        {
            expr.Name = expr.Name ?? "IN";
        }

        return expr;
    }

    private static Select HoistScalarSubqueries(Select select)
    {
        if (select.Where == null)
            return select;

        var where = HoistScalarSubqueriesInExpr(select.Where, select, out var hoistedSubqueries);

        if (hoistedSubqueries is null || hoistedSubqueries.Count == 0)
            return select;

        if (where != select.Where)
        {
            select.Where = where;
        }
        return select;
    }

    private static Expr HoistScalarSubqueriesInExpr(
        Expr expr,
        Select outerSelect,
        out List<(string Name, Select SubSelect)>? hoisted)
    {
        hoisted = null;

        if (expr == null)
            return expr;

        if (expr.Kind == ExprKind.Subquery && expr.SubSelect != null)
        {
            bool isCorrelated = IsSubqueryCorrelated(expr.SubSelect, outerSelect);
            bool isScalar = IsScalarSubquery(expr.SubSelect);

            if (!isCorrelated && isScalar)
            {
                hoisted ??= new List<(string Name, Select SubSelect)>();
                expr.Name = $"_hoisted_scalar_{hoisted.Count}";
                hoisted.Add((expr.Name, expr.SubSelect));
            }
        }

        if (expr.Kind == ExprKind.Binary)
        {
            if (expr.Args?.Count >= 2)
            {
                var left = HoistScalarSubqueriesInExpr(expr.Args[0], outerSelect, out var leftHoisted);
                var right = HoistScalarSubqueriesInExpr(expr.Args[1], outerSelect, out var rightHoisted);

                if (leftHoisted != null)
                    (hoisted ??= new List<(string Name, Select SubSelect)>(leftHoisted.Count + (rightHoisted?.Count ?? 0))).AddRange(leftHoisted);
                if (rightHoisted != null)
                    (hoisted ??= new List<(string Name, Select SubSelect)>(rightHoisted.Count)).AddRange(rightHoisted);

                if (left != expr.Args[0] || right != expr.Args[1])
                {
                    return new Expr
                    {
                        Kind = ExprKind.Binary,
                        Name = expr.Name,
                        Args = new List<Expr> { left, right }
                    };
                }
            }
        }

        return expr;
    }

    private static Select OptimizeInSubqueries(Select select)
    {
        return select;
    }

    private static bool IsSubqueryCorrelated(Select subQuery, Select outerSelect)
    {
        if (outerSelect?.From == null || outerSelect.From.Count == 0)
            return false;

        var outerTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var from in outerSelect.From)
        {
            if (!string.IsNullOrEmpty(from.Alias))
                outerTables.Add(from.Alias);
            else if (!string.IsNullOrEmpty(from.TableName))
                outerTables.Add(from.TableName);
        }

        return ContainsOuterTableReferences(subQuery, outerTables);
    }

    private static bool ContainsOuterTableReferences(Select select, HashSet<string> outerTables)
    {
        if (select.Where != null && ExprReferencesOuterTable(select.Where, outerTables))
            return true;

        if (select.Columns != null)
        {
            foreach (var resCol in select.Columns)
            {
                if (resCol.Expression != null && ExprReferencesOuterTable(resCol.Expression, outerTables))
                    return true;
            }
        }

        if (select.GroupBy != null)
        {
            foreach (var groupExpr in select.GroupBy)
            {
                if (ExprReferencesOuterTable(groupExpr, outerTables))
                    return true;
            }
        }

        if (select.Having != null && ExprReferencesOuterTable(select.Having, outerTables))
            return true;

        return false;
    }

    private static bool ExprReferencesOuterTable(Expr expr, HashSet<string> outerTables)
    {
        if (expr == null)
            return false;

        if (expr.Kind == ExprKind.Column && !string.IsNullOrEmpty(expr.TableName))
        {
            if (outerTables.Contains(expr.TableName))
                return true;
        }

        if (expr.Args != null)
        {
            foreach (var arg in expr.Args)
            {
                if (ExprReferencesOuterTable(arg, outerTables))
                    return true;
            }
        }

        if (expr.SubSelect != null)
        {
            if (ContainsOuterTableReferences(expr.SubSelect, outerTables))
                return true;
        }

        return false;
    }

    private static bool IsScalarSubquery(Select select)
    {
        if (select?.Columns == null || select.Columns.Count != 1)
            return false;

        var resultCol = select.Columns[0];

        if (resultCol.Expression?.Kind == ExprKind.Function)
        {
            string funcName = resultCol.Expression.Name ?? "";
            return string.Equals(funcName, "COUNT", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(funcName, "SUM", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(funcName, "AVG", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(funcName, "MAX", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(funcName, "MIN", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static Select ReorderPredicates(Select select)
    {
        if (select.Where == null)
            return select;

        // Reorder AND predicates by estimated cost for better short-circuit evaluation
        var reordered = ClauseOptimizer.ReorderAndPredicates(select.Where);
        if (reordered != select.Where)
        {
            select.Where = reordered;
        }

        return select;
    }
}
