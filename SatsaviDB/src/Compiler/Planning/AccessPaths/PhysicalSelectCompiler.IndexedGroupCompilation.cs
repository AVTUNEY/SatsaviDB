using System;
using System.Collections.Generic;
using System.Linq;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static bool TryCompileIndexedCountGroupBy(
        Select sel,
        List<ResultColumn> resultExprs,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount)
    {
        if (sel.Distinct ||
            sel.Where != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            sel.GroupBy is not { Count: 1 } ||
            resultExprs.Count is not (2 or 3) ||
            ctx.Tables.Count != 1)
        {
            return false;
        }

        var groupExpr = sel.GroupBy[0];
        if (groupExpr.Kind != ExprKind.Column || groupExpr.Name == null)
            return false;

        int groupResultIndex = -1;
        int countResultIndex = -1;
        int sumResultIndex = -1;
        string? sumColumnName = null;
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind == ExprKind.Column &&
                string.Equals(expr.Name, groupExpr.Name, StringComparison.OrdinalIgnoreCase))
            {
                groupResultIndex = i;
            }
            else if (IsCountStarExpr(expr))
            {
                countResultIndex = i;
            }
            else if (TryGetSimpleSumColumn(expr, out var colName))
            {
                sumResultIndex = i;
                sumColumnName = colName;
            }
        }

        bool countOnly = resultExprs.Count == 2 && groupResultIndex == 0 && countResultIndex == 1;
        bool countAndSum = resultExprs.Count == 3 && groupResultIndex == 0 && countResultIndex == 1 &&
            sumResultIndex == 2 && sumColumnName != null;
        if (!countOnly && !countAndSum)
            return false;

        if (sel.Having != null && !CanEvaluateIndexedGroupHaving(sel.Having, groupExpr, resultExprs))
            return false;

        if (sel.OrderBy is { Count: > 0 })
        {
            if (countAndSum)
                return false;
            if (sel.OrderBy.Count != 1 || !sel.OrderBy[0].Desc || !IsCountStarExpr(sel.OrderBy[0].Expr))
                return false;
        }

        var table = ctx.Tables[0].Table;
        if (table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        IndexInfo? index = null;
        int sumIndexColumn = -1;
        foreach (var candidate in schema.IndexesForTable(table.Name))
        {
            if (candidate.WhereExpr != null ||
                candidate.Columns.Count == 0 ||
                (candidate.ColumnExprs.Count > 0 && candidate.ColumnExprs[0] != null))
            {
                continue;
            }

            if (string.Equals(candidate.Columns[0], groupExpr.Name, StringComparison.OrdinalIgnoreCase))
            {
                if (countAndSum)
                {
                    sumIndexColumn = -1;
                    for (int i = 1; i < candidate.Columns.Count; i++)
                    {
                        if (candidate.ColumnExprs.Count > i && candidate.ColumnExprs[i] != null)
                            continue;
                        if (string.Equals(candidate.Columns[i], sumColumnName, StringComparison.OrdinalIgnoreCase))
                        {
                            sumIndexColumn = i;
                            break;
                        }
                    }

                    if (sumIndexColumn < 0)
                        continue;
                }

                index = candidate;
                break;
            }
        }

        if (index == null)
            return false;

        int sorterCursor = cursorCount++;
        b.AllocCursor(sorterCursor + 1);
        b.AddOp4(Opcode.SorterOpen, sorterCursor, 1, 0,
            new P4Union { Ai = new[] { sel.OrderBy?[0].Desc == true ? 1 : 0 } }, P4Type.IntArray);

        int indexCursor = cursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, index.Name);

        int tempBase = ctx.AllocTemp(countAndSum ? 4 : 3);
        if (countAndSum)
            b.AddOp4Int(Opcode.GroupIndexCountSum, indexCursor, sorterCursor, tempBase, sumIndexColumn);
        else
            b.AddOp3(Opcode.GroupIndexCount, indexCursor, sorterCursor, tempBase);
        b.AddOp1(Opcode.SorterSort, sorterCursor);

        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, sorterCursor, endLabel);
        int loopTop = b.Vdbe.NOp;

        int resultColumnCount = countAndSum ? 3 : 2;
        int resultBase = ctx.AllocTemp(resultColumnCount);
        var havingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var havingExprMap = new Dictionary<Expr, int>();
        for (int i = 0; i < resultColumnCount; i++)
        {
            AddHavingResultMapping(havingMap, havingExprMap, resultExprs[i].Expression, resultBase + i);
            if (!string.IsNullOrEmpty(resultExprs[i].Alias))
                havingMap[resultExprs[i].Alias!] = resultBase + i;
        }
        if (groupExpr.Name != null)
            havingMap[groupExpr.Name] = resultBase + groupResultIndex;

        b.AddOp3(Opcode.SorterData, sorterCursor, resultBase, resultColumnCount);
        EmitHavingAndResult(sel, resultBase, resultColumnCount, endLabel, ctx, b, havingMap,
            -1, 0, -1, null, -1, -1, havingExprMap);
        b.AddOp2(Opcode.SorterNext, sorterCursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(resultColumnCount);
        for (int i = 0; i < resultColumnCount; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"column{i}");
        return true;
    }

    private static bool CanEvaluateIndexedGroupHaving(
        Expr expr,
        Expr groupExpr,
        List<ResultColumn> resultExprs)
    {
        switch (expr.Kind)
        {
            case ExprKind.Lit_Null:
            case ExprKind.Lit_Int:
            case ExprKind.Lit_Float:
            case ExprKind.Lit_String:
            case ExprKind.Lit_Blob:
                return true;

            case ExprKind.Column:
                if (expr.Name == null)
                    return false;
                if (groupExpr.Kind == ExprKind.Column &&
                    string.Equals(groupExpr.Name, expr.Name, StringComparison.OrdinalIgnoreCase))
                    return true;
                return resultExprs.Any(rc => rc.Expression?.Kind == ExprKind.Column &&
                                             string.Equals(rc.Expression.Name, expr.Name, StringComparison.OrdinalIgnoreCase));

            case ExprKind.Function:
                if (!IsCountStarExpr(expr) && !TryGetSimpleSumColumn(expr, out _))
                    return false;
                return resultExprs.Any(rc =>
                    string.Equals(StatementSerializer.ExprToSql(rc.Expression), StatementSerializer.ExprToSql(expr),
                        StringComparison.OrdinalIgnoreCase));

            case ExprKind.Unary:
                return expr.Args?.Count == 1 && CanEvaluateIndexedGroupHaving(expr.Args[0], groupExpr, resultExprs);

            case ExprKind.Binary:
                if (expr.Args == null || expr.Args.Count != 2)
                    return false;
                string op = expr.Name ?? "";
                if (!IsCoveredPredicateBinaryOp(op))
                    return false;
                return CanEvaluateIndexedGroupHaving(expr.Args[0], groupExpr, resultExprs) &&
                       CanEvaluateIndexedGroupHaving(expr.Args[1], groupExpr, resultExprs);

            default:
                return false;
        }
    }

    private static bool TryGetSimpleSumColumn(Expr? expr, out string? columnName)
    {
        columnName = null;
        if (expr?.Kind != ExprKind.Function ||
            !string.Equals(expr.Name, "sum", StringComparison.OrdinalIgnoreCase) ||
            expr.Over != null ||
            expr.Filter != null ||
            expr.Distinct ||
            expr.Args?.Count != 1 ||
            expr.Args[0].Kind != ExprKind.Column ||
            expr.Args[0].Name == null)
        {
            return false;
        }

        columnName = expr.Args[0].Name;
        return true;
    }

    private static bool IsCountStarExpr(Expr? expr)
    {
        return expr?.Kind == ExprKind.Function &&
            string.Equals(expr.Name, "count", StringComparison.OrdinalIgnoreCase) &&
            expr.Over == null &&
            expr.Filter == null &&
            !expr.Distinct &&
            expr.Args?.Count == 1 &&
            expr.Args[0].Kind == ExprKind.Star;
    }
}
