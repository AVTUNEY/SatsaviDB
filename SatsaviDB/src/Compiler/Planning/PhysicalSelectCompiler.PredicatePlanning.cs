using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static void SplitWhereForCursor(
        Expr where,
        int cursor,
        CompileContext ctx,
        out Expr? cursorOnlyWhere,
        out Expr? remainingWhere)
    {
        var cursorOnly = new List<Expr>();
        var remaining = new List<Expr>();
        SplitAndConjuncts(where, cursorOnly, remaining, e => ExprReferencesOnlyCursor(e, cursor, ctx));
        cursorOnlyWhere = CombineAndConjuncts(cursorOnly);
        remainingWhere = CombineAndConjuncts(remaining);
    }

    private static void SplitAndConjuncts(
        Expr expr,
        List<Expr> matches,
        List<Expr> remaining,
        Func<Expr, bool> predicate)
    {
        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expr.Args?.Count == 2)
        {
            SplitAndConjuncts(expr.Args[0], matches, remaining, predicate);
            SplitAndConjuncts(expr.Args[1], matches, remaining, predicate);
            return;
        }

        if (predicate(expr))
            matches.Add(expr);
        else
            remaining.Add(expr);
    }

    private static Expr? CombineAndConjuncts(List<Expr> conjuncts)
    {
        if (conjuncts.Count == 0)
            return null;
        Expr acc = conjuncts[0];
        for (int i = 1; i < conjuncts.Count; i++)
        {
            acc = new Expr
            {
                Kind = ExprKind.Binary,
                Name = "AND",
                Args = new List<Expr> { acc, conjuncts[i] }
            };
        }
        return acc;
    }

    private static bool TryExtractFtsMatch(
        Expr? where,
        int cursor,
        CompileContext ctx,
        out Expr? query,
        out Expr? residual)
    {
        query = null;
        residual = where;
        if (where == null || FindTableForCursor(ctx, cursor) is not { IsFts5: true } table)
            return false;

        var matches = new List<Expr>(1);
        var remaining = new List<Expr>();
        SplitAndConjuncts(where, matches, remaining, expr =>
            matches.Count == 0 && IsFtsMatchForCursor(expr, cursor, table, ctx));
        if (matches.Count == 0)
            return false;

        query = matches[0].Args![1];
        residual = CombineAndConjuncts(remaining);
        return true;
    }

    private static bool IsFtsMatchForCursor(
        Expr expr,
        int cursor,
        TableInfo table,
        CompileContext ctx)
    {
        if (expr.Kind != ExprKind.Binary ||
            !string.Equals(expr.Name, "MATCH", StringComparison.OrdinalIgnoreCase) ||
            expr.Args?.Count != 2 ||
            expr.Args[0].Kind != ExprKind.Column)
        {
            return false;
        }

        var lhs = expr.Args[0];
        foreach (var (alias, candidate, candidateCursor) in ctx.Tables)
        {
            if (candidateCursor != cursor || !ReferenceEquals(candidate, table))
                continue;
            return string.Equals(candidate.Name, lhs.Name, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(alias, lhs.Name, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(candidate.Name, lhs.TableName, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static Expr? RemovePlannedAccessTerms(Expr? where, QueryPlan plan)
    {
        if (where == null || plan.UsedTerms.Count == 0)
            return where;

        var kept = new List<Expr>();
        RemovePlannedAccessTerms(where, plan.UsedTerms, kept);
        return CombineAndConjuncts(kept);
    }

    private static void RemovePlannedAccessTerms(Expr expr, List<WhereTerm> usedTerms, List<Expr> kept)
    {
        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expr.Args?.Count == 2)
        {
            RemovePlannedAccessTerms(expr.Args[0], usedTerms, kept);
            RemovePlannedAccessTerms(expr.Args[1], usedTerms, kept);
            return;
        }

        foreach (var term in usedTerms)
            if (ExprMatchesWhereTerm(expr, term))
                return;

        kept.Add(expr);
    }

    private static bool ExprMatchesWhereTerm(Expr expr, WhereTerm term)
    {
        if (expr.Kind != ExprKind.Binary || expr.Args?.Count != 2)
            return false;

        var op = expr.Name ?? "";
        if (string.Equals(op, term.Op, StringComparison.OrdinalIgnoreCase) &&
            ExprSideMatchesWhereTerm(expr.Args[0], term, matchColumn: true) &&
            ExprSideMatchesWhereTerm(expr.Args[1], term, matchColumn: false))
        {
            return true;
        }

        var flippedOp = QueryPlanningHelpers.FlipOp(op);
        return string.Equals(flippedOp, term.Op, StringComparison.OrdinalIgnoreCase) &&
               ExprSideMatchesWhereTerm(expr.Args[1], term, matchColumn: true) &&
               ExprSideMatchesWhereTerm(expr.Args[0], term, matchColumn: false);
    }

    private static bool ExprSideMatchesWhereTerm(Expr expr, WhereTerm term, bool matchColumn)
    {
        if (!matchColumn)
            return string.Equals(StatementSerializer.ExprToSql(expr),
                StatementSerializer.ExprToSql(term.ValueExpr),
                StringComparison.OrdinalIgnoreCase);

        if (term.ExprSql != null)
            return string.Equals(StatementSerializer.ExprToSql(expr), term.ExprSql, StringComparison.OrdinalIgnoreCase);

        if (expr.Kind == ExprKind.Column)
        {
            if (!string.Equals(expr.Name ?? "", term.ColName, StringComparison.OrdinalIgnoreCase))
                return false;
            return string.IsNullOrEmpty(term.TableAlias) ||
                   string.Equals(expr.TableName ?? "", term.TableAlias, StringComparison.OrdinalIgnoreCase);
        }

        if (expr.Kind == ExprKind.Rowid)
            return string.Equals(term.ColName, "rowid", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(term.ColName, "id", StringComparison.OrdinalIgnoreCase);

        return false;
    }

    private static bool ExprReferencesOnlyCursor(Expr expr, int cursor, CompileContext ctx)
    {
        bool sawReference = false;
        return ExprReferencesOnlyCursor(expr, cursor, ctx, ref sawReference) && sawReference;
    }

    private static bool ExprReferencesOnlyCursor(Expr? expr, int cursor, CompileContext ctx, ref bool sawReference)
    {
        if (expr == null)
            return true;

        if (expr.Kind == ExprKind.Subquery || expr.Kind == ExprKind.In_Select || expr.Kind == ExprKind.Exists)
            return false;

        if (expr.Kind == ExprKind.Column)
        {
            var (colCursor, _) = ctx.ResolveColumn(expr.TableName, expr.Name ?? "");
            sawReference = true;
            return colCursor == cursor;
        }

        if (expr.Kind == ExprKind.Rowid)
        {
            if (expr.TableName == null)
                return false;
            var (rowidCursor, _) = ctx.ResolveColumn(expr.TableName, "rowid");
            sawReference = true;
            return rowidCursor == cursor;
        }

        if (!ExprReferencesOnlyCursor(expr.LeftExpr, cursor, ctx, ref sawReference))
            return false;
        if (expr.Args != null)
            foreach (var arg in expr.Args)
                if (!ExprReferencesOnlyCursor(arg, cursor, ctx, ref sawReference))
                    return false;
        return true;
    }
}
