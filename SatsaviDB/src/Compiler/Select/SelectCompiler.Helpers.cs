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
    private sealed class CaseBucket
    {
        public string Label = "";
        public int CountReg;
    }

    private static bool TryCompileThreeBucketCaseCount(
        Select sel,
        List<ResultColumn> resultExprs,
        DatabaseSchema schema,
        CompileContext ctx,
        VdbeBuilder b,
        ref int cursorCount,
        List<(int cursor, int endLabel)> cursorMap)
    {
        if (sel.Distinct ||
            sel.Where != null ||
            sel.Having != null ||
            sel.Limit != null ||
            sel.Offset != null ||
            sel.WithTies ||
            sel.From.Count != 1 ||
            cursorMap.Count != 1 ||
            ctx.Tables.Count != 1 ||
            resultExprs.Count != 2 ||
            sel.GroupBy is not { Count: 1 } ||
            sel.OrderBy is not { Count: 1 } ||
            sel.OrderBy[0].Desc)
            return false;

        int caseIndex = -1;
        int countIndex = -1;
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (TryGetThreeBucketCase(expr, ctx.Tables[0].Table, out _, out _, out _, out _, out _, out _))
            {
                if (caseIndex >= 0)
                    return false;
                caseIndex = i;
                continue;
            }

            if (IsCountStar(expr))
            {
                if (countIndex >= 0)
                    return false;
                countIndex = i;
                continue;
            }

            return false;
        }

        if (caseIndex < 0 || countIndex < 0)
            return false;

        var caseExpr = resultExprs[caseIndex].Expression;
        if (!TryGetThreeBucketCase(caseExpr, ctx.Tables[0].Table,
                out int columnIndex, out long firstCut, out long secondCut,
                out string firstLabel, out string secondLabel, out string elseLabel))
            return false;

        string caseSql = StatementSerializer.ExprToSql(caseExpr);
        if (!string.Equals(StatementSerializer.ExprToSql(sel.GroupBy[0]), caseSql, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(StatementSerializer.ExprToSql(sel.OrderBy[0].Expr), caseSql, StringComparison.OrdinalIgnoreCase))
            return false;

        var table = ctx.Tables[0].Table;
        IndexInfo? countIndexInfo = null;
        foreach (var index in schema.IndexesForTable(table.Name))
        {
            if (index.WhereExpr == null &&
                index.Columns.Count == 1 &&
                (index.ColumnExprs.Count == 0 || index.ColumnExprs[0] == null) &&
                (index.Descending.Count == 0 || !index.Descending[0]) &&
                string.Equals(index.Columns[0], table.Columns[columnIndex].Name, StringComparison.OrdinalIgnoreCase))
            {
                countIndexInfo = index;
                break;
            }
        }

        if (countIndexInfo != null)
            return CompileThreeBucketCaseCountUsingIndex(
                resultExprs, b, ctx, ref cursorCount, countIndexInfo,
                firstCut, secondCut, firstLabel, secondLabel, elseLabel,
                caseIndex, countIndex);

        int cursor = cursorMap[0].cursor;
        int endLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, cursor, endLabel);

        int valueReg = ctx.AllocTemp();
        int firstCountReg = ctx.AllocTemp();
        int secondCountReg = ctx.AllocTemp();
        int elseCountReg = ctx.AllocTemp();
        b.AddOp2(Opcode.Integer, 0, firstCountReg);
        b.AddOp2(Opcode.Integer, 0, secondCountReg);
        b.AddOp2(Opcode.Integer, 0, elseCountReg);

        int loopTop = b.Vdbe.NOp;
        int firstBucketLabel = b.MakeLabel();
        int secondBucketLabel = b.MakeLabel();
        int advanceLabel = b.MakeLabel();

        b.AddOp3(Opcode.Column, cursor, columnIndex, valueReg);
        b.AddOp3(Opcode.LtInt, valueReg, firstBucketLabel, checked((int)firstCut));
        b.AddOp3(Opcode.LtInt, valueReg, secondBucketLabel, checked((int)secondCut));
        b.AddOp2(Opcode.AddImm, elseCountReg, 1);
        b.AddOp2(Opcode.Goto, 0, advanceLabel);
        b.ResolveLabel(firstBucketLabel);
        b.AddOp2(Opcode.AddImm, firstCountReg, 1);
        b.AddOp2(Opcode.Goto, 0, advanceLabel);
        b.ResolveLabel(secondBucketLabel);
        b.AddOp2(Opcode.AddImm, secondCountReg, 1);
        b.ResolveLabel(advanceLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);

        b.ResolveLabel(endLabel);
        int resultBase = ctx.AllocTemp(2);
        var buckets = new[]
        {
            new CaseBucket { Label = firstLabel, CountReg = firstCountReg },
            new CaseBucket { Label = secondLabel, CountReg = secondCountReg },
            new CaseBucket { Label = elseLabel, CountReg = elseCountReg }
        };
        Array.Sort(buckets, (left, right) => string.CompareOrdinal(left.Label, right.Label));

        for (int i = 0; i < buckets.Length; i++)
        {
            int skipBucket = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, buckets[i].CountReg, skipBucket);
            b.AddOp4Str(Opcode.String8, 0, resultBase + caseIndex, 0, buckets[i].Label);
            b.AddOp2(Opcode.SCopy, buckets[i].CountReg, resultBase + countIndex);
            b.AddOp2(Opcode.ResultRow, resultBase, 2);
            b.ResolveLabel(skipBucket);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(2);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
    }

    private static bool CompileThreeBucketCaseCountUsingIndex(
        List<ResultColumn> resultExprs,
        VdbeBuilder b,
        CompileContext ctx,
        ref int cursorCount,
        IndexInfo index,
        long firstCut,
        long secondCut,
        string firstLabel,
        string secondLabel,
        string elseLabel,
        int caseIndex,
        int countIndex)
    {
        int indexCursor = cursorCount++;
        b.AllocCursor(indexCursor + 1);
        b.AddOp4Str(Opcode.OpenIndex, indexCursor, 0, 0, index.Name);

        int firstCutReg = ctx.AllocTemp();
        int secondCutReg = ctx.AllocTemp();
        int firstCountReg = ctx.AllocTemp();
        int secondCountReg = ctx.AllocTemp();
        int elseCountReg = ctx.AllocTemp();
        b.AddOp4(Opcode.Int64, 0, firstCutReg, 0, new P4Union { I64 = firstCut }, P4Type.Int64);
        b.AddOp4(Opcode.Int64, 0, secondCutReg, 0, new P4Union { I64 = secondCut }, P4Type.Int64);

        int emptyLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, indexCursor, emptyLabel);
        b.AddOp4(Opcode.IndexCountRange, indexCursor, firstCountReg, 0,
            new P4Union { Ai = new[] { firstCutReg, 1, 2 } },
            P4Type.IntArray);

        b.AddOp4Int(Opcode.SeekGE, indexCursor, emptyLabel, firstCutReg, 1);
        b.AddOp4(Opcode.IndexCountRange, indexCursor, secondCountReg, 0,
            new P4Union { Ai = new[] { secondCutReg, 1, 2 } },
            P4Type.IntArray);

        b.AddOp4Int(Opcode.SeekGE, indexCursor, emptyLabel, secondCutReg, 1);
        b.AddOp4(Opcode.IndexCountRange, indexCursor, elseCountReg, 0,
            new P4Union { Ai = new[] { -1, 0, 0 } },
            P4Type.IntArray);
        b.ResolveLabel(emptyLabel);

        int resultBase = ctx.AllocTemp(2);
        var buckets = new[]
        {
            new CaseBucket { Label = firstLabel, CountReg = firstCountReg },
            new CaseBucket { Label = secondLabel, CountReg = secondCountReg },
            new CaseBucket { Label = elseLabel, CountReg = elseCountReg }
        };
        Array.Sort(buckets, (left, right) => string.CompareOrdinal(left.Label, right.Label));

        for (int i = 0; i < buckets.Length; i++)
        {
            int skipBucket = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, buckets[i].CountReg, skipBucket);
            b.AddOp4Str(Opcode.String8, 0, resultBase + caseIndex, 0, buckets[i].Label);
            b.AddOp2(Opcode.SCopy, buckets[i].CountReg, resultBase + countIndex);
            b.AddOp2(Opcode.ResultRow, resultBase, 2);
            b.ResolveLabel(skipBucket);
        }

        b.AddOp0(Opcode.Halt);
        b.SetNumCols(2);
        for (int i = 0; i < resultExprs.Count; i++)
            b.SetColName(i, 0, resultExprs[i].Alias ?? StatementSerializer.ExprToSql(resultExprs[i].Expression));
        return true;
    }

    private static bool IsCountStar(Expr? expr)
        => expr is
        {
            Kind: ExprKind.Function,
            Args.Count: 1
        } &&
           string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase) &&
           expr.Args![0].Kind == ExprKind.Star &&
           expr.Filter == null &&
           !expr.Distinct;

    private static bool TryGetThreeBucketCase(
        Expr? expr,
        TableInfo table,
        out int columnIndex,
        out long firstCut,
        out long secondCut,
        out string firstLabel,
        out string secondLabel,
        out string elseLabel)
    {
        columnIndex = -1;
        firstCut = 0;
        secondCut = 0;
        firstLabel = "";
        secondLabel = "";
        elseLabel = "";

        if (expr is not { Kind: ExprKind.Case, LeftExpr: null, Args.Count: 5 })
            return false;

        if (!TryGetColumnLessThanInt(expr.Args![0], table, out string? columnName, out firstCut) ||
            expr.Args[1].Kind != ExprKind.Lit_String ||
            !TryGetColumnLessThanInt(expr.Args[2], table, out string? secondColumnName, out secondCut) ||
            expr.Args[3].Kind != ExprKind.Lit_String ||
            expr.Args[4].Kind != ExprKind.Lit_String ||
            !string.Equals(columnName, secondColumnName, StringComparison.OrdinalIgnoreCase) ||
            firstCut >= secondCut)
            return false;

        columnIndex = table.ColumnIndex(columnName);
        if (columnIndex < 0)
            return false;

        string? typeName = table.Columns[columnIndex].TypeName;
        if (typeName == null || typeName.IndexOf("INT", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        firstLabel = expr.Args[1].StrVal ?? "";
        secondLabel = expr.Args[3].StrVal ?? "";
        elseLabel = expr.Args[4].StrVal ?? "";
        return true;
    }

    private static bool TryGetColumnLessThanInt(
        Expr expr,
        TableInfo table,
        out string columnName,
        out long value)
    {
        columnName = "";
        value = 0;
        if (expr.Kind != ExprKind.Binary ||
            !string.Equals(expr.Name, "<", StringComparison.OrdinalIgnoreCase) ||
            expr.Args is not { Count: 2 })
            return false;

        var left = expr.Args[0];
        var right = expr.Args[1];
        if (left.Kind != ExprKind.Column ||
            left.Name == null ||
            right.Kind != ExprKind.Lit_Int)
            return false;

        if (left.TableName != null &&
            !string.Equals(left.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
            return false;

        columnName = left.Name;
        value = right.IntVal;
        return value >= int.MinValue && value <= int.MaxValue;
    }

    private static void EmitAddFrameValue(
        int cursor,
        int column,
        int valueReg,
        int sumReg,
        int countReg,
        VdbeBuilder b)
    {
        int skipValue = b.MakeLabel();
        b.AddOp3(Opcode.FastColumn, cursor, column, valueReg);
        b.AddOp2(Opcode.IsNull, valueReg, skipValue);
        b.AddOp3(Opcode.Add, sumReg, valueReg, sumReg);
        b.AddOp2(Opcode.AddImm, countReg, 1);
        b.ResolveLabel(skipValue);
    }

    private static void EmitSubtractFrameValue(
        int cursor,
        int column,
        int valueReg,
        int sumReg,
        int countReg,
        VdbeBuilder b)
    {
        int skipValue = b.MakeLabel();
        b.AddOp3(Opcode.FastColumn, cursor, column, valueReg);
        b.AddOp2(Opcode.IsNull, valueReg, skipValue);
        b.AddOp3(Opcode.Subtract, sumReg, valueReg, sumReg);
        b.AddOp2(Opcode.AddImm, countReg, -1);
        b.ResolveLabel(skipValue);
    }

    private static bool IsRowidOrderedExpr(Expr expr, CompileContext ctx, TableInfo table)
    {
        if (expr.Kind == ExprKind.Rowid)
            return true;
        if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
            return false;

        var (_, _, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
        return colInfo != null && ReferenceEquals(colInfo, table.FindColumn(expr.Name)) && IsIntegerPrimaryKey(colInfo);
    }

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

    private static bool TryEmitCoveredIndexResult(
        IndexInfo index,
        TableInfo table,
        List<ResultColumn> resultExprs,
        int indexCursor,
        int rowidReg,
        int resultBase,
        CompileContext ctx,
        VdbeBuilder b)
    {
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column || expr.Name == null)
                return false;

            if (expr.TableName != null)
            {
                bool tableMatches = false;
                foreach (var (alias, ti, _) in ctx.Tables)
                {
                    if (!ReferenceEquals(ti, table))
                        continue;
                    tableMatches =
                        string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                    break;
                }
                if (!tableMatches)
                    return false;
            }

            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
                continue;

            int indexColumn = -1;
            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    indexColumn = k;
                    break;
                }
            }
            if (indexColumn < 0)
                return false;
        }

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression!;
            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
            {
                b.AddOp2(Opcode.SCopy, rowidReg, resultBase + i);
                continue;
            }

            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    b.AddOp3(Opcode.Column, indexCursor, k, resultBase + i);
                    break;
                }
            }
        }

        return true;
    }

    private static bool CanUseCoveredIndexResult(
        IndexInfo index,
        TableInfo table,
        List<ResultColumn> resultExprs,
        CompileContext ctx)
    {
        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column || expr.Name == null)
                return false;

            if (expr.TableName != null)
            {
                bool tableMatches = false;
                foreach (var (alias, ti, _) in ctx.Tables)
                {
                    if (!ReferenceEquals(ti, table))
                        continue;
                    tableMatches =
                        string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                    break;
                }
                if (!tableMatches)
                    return false;
            }

            var colInfo = table.Columns.FirstOrDefault(c =>
                string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
            if (colInfo != null && IsIntegerPrimaryKey(colInfo))
                continue;

            bool found = false;
            for (int k = 0; k < index.Columns.Count; k++)
            {
                if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                    continue;
                if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                {
                    found = true;
                    break;
                }
            }
            if (!found)
                return false;
        }

        return true;
    }

    private static Dictionary<(int Cursor, int Column), int> EmitCoveredIndexColumnCache(
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        int indexCursor,
        int rowidReg,
        CompileContext ctx,
        VdbeBuilder b,
        HashSet<int>? requiredTableColumns = null,
        Dictionary<(int Cursor, int Column), int>? existingColumnRegs = null)
    {
        var columnRegs = existingColumnRegs != null
            ? new Dictionary<(int Cursor, int Column), int>(existingColumnRegs)
            : new Dictionary<(int Cursor, int Column), int>(index.Columns.Count + 1);

        for (int i = 0; i < table.Columns.Count; i++)
        {
            if (IsIntegerPrimaryKey(table.Columns[i]))
            {
                if (requiredTableColumns == null || requiredTableColumns.Contains(i))
                    columnRegs[(tableCursor, i)] = rowidReg;
                break;
            }
        }

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;

            int tableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (tableColumn < 0)
                continue;
            if (requiredTableColumns != null && !requiredTableColumns.Contains(tableColumn))
                continue;
            if (columnRegs.ContainsKey((tableCursor, tableColumn)))
                continue;

            int reg = ctx.AllocTemp();
            b.AddOp3(Opcode.Column, indexCursor, k, reg);
            columnRegs[(tableCursor, tableColumn)] = reg;
        }

        return columnRegs;
    }

    private static bool TryGetContiguousCachedProjectionBase(
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs,
        out int baseReg)
    {
        baseReg = -1;
        if (columnRegs == null || resultExprs.Count == 0)
            return false;

        for (int i = 0; i < resultExprs.Count; i++)
        {
            var expr = resultExprs[i].Expression;
            if (expr?.Kind != ExprKind.Column)
                return false;

            var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
            if (colInfo?.IsGenerated == true && !colInfo.IsStored)
                return false;
            if (!columnRegs.TryGetValue((cursor, col), out int reg))
                return false;

            if (i == 0)
                baseReg = reg;
            else if (reg != baseReg + i)
                return false;
        }

        return true;
    }

    private static bool TryGetTwoCachedProjectionRegs(
        List<ResultColumn> resultExprs,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs,
        out int firstReg,
        out int secondReg)
    {
        firstReg = -1;
        secondReg = -1;
        if (columnRegs == null || resultExprs.Count != 2)
            return false;

        if (!TryGetCachedProjectionReg(resultExprs[0].Expression, ctx, columnRegs, out firstReg))
            return false;

        return TryGetCachedProjectionReg(resultExprs[1].Expression, ctx, columnRegs, out secondReg);
    }

    private static bool TryGetCachedProjectionReg(
        Expr? expr,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        out int reg)
    {
        reg = -1;
        if (expr?.Kind != ExprKind.Column)
            return false;

        var (cursor, col, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
        if (colInfo?.IsGenerated == true && !colInfo.IsStored)
            return false;

        return columnRegs.TryGetValue((cursor, col), out reg);
    }

    private static Dictionary<(int Cursor, int Column), int>? BuildIndexPrefixColumnCache(
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        QueryPlan plan,
        int keyReg)
    {
        if (keyReg < 0)
            return null;

        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        if (prefixCount == 0 && plan.Type == QueryPlan.PlanType.IndexEquality && plan.EqualityTerm != null)
            prefixCount = 1;
        if (prefixCount <= 0)
            return null;

        Dictionary<(int Cursor, int Column), int>? columnRegs = null;
        int usablePrefix = Math.Min(prefixCount, index.Columns.Count);
        for (int k = 0; k < usablePrefix; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;

            int tableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (tableColumn < 0)
                continue;

            columnRegs ??= new Dictionary<(int Cursor, int Column), int>(usablePrefix);
            columnRegs[(tableCursor, tableColumn)] = keyReg + k;
        }

        return columnRegs;
    }

    private static Dictionary<string, int>? HoistStringLiteralRegs(Expr? expr, CompileContext ctx, VdbeBuilder b)
    {
        Dictionary<string, int>? literalRegs = null;

        void Visit(Expr? e)
        {
            if (e == null)
                return;

            if (e.Kind == ExprKind.Lit_String)
            {
                string value = e.StrVal ?? "";
                literalRegs ??= new Dictionary<string, int>(StringComparer.Ordinal);
                if (!literalRegs.ContainsKey(value))
                {
                    int reg = ctx.AllocTemp();
                    b.AddOp4Str(Opcode.String8, 0, reg, 0, value);
                    literalRegs[value] = reg;
                }
                return;
            }

            if (e.Args == null)
                return;
            for (int i = 0; i < e.Args.Count; i++)
                Visit(e.Args[i]);
        }

        Visit(expr);
        return literalRegs;
    }

    private static bool TryEmitJumpIfFalseWithHoistedStringLiterals(
        Expr expr,
        int falseLabel,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        Dictionary<string, int>? literalRegs)
    {
        if (literalRegs == null || expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return TryEmitJumpIfFalseWithHoistedStringLiterals(expr.Args[0], falseLabel, ctx, columnRegs, literalRegs) &&
                   TryEmitJumpIfFalseWithHoistedStringLiterals(expr.Args[1], falseLabel, ctx, columnRegs, literalRegs);
        }

        if (!TryGetCachedStringComparison(expr.Args[0], expr.Args[1], op, ctx, columnRegs, literalRegs,
                out int columnReg, out int literalReg, out var falseOp) &&
            !TryGetCachedStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), ctx, columnRegs, literalRegs,
                out columnReg, out literalReg, out falseOp))
        {
            return false;
        }

        int addr = ctx.Builder.AddOp3(falseOp, columnReg, falseLabel, literalReg);
        ctx.Builder.Vdbe.AOp[addr].P5 = 0x10;
        return true;
    }

    private static bool TryEmitCoveredIndexStringJumpIfFalse(
        Expr expr,
        int falseLabel,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        int indexCursor,
        CompileContext ctx)
    {
        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return TryEmitCoveredIndexStringJumpIfFalse(expr.Args[0], falseLabel, index, table, tableCursor, indexCursor, ctx) &&
                   TryEmitCoveredIndexStringJumpIfFalse(expr.Args[1], falseLabel, index, table, tableCursor, indexCursor, ctx);
        }

        if (!TryGetCoveredIndexStringComparison(expr.Args[0], expr.Args[1], op, index, table, tableCursor, ctx,
                out int indexColumn, out var literalValue) &&
            !TryGetCoveredIndexStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), index, table, tableCursor, ctx,
                out indexColumn, out literalValue))
        {
            return false;
        }

        ctx.Builder.AddOp4(Opcode.IndexColumnStringNe, indexCursor, falseLabel, indexColumn,
            new P4Union { Blob = Encoding.UTF8.GetBytes(literalValue) }, P4Type.Blob);
        return true;
    }

    private static bool CanEmitCoveredIndexStringJumpIfFalse(
        Expr expr,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        CompileContext ctx)
    {
        if (expr.Kind != ExprKind.Binary || expr.Args == null || expr.Args.Count != 2)
            return false;

        string op = expr.Name ?? "";
        if (string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase))
        {
            return CanEmitCoveredIndexStringJumpIfFalse(expr.Args[0], index, table, tableCursor, ctx) &&
                   CanEmitCoveredIndexStringJumpIfFalse(expr.Args[1], index, table, tableCursor, ctx);
        }

        return TryGetCoveredIndexStringComparison(expr.Args[0], expr.Args[1], op, index, table, tableCursor, ctx,
                   out _, out _) ||
               TryGetCoveredIndexStringComparison(expr.Args[1], expr.Args[0], FlipPredicateComparisonOp(op), index, table, tableCursor, ctx,
                   out _, out _);
    }

    private static bool TryGetCoveredIndexStringComparison(
        Expr columnExpr,
        Expr literalExpr,
        string op,
        IndexInfo index,
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        out int indexColumn,
        out string literalValue)
    {
        indexColumn = -1;
        literalValue = "";
        if (op is not ("=" or "==") ||
            columnExpr.Kind != ExprKind.Column ||
            columnExpr.Collation != null ||
            literalExpr.Kind != ExprKind.Lit_String ||
            literalExpr.Collation != null)
            return false;

        var (cursor, _, columnInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (cursor != tableCursor || columnInfo == null || columnInfo.Collation != null)
            return false;

        int tableColumn = table.Columns.IndexOf(columnInfo);
        if (tableColumn < 0)
            return false;

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;
            int candidateTableColumn = index.ColumnIndexes.Count > k ? index.ColumnIndexes[k] : table.ColumnIndex(index.Columns[k]);
            if (candidateTableColumn == tableColumn)
            {
                indexColumn = k;
                break;
            }
        }

        literalValue = literalExpr.StrVal ?? "";
        return indexColumn >= 0;
    }

    private static bool TryGetCachedStringComparison(
        Expr columnExpr,
        Expr literalExpr,
        string op,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int> columnRegs,
        Dictionary<string, int> literalRegs,
        out int columnReg,
        out int literalReg,
        out Opcode falseOp)
    {
        columnReg = -1;
        literalReg = -1;
        falseOp = (Opcode)0;

        if (columnExpr.Kind != ExprKind.Column ||
            columnExpr.Collation != null ||
            literalExpr.Kind != ExprKind.Lit_String ||
            literalExpr.Collation != null)
            return false;

        var (cursor, column, columnInfo) = ctx.ResolveColumnFull(columnExpr.TableName, columnExpr.Name ?? "");
        if (columnInfo == null || columnInfo.Collation != null)
            return false;
        if (!columnRegs.TryGetValue((cursor, column), out columnReg))
            return false;
        if (!literalRegs.TryGetValue(literalExpr.StrVal ?? "", out literalReg))
            return false;

        falseOp = op switch
        {
            "=" or "==" => Opcode.Ne,
            "!=" or "<>" => Opcode.Eq,
            _ => (Opcode)0
        };
        return falseOp != 0;
    }

    private static string FlipPredicateComparisonOp(string op) => op switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => op
    };

    private static HashSet<int>? CollectReferencedTableColumnsForCache(
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        IEnumerable<Expr?> expressions)
    {
        HashSet<int>? columns = null;

        void Visit(Expr? expr)
        {
            if (expr == null)
                return;

            if (expr.Kind == ExprKind.Column && expr.Name != null)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }
            else if (expr.Kind == ExprKind.Rowid)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, "rowid");
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }

            if (expr.Args != null)
            {
                for (int i = 0; i < expr.Args.Count; i++)
                    Visit(expr.Args[i]);
            }
            Visit(expr.Filter);
            Visit(expr.LeftExpr);
        }

        foreach (var expression in expressions)
            Visit(expression);

        return columns;
    }

    private static HashSet<int>? CollectReferencedTableColumnsForCache(
        TableInfo table,
        int tableCursor,
        CompileContext ctx,
        List<ResultColumn> resultExprs,
        List<OrderByItem>? orderBy,
        Expr? extra1 = null,
        Expr? extra2 = null,
        Expr? extra3 = null,
        List<Expr>? groupBy = null)
    {
        HashSet<int>? columns = null;

        void Visit(Expr? expr)
        {
            if (expr == null)
                return;

            if (expr.Kind == ExprKind.Column && expr.Name != null)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, expr.Name);
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }
            else if (expr.Kind == ExprKind.Rowid)
            {
                var (cursor, _, column) = ctx.ResolveColumnFull(expr.TableName, "rowid");
                if (cursor == tableCursor && column != null)
                {
                    int columnIndex = table.Columns.IndexOf(column);
                    if (columnIndex >= 0)
                    {
                        columns ??= new HashSet<int>();
                        columns.Add(columnIndex);
                    }
                }
            }

            if (expr.Args != null)
            {
                for (int i = 0; i < expr.Args.Count; i++)
                    Visit(expr.Args[i]);
            }
            Visit(expr.Filter);
            Visit(expr.LeftExpr);
        }

        for (int i = 0; i < resultExprs.Count; i++)
            Visit(resultExprs[i].Expression);
        if (groupBy != null)
            for (int i = 0; i < groupBy.Count; i++)
                Visit(groupBy[i]);
        if (orderBy != null)
            for (int i = 0; i < orderBy.Count; i++)
                Visit(orderBy[i].Expr);
        Visit(extra1);
        Visit(extra2);
        Visit(extra3);

        return columns;
    }

    private static bool CanEvaluatePredicateFromCoveredIndex(
        IndexInfo index,
        TableInfo table,
        Expr? expr,
        CompileContext ctx)
    {
        if (expr == null)
            return true;

        switch (expr.Kind)
        {
            case ExprKind.Column:
                return IsCoveredColumnRef(index, table, expr, ctx);

            case ExprKind.Lit_Int:
            case ExprKind.Lit_Float:
            case ExprKind.Lit_String:
            case ExprKind.Lit_Blob:
            case ExprKind.Lit_Null:
            case ExprKind.Variable:
                return true;

            case ExprKind.Binary:
                if (expr.Args == null || expr.Args.Count != 2)
                    return false;
                string op = expr.Name ?? "";
                if (!IsCoveredPredicateBinaryOp(op))
                    return false;
                return CanEvaluatePredicateFromCoveredIndex(index, table, expr.Args[0], ctx) &&
                       CanEvaluatePredicateFromCoveredIndex(index, table, expr.Args[1], ctx);

            default:
                return false;
        }
    }

    private static bool IsCoveredPredicateBinaryOp(string op)
        => string.Equals(op, "AND", StringComparison.OrdinalIgnoreCase) ||
           string.Equals(op, "OR", StringComparison.OrdinalIgnoreCase) ||
           op is "=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">=";

    private static bool IsCoveredColumnRef(IndexInfo index, TableInfo table, Expr expr, CompileContext ctx)
    {
        if (expr.Name == null)
            return false;

        if (expr.TableName != null)
        {
            bool tableMatches = false;
            foreach (var (alias, ti, _) in ctx.Tables)
            {
                if (!ReferenceEquals(ti, table))
                    continue;
                tableMatches =
                    string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(expr.TableName, table.Name, StringComparison.OrdinalIgnoreCase);
                break;
            }
            if (!tableMatches)
                return false;
        }

        var colInfo = table.Columns.FirstOrDefault(c =>
            string.Equals(c.Name, expr.Name, StringComparison.OrdinalIgnoreCase));
        if (colInfo != null && IsIntegerPrimaryKey(colInfo))
            return true;

        for (int k = 0; k < index.Columns.Count; k++)
        {
            if (index.ColumnExprs.Count > k && index.ColumnExprs[k] != null)
                continue;
            if (string.Equals(index.Columns[k], expr.Name, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void EmitHavingAndResult(Select sel, int resultBase, int nCols,
                                             int skipTarget, CompileContext ctx, VdbeBuilder b,
                                             Dictionary<string, int>? havingMap = null,
                                             int aggOutSorterCur = -1, int nAggOrderBy = 0,
                                             int aggOutSortBase = -1,
                                             List<OrderByItem>? orderBy = null,
                                             int limitReg = -1,
                                             int offsetReg = -1,
                                             Dictionary<Expr, int>? havingExprMap = null)
    {
        void EmitOutput()
        {
            if (aggOutSorterCur >= 0)
            {
                var savedMap = ctx.HavingResultMap;
                var savedExprMap = ctx.HavingResultExprMap;
                ctx.HavingResultMap = havingMap;
                ctx.HavingResultExprMap = havingExprMap;
                for (int k = 0; k < nAggOrderBy; k++)
                    ExprCompiler.Compile(orderBy![k].Expr, aggOutSortBase + k, ctx);
                ctx.HavingResultMap = savedMap;
                ctx.HavingResultExprMap = savedExprMap;
                for (int k = 0; k < nCols; k++)
                    b.AddOp2(Opcode.SCopy, resultBase + k, aggOutSortBase + nAggOrderBy + k);
                b.AddOp3(Opcode.SorterInsert, aggOutSorterCur, aggOutSortBase, nAggOrderBy + nCols);
            }
            else
            {
                if (limitReg >= 0)
                    b.AddOp2(Opcode.IfNot, limitReg, skipTarget);
                if (offsetReg >= 0)
                {
                    int dontSkip = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, skipTarget);
                    b.ResolveLabel(dontSkip);
                }
                b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                if (limitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, skipTarget);
            }
        }

        if (sel.Having != null)
        {
            var savedMap = ctx.HavingResultMap;
            var savedExprMap = ctx.HavingResultExprMap;
            ctx.HavingResultMap = havingMap;
            ctx.HavingResultExprMap = havingExprMap;
            int hav = ctx.AllocTemp();
            ExprCompiler.Compile(sel.Having, hav, ctx);
            ctx.HavingResultMap = savedMap;
            ctx.HavingResultExprMap = savedExprMap;

            int skipEmit = b.MakeLabel();
            b.AddOp2(Opcode.IfNot, hav, skipEmit);
            EmitOutput();
            b.ResolveLabel(skipEmit);
        }
        else
        {
            EmitOutput();
        }
    }

    private static void AddHavingResultMapping(
        Dictionary<string, int> map,
        Dictionary<Expr, int>? exprMap,
        Expr? expr,
        int register)
    {
        if (expr == null)
            return;

        map[StatementSerializer.ExprToSql(expr)] = register;
        if (exprMap != null)
            exprMap[expr] = register;
    }

    internal static string? ExprLiteralString(Expr e)
    {
        if (e.Kind == ExprKind.Lit_String) return e.StrVal;
        if (e.Kind == ExprKind.Column) return e.Name;
        if (e.Kind == ExprKind.Lit_Int) return e.IntVal.ToString();
        return null;
    }

    internal static long? ExprLiteralInt(Expr e)
    {
        if (e.Kind == ExprKind.Lit_Int) return e.IntVal;
        if (e.Kind == ExprKind.Lit_String && long.TryParse(e.StrVal, out var v)) return v;
        if (e.Kind == ExprKind.Column && long.TryParse(e.Name, out var v2)) return v2;
        return null;
    }

    internal static List<ResultColumn> ExpandResultColumns(
        List<ResultColumn> cols, CompileContext ctx)
    {
        var result = new List<ResultColumn>();
        foreach (var rc in cols)
        {
            if (rc.IsStar)
            {

                foreach (var (_, table, _) in ctx.Tables)
                    foreach (var col in table.Columns)
                        result.Add(new ResultColumn
                        {
                            Expression = new Expr { Kind = ExprKind.Column, Name = col.Name },
                            Alias = col.Name,
                        });

                if (ctx.Tables.Count == 0)
                    result.Add(rc);
            }
            else if (rc.TableStar != null)
            {
                var entry = ctx.Tables.Find(t =>
                    string.Equals(t.Alias, rc.TableStar, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(t.Table.Name, rc.TableStar, StringComparison.OrdinalIgnoreCase));
                if (entry != default)
                    foreach (var col in entry.Table.Columns)
                        result.Add(new ResultColumn
                        {
                            Expression = new Expr { Kind = ExprKind.Column, TableName = rc.TableStar, Name = col.Name },
                            Alias = col.Name,
                        });
                else
                    result.Add(rc);
            }
            else
            {
                result.Add(rc);
            }
        }

        if (result.Count == 0)
            result.Add(new ResultColumn { Expression = new Expr { Kind = ExprKind.Lit_Null } });
        return result;
    }

    private static string? ExprToName(Expr? e)
    {
        if (e == null) return null;
        return e.Kind switch
        {
            ExprKind.Column => e.Name,
            ExprKind.Function => e.Name,
            ExprKind.Rowid => "rowid",
            ExprKind.Variable => e.VarName ?? $"?{e.VarNumber}",
            _ => null,
        };
    }


    private static void ResolveOrderByAliases(List<OrderByItem>? orderBy, List<ResultColumn> resultExprs)
    {
        if (orderBy == null) return;
        for (int k = 0; k < orderBy.Count; k++)
        {
            var oi = orderBy[k];
            if (oi.Expr.Kind == ExprKind.Lit_Int)
            {
                long ordinal = oi.Expr.IntVal;
                if (ordinal >= 1 && ordinal <= resultExprs.Count && resultExprs[(int)ordinal - 1].Expression != null)
                    oi.Expr = resultExprs[(int)ordinal - 1].Expression!;
                continue;
            }

            if (oi.Expr.Kind != ExprKind.Column || oi.Expr.TableName != null) continue;
            string name = oi.Expr.Name ?? "";
            for (int i = 0; i < resultExprs.Count; i++)
            {
                var rc = resultExprs[i];
                if (rc.Alias != null && string.Equals(rc.Alias, name, StringComparison.OrdinalIgnoreCase)
                    && rc.Expression != null)
                {
                    oi.Expr = rc.Expression;
                    break;
                }
            }
        }
    }

    private static bool AggregateOrderByMatchesGroupBy(List<Expr>? groupBy, List<OrderByItem>? orderBy)
    {
        if (groupBy == null || orderBy == null || groupBy.Count == 0 || orderBy.Count == 0 || orderBy.Count > groupBy.Count)
            return false;

        for (int i = 0; i < orderBy.Count; i++)
        {
            if (orderBy[i].Desc)
                return false;

            if (!string.Equals(
                    StatementSerializer.ExprToSql(orderBy[i].Expr),
                    StatementSerializer.ExprToSql(groupBy[i]),
                    StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static void ResolveGroupByOrdinals(List<Expr>? groupBy, List<ResultColumn> resultExprs)
    {
        if (groupBy == null) return;
        for (int i = 0; i < groupBy.Count; i++)
        {
            var expr = groupBy[i];
            if (expr.Kind != ExprKind.Lit_Int)
                continue;

            long ordinal = expr.IntVal;
            if (ordinal < 1 || ordinal > resultExprs.Count)
                continue;

            var resultExpr = resultExprs[(int)ordinal - 1].Expression;
            if (resultExpr != null)
                groupBy[i] = resultExpr;
        }
    }



    internal static void EmitReturningFromRegs(
        List<ResultColumn> returning,
        int baseReg, int nCols,
        int rowidReg,
        TableInfo? table,
        CompileContext ctx,
        VdbeBuilder b)
    {
        int nRet = returning.Count;
        int retBase = ctx.AllocTemp(nRet);
        for (int ri = 0; ri < nRet; ri++)
        {
            var rc = returning[ri];
            if (rc.IsStar)
            {

                for (int ci = 0; ci < nCols && ri + ci < nRet; ci++)
                    b.AddOp2(Opcode.SCopy, baseReg + ci, retBase + ri + ci);
                break;
            }
            else if (rc.Expression != null)
            {

                bool placed = false;
                if (rc.Expression.Kind == ExprKind.Column && table != null)
                {
                    int colIdx = table.ColumnIndex(rc.Expression.Name ?? "");
                    if (colIdx >= 0 && colIdx < nCols)
                    {
                        b.AddOp2(Opcode.SCopy, baseReg + colIdx, retBase + ri);
                        placed = true;
                    }
                }
                if (!placed)
                    ExprCompiler.Compile(rc.Expression, retBase + ri, ctx);
            }
        }
        b.AddOp3(Opcode.ResultRow, retBase, nRet, 0);
    }


    internal static bool ExprReferencesColumn(Expr? e, string colName)
    {
        if (e == null) return false;
        if (e.Kind == ExprKind.Column &&
            string.Equals(e.Name, colName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (e.LeftExpr != null && ExprReferencesColumn(e.LeftExpr, colName)) return true;
        if (e.Args != null)
            foreach (var a in e.Args)
                if (ExprReferencesColumn(a, colName)) return true;
        return false;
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
