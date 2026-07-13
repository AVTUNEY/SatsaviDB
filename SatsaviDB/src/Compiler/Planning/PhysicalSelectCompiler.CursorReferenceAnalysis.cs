using System.Collections.Generic;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static bool InnerCursorRefsRequireOnlyRowid(
        Select sel,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        int innerCursor,
        CompileContext ctx)
    {
        if (ExprRefsCursor(sel.Where, innerCursor, ctx))
            return false;
        if (sel.GroupBy != null)
            foreach (var groupExpr in sel.GroupBy)
                if (ExprRefsCursor(groupExpr, innerCursor, ctx))
                    return false;

        foreach (var (ci, _) in nonAggInfoList)
            if (ExprRefsCursor(resultExprs[ci].Expression, innerCursor, ctx))
                return false;

        foreach (var (ci, _, _, star, _) in aggInfoList)
        {
            if (star)
                continue;
            var args = resultExprs[ci].Expression?.Args;
            if (args == null)
                continue;
            foreach (var arg in args)
                if (!ExprRefsCursorOnlyAsRowid(arg, innerCursor, ctx))
                    return false;
        }

        return true;
    }

    private static bool InnerCursorUnusedAfterPlanning(
        Expr? where,
        List<Expr>? groupBy,
        Expr? having,
        List<OrderByItem>? orderBy,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        int innerCursor,
        CompileContext ctx)
    {
        if (ExprRefsCursor(where, innerCursor, ctx))
            return false;
        if (groupBy != null)
            foreach (var groupExpr in groupBy)
                if (ExprRefsCursor(groupExpr, innerCursor, ctx))
                    return false;
        if (ExprRefsCursor(having, innerCursor, ctx))
            return false;
        if (orderBy != null)
            foreach (var item in orderBy)
                if (ExprRefsCursor(item.Expr, innerCursor, ctx))
                    return false;

        foreach (var (ci, _) in nonAggInfoList)
            if (ExprRefsCursor(resultExprs[ci].Expression, innerCursor, ctx))
                return false;

        foreach (var (ci, _, _, star, _) in aggInfoList)
        {
            if (star)
                continue;
            var args = resultExprs[ci].Expression?.Args;
            if (args == null)
                continue;
            foreach (var arg in args)
                if (ExprRefsCursor(arg, innerCursor, ctx))
                    return false;
            if (ExprRefsCursor(resultExprs[ci].Expression?.Filter, innerCursor, ctx))
                return false;
        }

        return true;
    }

    private static bool ExprRefsCursorOnlyAsRowid(Expr? expr, int cursor, CompileContext ctx)
    {
        if (expr == null)
            return true;
        if (expr.Kind == ExprKind.Column || expr.Kind == ExprKind.Rowid)
            return !ExprRefsCursor(expr, cursor, ctx) || ExprIsCursorRowid(expr, cursor, ctx);
        if (expr.Args == null)
            return true;
        foreach (var arg in expr.Args)
            if (!ExprRefsCursorOnlyAsRowid(arg, cursor, ctx))
                return false;
        return true;
    }

    private static bool ExprIsCursorRowid(Expr? expr, int cursor, CompileContext ctx)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Rowid)
        {
            if (expr.TableName == null)
                return false;
            var (rowidCursor, _) = ctx.ResolveColumn(expr.TableName, "rowid");
            return rowidCursor == cursor;
        }
        if (expr.Kind != ExprKind.Column)
            return false;

        var (colCursor, _, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
        return colCursor == cursor && colInfo != null && IsIntegerPrimaryKey(colInfo);
    }

    private static bool ExprRefsCursor(Expr? expr, int cursor, CompileContext ctx)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Column)
        {
            var (colCursor, _) = ctx.ResolveColumn(expr.TableName, expr.Name ?? "");
            return colCursor == cursor;
        }
        if (expr.Kind == ExprKind.Rowid)
        {
            if (expr.TableName == null)
                return false;
            var (rowidCursor, _) = ctx.ResolveColumn(expr.TableName, "rowid");
            return rowidCursor == cursor;
        }
        if (expr.Args == null)
            return false;
        foreach (var arg in expr.Args)
            if (ExprRefsCursor(arg, cursor, ctx))
                return true;
        return false;
    }

    private static bool ExprRefsPriorIndexProbe(
        Expr? expr,
        int tableIndex,
        List<(int cursor, int endLabel)> cursorMap,
        IndexJoinProbe?[] indexProbe,
        CompileContext ctx)
    {
        if (expr == null)
            return false;
        for (int i = 1; i < tableIndex && i < cursorMap.Count && i < indexProbe.Length; i++)
            if (indexProbe[i] != null && ExprRefsCursor(expr, cursorMap[i].cursor, ctx))
                return true;
        return false;
    }

    private static bool IndexProbeRefsPriorIndexProbe(
        IndexJoinProbe probe,
        int tableIndex,
        List<(int cursor, int endLabel)> cursorMap,
        IndexJoinProbe?[] indexProbe,
        CompileContext ctx)
    {
        if (ExprRefsPriorIndexProbe(probe.OuterKeyExpr, tableIndex, cursorMap, indexProbe, ctx))
            return true;
        if (probe.OuterKeyExprs == null)
            return false;
        foreach (var expr in probe.OuterKeyExprs)
            if (ExprRefsPriorIndexProbe(expr, tableIndex, cursorMap, indexProbe, ctx))
                return true;
        return false;
    }
}
