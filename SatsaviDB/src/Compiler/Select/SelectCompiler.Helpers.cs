using System;
using System.Collections.Generic;
using System.Text;
using SatsaviDB.Functions;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;
using VdbeType = SatsaviDB.Vdbe.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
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
    private static bool IsLiteralOrParam(Expr e) => QueryPlanningHelpers.IsLiteralOrParam(e);
    internal static bool IsIntegerPrimaryKey(ColumnInfo col) => QueryPlanningHelpers.IsIntegerPrimaryKey(col);
    private static bool ExprRefsOnlyOuterCursors(Expr? e, int innerCursor, CompileContext ctx) => QueryPlanningHelpers.ExprRefsOnlyOuterCursors(e, innerCursor, ctx);
    private static Expr? TryGetRowidJoinProbe(Expr? joinOn, int innerCursor, TableInfo? innerTable, CompileContext ctx) => QueryPlanningHelpers.TryGetRowidJoinProbe(joinOn, innerCursor, innerTable, ctx);

    internal static WhereTerm? TryExtractOrAsInList(Expr? where)
    {
        if (where == null) return null;
        var leaves = new List<Expr>();
        CollectOrLeaves(where, leaves);
        if (leaves.Count < 2) return null;

        string? colName = null;
        string tableAlias = "";
        var values = new List<Expr>();
        foreach (var leaf in leaves)
        {
            if (leaf.Kind != ExprKind.Binary || leaf.Name != "=") return null;
            var lhs2 = leaf.Args?.Count > 0 ? leaf.Args[0] : null;
            var rhs2 = leaf.Args?.Count > 1 ? leaf.Args[1] : null;
            if (lhs2 == null || rhs2 == null) return null;

            Expr colExpr; Expr valExpr;
            if (lhs2.Kind == ExprKind.Column && IsLiteralOrParam(rhs2)) { colExpr = lhs2; valExpr = rhs2; }
            else if (rhs2.Kind == ExprKind.Column && IsLiteralOrParam(lhs2)) { colExpr = rhs2; valExpr = lhs2; }
            else return null;

            var cname = colExpr.Name ?? "";
            var calias = colExpr.TableName ?? "";
            if (colName == null) { colName = cname; tableAlias = calias; }
            else if (!string.Equals(colName, cname, StringComparison.OrdinalIgnoreCase)
                  || !string.Equals(tableAlias, calias, StringComparison.OrdinalIgnoreCase)) return null;
            values.Add(valExpr);
        }
        if (colName == null || values.Count < 2) return null;

        var colRef = new Expr { Kind = ExprKind.Column, Name = colName, TableName = tableAlias == "" ? null : tableAlias };
        var inArgs = new List<Expr> { colRef };
        inArgs.AddRange(values);
        var inExpr = new Expr { Kind = ExprKind.In_List, Args = inArgs };
        return new WhereTerm { ColName = colName, TableAlias = tableAlias, Op = "IN", ValueExpr = inExpr };
    }

    private static void CollectOrLeaves(Expr e, List<Expr> result)
    {
        if (e.Kind == ExprKind.Binary && string.Equals(e.Name, "OR", StringComparison.OrdinalIgnoreCase))
        {
            if (e.Args?.Count > 0) CollectOrLeaves(e.Args[0], result);
            if (e.Args?.Count > 1) CollectOrLeaves(e.Args[1], result);
        }
        else
        {
            result.Add(e);
        }
    }




    private static IndexJoinProbe? TryGetIndexJoinProbe(
        Expr? joinOn, int innerCursor, TableInfo? innerTable,
        CompileContext ctx, DatabaseSchema schema)
    {
        if (joinOn == null) return null;
        if (innerTable == null) return null;
        if (innerTable.RootPage <= 0) return null;
        if (innerTable.IsFts5 || innerTable.IsRTree || innerTable.IsFts5Vocab) return null;

        var conjuncts = new List<Expr>();
        void Flatten(Expr e)
        {
            if (e.Kind == ExprKind.Binary && string.Equals(e.Name, "AND", StringComparison.OrdinalIgnoreCase)
                && e.Args != null && e.Args.Count == 2)
            {
                Flatten(e.Args[0]);
                Flatten(e.Args[1]);
            }
            else conjuncts.Add(e);
        }
        Flatten(joinOn);

        bool TryInnerCol(Expr e, out string? colName)
        {
            colName = null;
            if (e.Kind != ExprKind.Column) return false;
            var (cur, _, ci) = ctx.ResolveColumnFull(e.TableName, e.Name ?? "");
            if (cur != innerCursor) return false;
            if (ci == null) return false;
            if (IsIntegerPrimaryKey(ci)) return false;
            colName = ci.Name;
            return true;
        }


        var eqMap = new Dictionary<string, (int ConjunctIdx, Expr OuterExpr)>(StringComparer.OrdinalIgnoreCase);
        var usedConjuncts = new HashSet<int>();

        for (int ci = 0; ci < conjuncts.Count; ci++)
        {
            var cj = conjuncts[ci];
            if (cj.Kind != ExprKind.Binary || cj.Name != "="
                || cj.Args == null || cj.Args.Count != 2) continue;

            var L = cj.Args[0];
            var R = cj.Args[1];
            string? innerColName;
            Expr? outerExpr = null;
            if (TryInnerCol(L, out innerColName) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx))
                outerExpr = R;
            else if (TryInnerCol(R, out innerColName) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx))
                outerExpr = L;
            else
                continue;

            eqMap[innerColName!] = (ci, outerExpr);
        }

        if (eqMap.Count == 0) return null;


        IndexJoinProbe? bestProbe = null;
        int bestMatchCount = 0;

        foreach (var idx in schema.IndexesForTable(innerTable.Name))
        {
            if (idx.Columns.Count == 0) continue;
            if (idx.WhereExpr != null) continue;
            if (idx.ColumnExprs.Count > 0 && idx.ColumnExprs[0] != null) continue;


            int matchCount = 0;
            var matchedConjuncts = new List<int>();
            var matchedExprs = new List<Expr>();

            for (int i = 0; i < idx.Columns.Count; i++)
            {
                if (eqMap.TryGetValue(idx.Columns[i], out var entry))
                {
                    var (conjIdx, outerExpr) = entry;
                    matchCount++;
                    matchedConjuncts.Add(conjIdx);
                    matchedExprs.Add(outerExpr);
                }
                else
                {
                    break;
                }
            }

            if (matchCount > 0 && matchCount > bestMatchCount)
            {

                Expr? residual = null;
                for (int rj = 0; rj < conjuncts.Count; rj++)
                {
                    if (!matchedConjuncts.Contains(rj))
                    {
                        var cc = conjuncts[rj];
                        residual = residual == null ? cc : new Expr
                        {
                            Kind = ExprKind.Binary,
                            Name = "AND",
                            Args = new List<Expr> { residual, cc }
                        };
                    }
                }

                bestProbe = new IndexJoinProbe
                {
                    IndexName = idx.Name,
                    OuterKeyExpr = matchedExprs[0],
                    OuterKeyExprs = matchedExprs,
                    KeyColumnCount = matchCount,
                    Residual = residual
                };
                bestMatchCount = matchCount;
            }
        }

        return bestProbe;
    }

    private static (Expr InnerKey, Expr OuterKey)? TryGetHashJoinKey(
        Expr? joinOn, int innerCursor, CompileContext ctx)
    {
        if (joinOn == null) return null;

        var conjuncts = new List<Expr>();
        void Flatten(Expr e)
        {
            if (e.Kind == ExprKind.Binary && string.Equals(e.Name, "AND", StringComparison.OrdinalIgnoreCase)
                && e.Args != null && e.Args.Count == 2)
            { Flatten(e.Args[0]); Flatten(e.Args[1]); }
            else conjuncts.Add(e);
        }
        Flatten(joinOn);

        bool TryInnerCol(Expr e, out Expr? col)
        {
            col = null;
            if (e.Kind != ExprKind.Column) return false;
            var (cur, _, ci) = ctx.ResolveColumnFull(e.TableName, e.Name ?? "");
            if (cur != innerCursor) return false;
            if (ci == null) return false;
            if (IsIntegerPrimaryKey(ci)) return false; // rowid probe is better
            col = e;
            return true;
        }

        foreach (var cj in conjuncts)
        {
            if (cj.Kind != ExprKind.Binary || cj.Name != "="
                || cj.Args == null || cj.Args.Count != 2) continue;
            var L = cj.Args[0];
            var R = cj.Args[1];
            if (TryInnerCol(L, out var innerExpr) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx))
                return (innerExpr!, R);
            if (TryInnerCol(R, out innerExpr) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx))
                return (innerExpr!, L);
        }
        return null;
    }

    private static bool ShouldUseRowidPayloadCache(IndexInfo? innerIndex)
        => innerIndex?.Statistics?.RowCount is > 0 and <= 512;

    private static bool ShouldUseRowidPayloadCache(TableInfo? innerTable)
        => innerTable != null &&
           GlobalConfig.Instance.Statistics.GetTableStatistics(innerTable.Name)?.RowCount is > 0 and <= 512;

    private static ushort RowidPayloadCacheMode(TableInfo? innerTable, IndexInfo? innerIndex = null)
        => ShouldUseRowidPayloadCache(innerTable) || ShouldUseRowidPayloadCache(innerIndex)
            ? NotExistsPayloadCache
            : NotExistsPayloadCacheOnRepeat;

    private static void SeedRowidColumnCache(
        Dictionary<(int Cursor, int Column), int> columnRegs,
        TableInfo? table,
        int cursor,
        int rowidReg)
    {
        if (table == null || rowidReg < 0)
            return;

        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (IsIntegerPrimaryKey(table.Columns[i]))
            {
                columnRegs[(cursor, i)] = rowidReg;
                return;
            }
        }
    }

    private static bool TryGetSimpleColumnIndex(
        Expr? expr,
        int cursor,
        TableInfo? table,
        CompileContext ctx,
        out int columnIndex)
    {
        columnIndex = -1;
        if (expr?.Kind != ExprKind.Column || expr.Name == null || table == null)
            return false;

        var (resolvedCursor, _, column) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
        if (resolvedCursor != cursor || column == null)
            return false;

        columnIndex = table.Columns.IndexOf(column);
        return columnIndex >= 0;
    }

    private static bool TryGetFastRowidJoinSumColumns(
        List<ResultColumn> resultExprs,
        Expr? rowidProbeExpr,
        int outerCursor,
        TableInfo? outerTable,
        int innerCursor,
        Expr? lateWhere,
        Expr? having,
        List<(int ColIndex, string Func, int NArg, bool Star, int Slot)> aggInfoList,
        int nonAggCount,
        CompileContext ctx,
        out int joinColumn,
        out int sumColumn)
    {
        joinColumn = -1;
        sumColumn = -1;
        if (lateWhere != null || having != null || resultExprs.Count != 1 ||
            aggInfoList.Count != 1 || nonAggCount != 0)
            return false;

        var (resultColumn, funcName, nArg, star, _) = aggInfoList[0];
        if (resultColumn != 0 || star || nArg != 1 ||
            !string.Equals(funcName, "sum", StringComparison.OrdinalIgnoreCase))
            return false;

        var sumExpr = resultExprs[0].Expression;
        if (sumExpr?.Args == null || sumExpr.Args.Count != 1 || sumExpr.Filter != null)
            return false;

        if (!TryGetSimpleColumnIndex(rowidProbeExpr, outerCursor, outerTable, ctx, out joinColumn))
            return false;
        if (!TryGetSimpleColumnIndex(sumExpr.Args[0], outerCursor, outerTable, ctx, out sumColumn))
            return false;

        return joinColumn != sumColumn || joinColumn >= 0;
    }

    private static bool TryGetFastRowidJoinGroupLabelCountSumColumns(
        List<ResultColumn> resultExprs,
        List<Expr>? groupBy,
        Expr? rowidProbeExpr,
        int outerCursor,
        TableInfo? outerTable,
        int innerCursor,
        TableInfo? innerTable,
        Expr? lateWhere,
        Expr? having,
        List<(int ColIndex, string Func, int NArg, bool Star, int Slot)> aggInfoList,
        int nonAggCount,
        CompileContext ctx,
        out int joinColumn,
        out int sumColumn,
        out int labelColumn)
    {
        joinColumn = -1;
        sumColumn = -1;
        labelColumn = -1;

        if (lateWhere != null ||
            having != null ||
            resultExprs.Count != 3 ||
            groupBy == null ||
            groupBy.Count != 1 ||
            aggInfoList.Count != 2 ||
            nonAggCount != 1)
        {
            return false;
        }

        var groupResultExpr = resultExprs[0].Expression;
        if (groupResultExpr?.Kind != ExprKind.Column ||
            groupBy[0].Kind != ExprKind.Column ||
            !string.Equals(groupResultExpr.Name, groupBy[0].Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool hasCount = false;
        bool hasSum = false;
        foreach (var (resultColumn, funcName, nArg, star, _) in aggInfoList)
        {
            if (resultColumn == 1 &&
                star &&
                nArg == 0 &&
                string.Equals(funcName, "count", StringComparison.OrdinalIgnoreCase))
            {
                hasCount = true;
                continue;
            }

            if (resultColumn == 2 &&
                !star &&
                nArg == 1 &&
                string.Equals(funcName, "sum", StringComparison.OrdinalIgnoreCase))
            {
                var sumExpr = resultExprs[2].Expression;
                if (sumExpr?.Args == null || sumExpr.Args.Count != 1 || sumExpr.Filter != null)
                    return false;
                if (!TryGetSimpleColumnIndex(sumExpr.Args[0], outerCursor, outerTable, ctx, out sumColumn))
                    return false;
                hasSum = true;
                continue;
            }

            return false;
        }

        if (!hasCount || !hasSum)
            return false;

        if (!TryGetSimpleColumnIndex(rowidProbeExpr, outerCursor, outerTable, ctx, out joinColumn))
            return false;
        if (!TryGetSimpleColumnIndex(groupBy[0], innerCursor, innerTable, ctx, out labelColumn))
            return false;

        return true;
    }

    internal static QueryPlan SelectQueryPlan(
        List<WhereTerm> terms,
        string alias,
        TableInfo ti,
        DatabaseSchema schema,
        bool caseSensitiveLike = false)
        => AccessPathPlanner.Plan(terms, alias, ti, schema, caseSensitiveLike);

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
        if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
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
            if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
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
        if (index.Columns.Count == 0 || (index.Descending.Count > 0 && index.Descending[0]))
            return false;
        if (orderBy.Count is < 1 or > 2)
            return false;

        var first = orderBy[0];
        if (first.Desc || first.Expr.Kind != ExprKind.Column || first.Expr.Name == null)
            return false;
        if (!string.Equals(first.Expr.Name, index.Columns[0], StringComparison.OrdinalIgnoreCase))
            return false;

        if (orderBy.Count == 2)
        {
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

    private sealed class LiteralExprComparer : IComparer<Expr>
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
                double xd = x.Kind == ExprKind.Lit_Int ? x.IntVal : x.FloatVal;
                double yd = y.Kind == ExprKind.Lit_Int ? y.IntVal : y.FloatVal;
                return xd.CompareTo(yd);
            }

            if (x.Kind == ExprKind.Lit_String && y.Kind == ExprKind.Lit_String)
                return string.CompareOrdinal(x.StrVal, y.StrVal);

            return x.Kind.CompareTo(y.Kind);
        }
    }

}
