using System;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool DistinctOrderByMatchesProjection(List<OrderByItem>? orderBy, List<ResultColumn> resultExprs)
    {
        if (orderBy == null || orderBy.Count != resultExprs.Count)
            return false;

        for (int i = 0; i < orderBy.Count; i++)
        {
            if (orderBy[i].Desc)
                return false;

            var orderExpr = orderBy[i].Expr;
            var resultExpr = resultExprs[i].Expression;
            if (orderExpr.Kind != ExprKind.Column ||
                resultExpr?.Kind != ExprKind.Column ||
                !SqlIdentifier.Equals(orderExpr.Name, resultExpr.Name) ||
                !SqlIdentifier.Equals(orderExpr.TableName, resultExpr.TableName))
            {
                return false;
            }
        }

        return true;
    }

    private static IEnumerable<Expr?> IndexProbeCacheExpressions(
        List<ResultColumn> resultExprs,
        List<OrderByItem>? orderBy,
        Expr? where,
        Expr? residual,
        Expr? having,
        Expr?[] joinOnConds,
        int tableIndex,
        List<Expr>? groupBy = null)
    {
        foreach (var resultExpr in resultExprs)
            yield return resultExpr.Expression;
        if (orderBy != null)
            foreach (var item in orderBy)
                yield return item.Expr;
        if (groupBy != null)
            foreach (var item in groupBy)
                yield return item;
        yield return where;
        yield return residual;
        yield return having;
        for (int i = tableIndex + 1; i < joinOnConds.Length; i++)
            yield return joinOnConds[i];
    }

    private static bool ReadsTable(List<FromItem> froms, string tableName)
    {
        foreach (var f in froms)
            if (SqlIdentifier.Equals(f.TableName, tableName))
                return true;
        return false;
    }

    private static bool TryGetOrderByColumnProduct(
        Select sel,
        CompileContext ctx,
        out int cursor,
        out int leftCol,
        out int rightCol)
    {
        cursor = -1;
        leftCol = -1;
        rightCol = -1;

        if (sel.OrderBy == null || sel.OrderBy.Count != 1)
            return false;
        if (sel.From.Count != 1)
            return false;

        var from = sel.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            ctx.Schema.FindTable(from.TableName, from.SchemaName ?? "main") == null)
        {
            return false;
        }

        var expr = sel.OrderBy[0].Expr;
        if (expr.Kind != ExprKind.Binary ||
            !string.Equals(expr.Name, "*", StringComparison.Ordinal) ||
            expr.Args == null ||
            expr.Args.Count != 2 ||
            expr.Args[0].Kind != ExprKind.Column ||
            expr.Args[1].Kind != ExprKind.Column)
        {
            return false;
        }

        var (leftCursor, resolvedLeftCol, leftInfo) = ctx.ResolveColumnFull(expr.Args[0].TableName, expr.Args[0].Name ?? "");
        var (rightCursor, resolvedRightCol, rightInfo) = ctx.ResolveColumnFull(expr.Args[1].TableName, expr.Args[1].Name ?? "");
        if (leftInfo == null ||
            rightInfo == null ||
            leftCursor != rightCursor ||
            resolvedLeftCol < 0 ||
            resolvedRightCol < 0 ||
            leftInfo.IsGenerated ||
            rightInfo.IsGenerated ||
            QueryPlanningHelpers.IsIntegerPrimaryKey(leftInfo) ||
            QueryPlanningHelpers.IsIntegerPrimaryKey(rightInfo) ||
            !IsNumericColumn(leftInfo) ||
            !IsNumericColumn(rightInfo))
        {
            return false;
        }

        cursor = leftCursor;
        leftCol = resolvedLeftCol;
        rightCol = resolvedRightCol;
        return true;
    }

    private static bool IsNumericColumn(ColumnInfo col)
    {
        string type = (col.TypeName ?? "").Trim();
        return type.StartsWith("INT", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("REAL", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("DOUBLE", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("FLOAT", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("NUM", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("DEC", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasUntrackedConjunct(Expr expression)
    {
        if (expression.Kind == ExprKind.Binary && SqlIdentifier.Equals(expression.Name, "AND"))
            return HasUntrackedConjunct(expression.Args![0]) || HasUntrackedConjunct(expression.Args[1]);
        return QueryPlanningHelpers.CollectWhereTerms(expression).Count == 0;
    }

    internal static void MarkUntrackedResidualIfNeeded(Expr? where, QueryPlan plan)
    {
        var residualWhere = RemovePlannedAccessTerms(where, plan);
        if (residualWhere != null && (plan.RemainingTerms.Count == 0 || HasUntrackedConjunct(residualWhere)))
            AddResidualMarker(residualWhere, plan);
    }

    internal static void MarkUntrackedConjuncts(Expr? where, QueryPlan plan)
    {
        var residualWhere = RemovePlannedAccessTerms(where, plan);
        if (residualWhere != null && HasUntrackedConjunct(residualWhere))
            AddResidualMarker(residualWhere, plan);
    }

    private static void AddResidualMarker(Expr residualWhere, QueryPlan plan)
        => plan.RemainingTerms.Add(new WhereTerm
        {
            ExprSql = StatementSerializer.ExprToSql(residualWhere),
            ValueExpr = residualWhere,
        });
}
