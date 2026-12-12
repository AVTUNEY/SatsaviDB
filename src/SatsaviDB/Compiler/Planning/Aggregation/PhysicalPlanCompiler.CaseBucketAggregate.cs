using System;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private sealed class CaseBucket
    {
        public string Label = "";
        public int CountReg;
    }

    private sealed class CaseBucketPlan
    {
        public int ColumnIndex;
        public long FirstCut;
        public long? SecondCut;
        public string FirstLabel = "";
        public string SecondLabel = "";
        public string ElseLabel = "";
    }

    private static bool TryCompileCaseBucketCount(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (select.Distinct ||
            select.Where != null ||
            select.Having != null ||
            select.Limit != null ||
            select.Offset != null ||
            select.WithTies ||
            select.From.Count != 1 ||
            select.Columns.Count != 2 ||
            select.GroupBy is not { Count: 1 } ||
            select.OrderBy is not { Count: 1 } ||
            select.OrderBy[0].Desc)
        {
            return false;
        }

        var from = select.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            from.Join != JoinType.None)
        {
            return false;
        }

        var table = schema.FindTable(from.TableName, from.SchemaName ?? "main");
        if (table == null || table.RootPage <= 0 || table.IsView || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
            return false;

        int caseIndex = -1;
        int countIndex = -1;
        for (int i = 0; i < select.Columns.Count; i++)
        {
            var expr = select.Columns[i].Expression;
            if (TryGetCaseBucketPlan(expr, table, from, out _))
            {
                if (caseIndex >= 0)
                    return false;
                caseIndex = i;
                continue;
            }

            if (IsCountStarExpression(expr))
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

        var caseExpr = select.Columns[caseIndex].Expression;
        if (!TryGetCaseBucketPlan(caseExpr, table, from, out var bucketPlan))
        {
            return false;
        }

        if (!MatchesResultExpression(select.GroupBy[0], select, caseIndex) ||
            !MatchesResultExpression(select.OrderBy[0].Expr, select, caseIndex))
        {
            return false;
        }

        var session = new PhysicalCompileSession(b, schema);
        var index = FindSingleColumnCountIndex(schema, table, table.Columns[bucketPlan.ColumnIndex].Name);
        if (index != null)
        {
            EmitThreeBucketCaseCountUsingIndex(
                select,
                session,
                index,
                bucketPlan,
                caseIndex,
                countIndex);
            return true;
        }

        EmitThreeBucketCaseCountUsingTableScan(
            select,
            session,
            table,
            bucketPlan,
            caseIndex,
            countIndex);
        return true;
    }

    private static void EmitThreeBucketCaseCountUsingTableScan(
        Select select,
        PhysicalCompileSession session,
        TableInfo table,
        CaseBucketPlan bucketPlan,
        int caseIndex,
        int countIndex)
    {
        var b = session.Builder;
        EmitProgramHeader(b);

        const int tableCursor = 0;
        session.OpenReadTable(table, tableCursor);
        var ctx = session.CreateSingleTableContext(select, table, tableCursor);

        int scanEndLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, tableCursor, scanEndLabel);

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

        b.AddOp3(Opcode.Column, tableCursor, bucketPlan.ColumnIndex, valueReg);
        b.AddOp3(Opcode.LtInt, valueReg, firstBucketLabel, checked((int)bucketPlan.FirstCut));
        if (bucketPlan.SecondCut.HasValue)
            b.AddOp3(Opcode.LtInt, valueReg, secondBucketLabel, checked((int)bucketPlan.SecondCut.Value));
        b.AddOp2(Opcode.AddImm, elseCountReg, 1);
        b.AddOp2(Opcode.Goto, 0, advanceLabel);
        b.ResolveLabel(firstBucketLabel);
        b.AddOp2(Opcode.AddImm, firstCountReg, 1);
        b.AddOp2(Opcode.Goto, 0, advanceLabel);
        if (bucketPlan.SecondCut.HasValue)
        {
            b.ResolveLabel(secondBucketLabel);
            b.AddOp2(Opcode.AddImm, secondCountReg, 1);
        }
        b.ResolveLabel(advanceLabel);
        b.AddOp2(Opcode.Next, tableCursor, loopTop);

        b.ResolveLabel(scanEndLabel);
        EmitCaseBucketResults(select, b, firstCountReg, secondCountReg, elseCountReg,
            bucketPlan, caseIndex, countIndex);
    }

    private static void EmitThreeBucketCaseCountUsingIndex(
        Select select,
        PhysicalCompileSession session,
        IndexInfo index,
        CaseBucketPlan bucketPlan,
        int caseIndex,
        int countIndex)
    {
        var b = session.Builder;
        EmitProgramHeader(b);

        const int indexCursor = 0;
        session.OpenReadIndex(index.Name, indexCursor);

        var ctx = new CompileContext { Builder = b, Schema = session.Schema };
        int firstCutReg = ctx.AllocTemp();
        int secondCutReg = ctx.AllocTemp();
        int firstCountReg = ctx.AllocTemp();
        int secondCountReg = ctx.AllocTemp();
        int elseCountReg = ctx.AllocTemp();
        b.AddOp4(Opcode.Int64, 0, firstCutReg, 0, new P4Union { I64 = bucketPlan.FirstCut }, P4Type.Int64);
        if (bucketPlan.SecondCut.HasValue)
            b.AddOp4(Opcode.Int64, 0, secondCutReg, 0, new P4Union { I64 = bucketPlan.SecondCut.Value }, P4Type.Int64);
        b.AddOp2(Opcode.Integer, 0, firstCountReg);
        b.AddOp2(Opcode.Integer, 0, secondCountReg);
        b.AddOp2(Opcode.Integer, 0, elseCountReg);

        int emptyLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, indexCursor, emptyLabel);
        b.AddOp4(Opcode.IndexCountRange, indexCursor, firstCountReg, 0,
            new P4Union { Ai = new[] { firstCutReg, 1, 2 } },
            P4Type.IntArray);

        if (bucketPlan.SecondCut.HasValue)
        {
            b.AddOp4Int(Opcode.SeekGE, indexCursor, emptyLabel, firstCutReg, 1);
            b.AddOp4(Opcode.IndexCountRange, indexCursor, secondCountReg, 0,
                new P4Union { Ai = new[] { secondCutReg, 1, 2 } },
                P4Type.IntArray);

            b.AddOp4Int(Opcode.SeekGE, indexCursor, emptyLabel, secondCutReg, 1);
        }
        else
        {
            b.AddOp4Int(Opcode.SeekGE, indexCursor, emptyLabel, firstCutReg, 1);
        }
        b.AddOp4(Opcode.IndexCountRange, indexCursor, elseCountReg, 0,
            new P4Union { Ai = new[] { -1, 0, 0 } },
            P4Type.IntArray);
        b.ResolveLabel(emptyLabel);

        EmitCaseBucketResults(select, b, firstCountReg, secondCountReg, elseCountReg,
            bucketPlan, caseIndex, countIndex);
    }

    private static void EmitCaseBucketResults(
        Select select,
        VdbeBuilder b,
        int firstCountReg,
        int secondCountReg,
        int elseCountReg,
        CaseBucketPlan bucketPlan,
        int caseIndex,
        int countIndex)
    {
        int resultBase = b.AllocReg(2);
        var buckets = bucketPlan.SecondCut.HasValue
            ? new[]
            {
                new CaseBucket { Label = bucketPlan.FirstLabel, CountReg = firstCountReg },
                new CaseBucket { Label = bucketPlan.SecondLabel, CountReg = secondCountReg },
                new CaseBucket { Label = bucketPlan.ElseLabel, CountReg = elseCountReg }
            }
            : new[]
        {
            new CaseBucket { Label = bucketPlan.FirstLabel, CountReg = firstCountReg },
            new CaseBucket { Label = bucketPlan.ElseLabel, CountReg = elseCountReg }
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
        for (int i = 0; i < select.Columns.Count; i++)
            b.SetColName(i, 0, select.Columns[i].Alias ?? StatementSerializer.ExprToSql(select.Columns[i].Expression));
    }

    private static bool TryGetCaseBucketPlan(
        Expr? expr,
        TableInfo table,
        FromItem from,
        out CaseBucketPlan plan)
    {
        plan = null!;

        if (expr is not { Kind: ExprKind.Case, LeftExpr: null } ||
            expr.Args is not { Count: 3 or 5 })
        {
            return false;
        }

        if (!TryGetColumnLessThanInt(expr.Args[0], table, from, out string? columnName, out long firstCut) ||
            expr.Args[1].Kind != ExprKind.Lit_String ||
            expr.Args[^1].Kind != ExprKind.Lit_String)
        {
            return false;
        }

        long? secondCut = null;
        string secondLabel = "";
        if (expr.Args.Count == 5)
        {
            if (!TryGetColumnLessThanInt(expr.Args[2], table, from, out string? secondColumnName, out long parsedSecondCut) ||
                expr.Args[3].Kind != ExprKind.Lit_String ||
                !string.Equals(columnName, secondColumnName, StringComparison.OrdinalIgnoreCase) ||
                firstCut >= parsedSecondCut)
            {
                return false;
            }

            secondCut = parsedSecondCut;
            secondLabel = expr.Args[3].StrVal ?? "";
        }

        int columnIndex = table.ColumnIndex(columnName);
        if (columnIndex < 0)
            return false;

        var typeName = table.Columns[columnIndex].TypeName;
        if (typeName == null || typeName.IndexOf("INT", StringComparison.OrdinalIgnoreCase) < 0)
            return false;

        plan = new CaseBucketPlan
        {
            ColumnIndex = columnIndex,
            FirstCut = firstCut,
            SecondCut = secondCut,
            FirstLabel = expr.Args[1].StrVal ?? "",
            SecondLabel = secondLabel,
            ElseLabel = expr.Args[^1].StrVal ?? "",
        };
        return true;
    }

    private static bool TryGetColumnLessThanInt(
        Expr expr,
        TableInfo table,
        FromItem from,
        out string columnName,
        out long value)
    {
        columnName = "";
        value = 0;
        if (expr.Kind != ExprKind.Binary ||
            !string.Equals(expr.Name, "<", StringComparison.OrdinalIgnoreCase) ||
            expr.Args is not { Count: 2 })
        {
            return false;
        }

        var left = expr.Args[0];
        var right = expr.Args[1];
        if (left.Kind != ExprKind.Column ||
            left.Name == null ||
            right.Kind != ExprKind.Lit_Int)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(left.TableName) &&
            !string.Equals(left.TableName, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(left.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        columnName = left.Name;
        value = right.IntVal;
        return value >= int.MinValue && value <= int.MaxValue;
    }

    private static bool IsCountStarExpression(Expr? expr)
        => expr is
        {
            Kind: ExprKind.Function,
            Args.Count: 1
        } &&
           string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase) &&
           expr.Args![0].Kind == ExprKind.Star &&
           expr.Filter == null &&
           !expr.Distinct;

    private static bool MatchesResultExpression(Expr expression, Select select, int resultColumnIndex)
    {
        if (expression.Kind == ExprKind.Lit_Int &&
            expression.IntVal == resultColumnIndex + 1)
        {
            return true;
        }

        var projected = select.Columns[resultColumnIndex].Expression;
        return projected != null &&
               string.Equals(
                   StatementSerializer.ExprToSql(expression),
                   StatementSerializer.ExprToSql(projected),
                   StringComparison.OrdinalIgnoreCase);
    }

    private static IndexInfo? FindSingleColumnCountIndex(DatabaseSchema schema, TableInfo table, string columnName)
    {
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.HasCollatedKeyColumns) continue;
            if (index.WhereExpr == null &&
                index.Columns.Count == 1 &&
                (index.ColumnExprs.Count == 0 || index.ColumnExprs[0] == null) &&
                (index.Descending.Count == 0 || !index.Descending[0]) &&
                string.Equals(index.Columns[0], columnName, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return null;
    }
}
