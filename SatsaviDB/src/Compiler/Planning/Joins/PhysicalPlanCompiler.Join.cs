using System;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryCompileSimpleNestedLoopJoin(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema,
        out string? rejectionReason)
    {
        rejectionReason = null;

        if (!CanCompileSimpleNestedLoopJoinShape(select, schema, out var leftTable, out var rightTable, out rejectionReason))
            return false;

        EmitProgramHeader(b);

        const int leftCursor = 0;
        const int rightCursor = 1;
        var session = new PhysicalCompileSession(b, schema);
        session.OpenReadTable(leftTable, leftCursor);
        session.OpenReadTable(rightTable, rightCursor);

        var ctx = session.CreateTableContext([
            (select.From[0], leftTable, leftCursor),
            (select.From[1], rightTable, rightCursor)
        ]);

        int endLabel = b.MakeLabel();
        bool needsSort = select.OrderBy is { Count: > 0 };
        var sort = EmitSortSetup(select, select.Columns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(select, ctx, b, endLabel);

        b.AddOp2(Opcode.Rewind, leftCursor, endLabel);
        int outerLoopTop = b.Vdbe.NOp;

        int innerEndLabel = b.MakeLabel();
        b.AddOp2(Opcode.Rewind, rightCursor, innerEndLabel);
        int innerLoopTop = b.Vdbe.NOp;
        int skipRowLabel = b.MakeLabel();

        var joinOn = select.From[1].JoinOn;
        if (joinOn != null && !ExprCompiler.TryEmitJumpIfFalse(joinOn, skipRowLabel, ctx))
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(joinOn, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        if (select.Where != null && !ExprCompiler.TryEmitJumpIfFalse(select.Where, skipRowLabel, ctx))
        {
            int condReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, condReg, ctx);
            b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitJoinResult(select, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);

        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, rightCursor, innerLoopTop);
        b.ResolveLabel(innerEndLabel);
        b.AddOp2(Opcode.Next, leftCursor, outerLoopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, select.Columns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetExpressionColumnNames(select, b);
        return true;
    }

    private static bool CanCompileSimpleNestedLoopJoinShape(
        Select select,
        DatabaseSchema schema,
        out TableInfo leftTable,
        out TableInfo rightTable,
        out string? rejectionReason)
    {
        leftTable = null!;
        rightTable = null!;
        rejectionReason = null;

        if (select.From.Count != 2)
            return false;

        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Ctes is { Count: > 0 } ||
            select.Distinct ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.WindowDefs is { Count: > 0 } ||
            HasWindowFunction(select) ||
            HasAggregateFunction(select))
        {
            rejectionReason = "join SELECT shape is not supported by physical nested-loop codegen";
            return false;
        }

        if (!CanCompileSimpleLimit(select))
        {
            rejectionReason = "join LIMIT/OFFSET expression is not supported by physical nested-loop codegen";
            return false;
        }

        var left = select.From[0];
        var right = select.From[1];
        if (!IsSimpleBaseTableSource(left) || !IsSimpleBaseTableSource(right))
        {
            rejectionReason = "join source must be a base table for physical nested-loop codegen";
            return false;
        }

        if (left.Join != JoinType.None || left.JoinOn != null || left.JoinUsing != null)
        {
            rejectionReason = "first join source cannot carry a join predicate";
            return false;
        }

        if ((right.Join & (JoinType.Left | JoinType.Right | JoinType.Full | JoinType.Cross | JoinType.Natural | JoinType.Outer)) != 0 ||
            right.JoinUsing != null ||
            right.JoinOn == null)
        {
            rejectionReason = "only simple INNER JOIN ... ON is supported by physical nested-loop codegen";
            return false;
        }

        leftTable = schema.FindTable(left.TableName!, left.SchemaName ?? "main")!;
        rightTable = schema.FindTable(right.TableName!, right.SchemaName ?? "main")!;
        if (leftTable == null || rightTable == null)
        {
            rejectionReason = "join source table was not found";
            return false;
        }

        if (!CanCompileJoinExpression(right.JoinOn, select, leftTable, rightTable) ||
            !CanCompileJoinExpression(select.Where, select, leftTable, rightTable))
        {
            rejectionReason = "join predicate is not supported by physical nested-loop codegen";
            return false;
        }

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star)
            {
                rejectionReason = "join star projection is not supported by physical nested-loop codegen";
                return false;
            }

            if (column.Expression == null || !CanCompileJoinExpression(column.Expression, select, leftTable, rightTable))
            {
                rejectionReason = "join projection is not supported by physical nested-loop codegen";
                return false;
            }
        }

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
            {
                if (!CanCompileJoinExpression(item.Expr, select, leftTable, rightTable))
                {
                    rejectionReason = "join ORDER BY expression is not supported by physical nested-loop codegen";
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsSimpleBaseTableSource(FromItem from)
        => from.TableName != null &&
           from.SubSelect == null &&
           from.ValuesList == null &&
           from.FuncName == null;

    private static bool CanCompileJoinExpression(
        Expr? expression,
        Select select,
        TableInfo leftTable,
        TableInfo rightTable)
    {
        if (expression == null)
            return true;

        if (expression.Kind is ExprKind.Subquery or ExprKind.In_Select or ExprKind.Exists)
            return false;

        if (expression.Kind == ExprKind.Function &&
            (expression.Over != null || expression.Filter != null || SqlCompilerUtilities.AggNames.Contains(expression.Name ?? "")))
        {
            return false;
        }

        if (expression.Kind == ExprKind.Column)
        {
            if (expression.Name == null)
                return false;
            return TryResolveJoinColumn(expression, select, leftTable, rightTable);
        }

        if (expression.Kind == ExprKind.Rowid && expression.TableName != null)
            return MatchesSource(expression.TableName, select.From[0], leftTable) ||
                   MatchesSource(expression.TableName, select.From[1], rightTable);

        if (!CanCompileJoinExpression(expression.LeftExpr, select, leftTable, rightTable))
            return false;
        if (!CanCompileJoinExpression(expression.Filter, select, leftTable, rightTable))
            return false;

        if (expression.Args != null)
        {
            foreach (var arg in expression.Args)
            {
                if (!CanCompileJoinExpression(arg, select, leftTable, rightTable))
                    return false;
            }
        }

        return true;
    }

    private static bool TryResolveJoinColumn(
        Expr expression,
        Select select,
        TableInfo leftTable,
        TableInfo rightTable)
    {
        if (expression.TableName != null)
        {
            if (MatchesSource(expression.TableName, select.From[0], leftTable))
                return leftTable.FindColumn(expression.Name!) != null || IsRowidAlias(expression.Name!, leftTable);
            if (MatchesSource(expression.TableName, select.From[1], rightTable))
                return rightTable.FindColumn(expression.Name!) != null || IsRowidAlias(expression.Name!, rightTable);
            return false;
        }

        bool inLeft = leftTable.FindColumn(expression.Name!) != null || IsRowidAlias(expression.Name!, leftTable);
        bool inRight = rightTable.FindColumn(expression.Name!) != null || IsRowidAlias(expression.Name!, rightTable);
        return inLeft ^ inRight;
    }

    private static bool MatchesSource(string tableName, FromItem from, TableInfo table)
        => string.Equals(tableName, from.Alias ?? from.TableName, StringComparison.OrdinalIgnoreCase) ||
           string.Equals(tableName, table.Name, StringComparison.OrdinalIgnoreCase);

    private static void EmitJoinResult(
        Select select,
        SortState sort,
        VdbeBuilder b,
        CompileContext ctx,
        int skipRowLabel)
    {
        if (!sort.HasSort)
        {
            int directResultBase = b.AllocReg(select.Columns.Count);
            for (int i = 0; i < select.Columns.Count; i++)
                ExprCompiler.Compile(select.Columns[i].Expression!, directResultBase + i, ctx);
            b.AddOp2(Opcode.ResultRow, directResultBase, select.Columns.Count);
            return;
        }

        for (int i = 0; i < sort.OrderByCount; i++)
            ExprCompiler.Compile(select.OrderBy![i].Expr, sort.SortBase + i, ctx);

        bool prechecked = CanUseSorterCheck(select);
        if (prechecked)
            b.AddOp3(Opcode.SorterCheck, sort.Cursor, skipRowLabel, sort.SortBase);

        int resultBase = sort.SortBase + sort.OrderByCount;
        for (int i = 0; i < select.Columns.Count; i++)
            ExprCompiler.Compile(select.Columns[i].Expression!, resultBase + i, ctx);

        int insert = b.AddOp3(Opcode.SorterInsert, sort.Cursor, sort.SortBase, sort.OrderByCount + select.Columns.Count);
        if (prechecked)
            b.Vdbe.AOp[insert].P5 = 1;
    }

    private static void SetExpressionColumnNames(Select select, VdbeBuilder b)
    {
        b.SetNumCols(select.Columns.Count);
        for (int i = 0; i < select.Columns.Count; i++)
            b.SetColName(i, 0, select.Columns[i].Alias ?? StatementSerializer.ExprToSql(select.Columns[i].Expression));
    }
}
