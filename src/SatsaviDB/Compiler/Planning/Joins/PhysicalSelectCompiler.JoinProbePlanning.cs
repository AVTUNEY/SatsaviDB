using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure.Caching;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalSelectCompiler
{
    private static bool IsLiteralOrParam(Expr e) => QueryPlanningHelpers.IsLiteralOrParam(e);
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
        var inArgs = new List<Expr>(values.Count + 1) { colRef };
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

        var eqMap = new Dictionary<string, (int ConjunctIdx, Expr OuterExpr, Affinity KeyAffinity)>(StringComparer.OrdinalIgnoreCase);

        for (int ci = 0; ci < conjuncts.Count; ci++)
        {
            var cj = conjuncts[ci];
            if (cj.Kind != ExprKind.Binary || cj.Name != "="
                || cj.Args == null || cj.Args.Count != 2) continue;

            var L = cj.Args[0];
            var R = cj.Args[1];
            if (ExprCompiler.ComparisonCollation(L, R, ctx) != null) continue;
            string? innerColName;
            Expr? outerExpr = null;
            Expr innerExpr;
            if (TryInnerCol(L, out innerColName) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx))
                (innerExpr, outerExpr) = (L, R);
            else if (TryInnerCol(R, out innerColName) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx))
                (innerExpr, outerExpr) = (R, L);
            else
                continue;
            var innerColumn = ctx.ResolveColumnFull(innerExpr.TableName, innerExpr.Name ?? "").colInfo;
            if (innerColumn == null || !ExprCompiler.IndexColumnServesComparison(innerColumn, outerExpr, ctx))
                continue;

            eqMap[innerColName!] = (ci, outerExpr, ExprCompiler.ProbeKeyAffinity(innerColumn, outerExpr, ctx));
        }

        if (eqMap.Count == 0) return null;

        IndexJoinProbe? bestProbe = null;
        int bestMatchCount = 0;

        foreach (var idx in schema.IndexesForTable(innerTable))
        {
            if (idx.HasCollatedKeyColumns) continue;
            if (idx.Columns.Count == 0) continue;
            if (idx.WhereExpr != null) continue;
            if (idx.ColumnExprs.Count > 0 && idx.ColumnExprs[0] != null) continue;

            int matchCount = 0;
            var matchedConjuncts = new List<int>();
            var matchedExprs = new List<Expr>();
            var matchedAffinities = new List<Affinity>();

            for (int i = 0; i < idx.Columns.Count; i++)
            {
                if (eqMap.TryGetValue(idx.Columns[i], out var entry))
                {
                    var (conjIdx, outerExpr, keyAffinity) = entry;
                    matchCount++;
                    matchedConjuncts.Add(conjIdx);
                    matchedExprs.Add(outerExpr);
                    matchedAffinities.Add(keyAffinity);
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
                    KeyAffinities = matchedAffinities,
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
            if (IsIntegerPrimaryKey(ci)) return false;
            col = e;
            return true;
        }

        foreach (var cj in conjuncts)
        {
            if (cj.Kind != ExprKind.Binary || cj.Name != "="
                || cj.Args == null || cj.Args.Count != 2 || IsFtsMatchTerm(cj, ctx)) continue;
            var L = cj.Args[0];
            var R = cj.Args[1];
            if (ExprCompiler.ComparisonCollation(L, R, ctx) != null) continue;
            if (TryInnerCol(L, out var innerExpr) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx) &&
                HashKeyNeedsNoConversion(innerExpr!, R, ctx))
                return (innerExpr!, R);
            if (TryInnerCol(R, out innerExpr) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx) &&
                HashKeyNeedsNoConversion(innerExpr!, L, ctx))
                return (innerExpr!, L);
        }
        return null;
    }

    private static bool IsFtsMatchTerm(Expr term, CompileContext ctx)
    {
        foreach (var (alias, table, _) in ctx.Tables)
        {
            if (table.IsFts5 && FtsMatchTarget.IsMatchTerm(term, alias, table, out _))
                return true;
        }

        return false;
    }

    private static bool HashKeyNeedsNoConversion(Expr innerColumn, Expr outerKey, CompileContext ctx)
    {
        var column = ctx.ResolveColumnFull(innerColumn.TableName, innerColumn.Name ?? "").colInfo;
        return column != null && ExprCompiler.ProbeKeyNeedsNoConversion(column, outerKey, ctx);
    }

    private static bool ShouldUseRowidPayloadCache(IndexInfo? innerIndex)
        => innerIndex?.Statistics?.RowCount is > 0 and <= 512;

    private static bool ShouldUseRowidPayloadCache(TableInfo? innerTable)
        => innerTable != null &&
           innerTable.Statistics?.RowCount is > 0 and <= 512;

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
}
