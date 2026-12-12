using System;
using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool IsRowidOrderedExpr(Expr expr, CompileContext ctx, TableInfo table)
    {
        if (expr.Kind == ExprKind.Rowid)
            return true;
        if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
            return false;

        var (_, _, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
        return colInfo != null && ReferenceEquals(colInfo, table.FindColumn(expr.Name)) && IsIntegerPrimaryKey(colInfo);
    }

    internal static List<WhereTerm> CollectWhereTerms(Expr? where) => QueryPlanningHelpers.CollectWhereTerms(where);
    internal static bool IsIntegerPrimaryKey(ColumnInfo col) => QueryPlanningHelpers.IsIntegerPrimaryKey(col);

    internal static QueryPlan SelectQueryPlan(
        List<WhereTerm> terms,
        string alias,
        TableInfo ti,
        DatabaseSchema schema,
        bool caseSensitiveLike = false,
        Expr? where = null)
        => AccessPathPlanner.Plan(terms, alias, ti, schema, caseSensitiveLike, ExactKeyTerms(where, ti, schema));

    private static List<WhereTerm>? ExactKeyTerms(Expr? where, TableInfo table, DatabaseSchema schema)
    {
        if (where == null)
            return null;
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.UsesCollatedOrder)
                return QueryPlanningHelpers.CollectExactKeyTerms(where);
        }
        return null;
    }

    private static string? IncrementString(string s)
    {
        if (s.Length == 0) return null;
        var chars = s.ToCharArray();
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i]++;
                return new string(chars, 0, i + 1);
            }
        }
        return null;
    }

    private static Expr? BuildJoinCondExpr(FromItem fi)
    {
        Expr? result = fi.JoinOn;
        if (fi.JoinUsing != null)
        {
            foreach (var col in fi.JoinUsing)
            {
                var lhs = new Expr { Kind = ExprKind.Column, Name = col };
                var rhs = new Expr { Kind = ExprKind.Column, Name = col };
                var eq = new Expr { Kind = ExprKind.Binary, Name = "=", Args = new List<Expr> { lhs, rhs } };
                result = result == null ? eq
                    : new Expr { Kind = ExprKind.Binary, Name = "AND", Args = new List<Expr> { result, eq } };
            }
        }
        return result;
    }

    internal static int ResolveCompoundOrderByCol(Expr obExpr, List<ResultColumn> cols)
    {
        if (obExpr.Kind == ExprKind.Lit_Int)
            return (int)obExpr.IntVal - 1;
        if (obExpr.Kind == ExprKind.Column)
        {
            for (int ci = 0; ci < cols.Count; ci++)
            {
                var rc = cols[ci];
                if (rc.Alias != null && string.Equals(rc.Alias, obExpr.Name, StringComparison.OrdinalIgnoreCase))
                    return ci;
                if (rc.Expression?.Kind == ExprKind.Column &&
                    string.Equals(rc.Expression.Name, obExpr.Name, StringComparison.OrdinalIgnoreCase))
                    return ci;
            }
        }
        return -1;
    }

    internal static bool IsBinaryColumnReference(Expr expr)
        => expr.Kind == ExprKind.Column &&
           !string.IsNullOrEmpty(expr.Name) &&
           expr.Collation == null;

    internal static bool TryUseIndexForSingleColumnOrder(
        IndexInfo index,
        List<OrderByItem>? orderBy,
        bool withTies,
        bool distinct,
        out bool reverseScan)
    {
        reverseScan = false;
        if (withTies || distinct)
            return false;
        if (orderBy == null || orderBy.Count != 1)
            return false;
        if (index.Columns.Count == 0)
            return false;
        if (index.ColumnExprs.Count > 0 && index.ColumnExprs[0] != null)
            return false;

        var expr = orderBy[0].Expr;
        if (!IsBinaryColumnReference(expr))
            return false;
        if (!string.Equals(index.Columns[0], expr.Name, StringComparison.OrdinalIgnoreCase))
            return false;

        bool indexDesc = index.Descending.Count > 0 && index.Descending[0];
        reverseScan = indexDesc != orderBy[0].Desc;
        return true;
    }

    internal static bool TryUseIndexForEqualityPrefixOrder(
        IndexInfo index,
        QueryPlan plan,
        List<OrderByItem>? orderBy,
        bool withTies,
        bool distinct,
        out bool reverseScan)
    {
        reverseScan = false;
        if (withTies || distinct || orderBy == null || orderBy.Count == 0)
            return false;
        if (plan.Type != QueryPlan.PlanType.IndexEquality || plan.IndexPrefixTerms == null)
            return false;

        int prefixCount = plan.IndexPrefixTerms.Count;
        if (prefixCount <= 0 || index.Columns.Count < prefixCount + orderBy.Count)
            return false;

        bool? reverse = null;
        for (int i = 0; i < orderBy.Count; i++)
        {
            var expr = orderBy[i].Expr;
            if (!IsBinaryColumnReference(expr))
                return false;

            int indexCol = prefixCount + i;
            if (index.ColumnExprs.Count > indexCol && index.ColumnExprs[indexCol] != null)
                return false;
            if (!string.Equals(index.Columns[indexCol], expr.Name, StringComparison.OrdinalIgnoreCase))
                return false;

            bool indexDesc = index.Descending.Count > indexCol && index.Descending[indexCol];
            bool columnNeedsReverse = indexDesc != orderBy[i].Desc;
            if (reverse == null)
                reverse = columnNeedsReverse;
            else if (reverse.Value != columnNeedsReverse)
                return false;
        }

        reverseScan = reverse == true;
        return true;
    }

    internal static bool TryOrderLiteralInValuesForIndexOrder(
        IndexInfo index,
        TableInfo table,
        List<OrderByItem>? orderBy,
        List<Expr>? inValues,
        bool withTies,
        bool distinct,
        out List<Expr>? orderedValues)
    {
        orderedValues = null;
        if (withTies || distinct || orderBy == null || inValues == null || inValues.Count == 0)
            return false;
        if (index.Columns.Count == 0 || (index.Descending.Count > 0 && index.Descending[0]) ||
            index.KeyCollation(0) != null)
            return false;
        if (orderBy.Count is < 1 or > 2)
            return false;

        var first = orderBy[0];
        if (first.Desc || !IsBinaryColumnReference(first.Expr))
            return false;
        if (!string.Equals(first.Expr.Name, index.Columns[0], StringComparison.OrdinalIgnoreCase))
            return false;

        if (orderBy.Count == 2)
        {
            if (index.Columns.Count != 1)
                return false;

            var second = orderBy[1];
            if (second.Desc || second.Expr.Kind != ExprKind.Column || second.Expr.Name == null)
                return false;
            int secondColIdx = table.ColumnIndex(second.Expr.Name);
            bool rowidOrder = string.Equals(second.Expr.Name, "rowid", StringComparison.OrdinalIgnoreCase)
                || (table.PkColumnIndex >= 0 &&
                    string.Equals(second.Expr.Name, table.Columns[table.PkColumnIndex].Name, StringComparison.OrdinalIgnoreCase))
                || (secondColIdx >= 0 && table.Columns[secondColIdx].PrimaryKey);
            if (!rowidOrder)
                return false;
        }

        foreach (var value in inValues)
        {
            if (value.Kind is not (ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String))
                return false;
        }

        orderedValues = inValues
            .OrderBy(v => v, LiteralExprComparer.Instance)
            .ToList();
        return true;
    }

    internal sealed class LiteralExprComparer : IComparer<Expr>
    {
        internal static readonly LiteralExprComparer Instance = new();

        public int Compare(Expr? x, Expr? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x == null) return -1;
            if (y == null) return 1;

            bool xNum = x.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float;
            bool yNum = y.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float;
            if (xNum && yNum)
            {
                if (x.Kind == ExprKind.Lit_Int && y.Kind == ExprKind.Lit_Int)
                    return x.IntVal.CompareTo(y.IntVal);
                if (x.Kind == ExprKind.Lit_Int)
                    return Execution.VdbeMem.CompareIntegerToReal(x.IntVal, y.FloatVal);
                if (y.Kind == ExprKind.Lit_Int)
                    return -Execution.VdbeMem.CompareIntegerToReal(y.IntVal, x.FloatVal);
                return x.FloatVal.CompareTo(y.FloatVal);
            }

            if (x.Kind == ExprKind.Lit_String && y.Kind == ExprKind.Lit_String)
                return string.CompareOrdinal(x.StrVal, y.StrVal);

            return x.Kind.CompareTo(y.Kind);
        }
    }
}
