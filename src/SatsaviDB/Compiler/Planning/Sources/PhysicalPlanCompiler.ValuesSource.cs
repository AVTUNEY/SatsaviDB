using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryCompileValuesSourceProjection(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (!CanCompileValuesSourceProjection(select, schema, out var from, out var table, out var projectedColumns, out var executionSelect))
            return false;

        EmitProgramHeader(b);

        const int cursor = 0;
        b.AllocCursor(cursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, cursor, 0);

        var ctx = CreateValuesSourceContext(b, schema, from, table, cursor);
        MaterializeValuesRows(from.ValuesList!, table.Columns.Count, cursor, b, ctx);

        int endLabel = b.MakeLabel();
        var needsSort = executionSelect.OrderBy is { Count: > 0 };
        var sort = EmitSortSetup(executionSelect, projectedColumns.Count, needsSort, ctx, b);
        var limit = EmitLimitSetup(executionSelect, ctx, b, endLabel);

        b.AddOp2(Opcode.Rewind, cursor, endLabel);
        int loopTop = b.Vdbe.NOp;
        int skipRowLabel = b.MakeLabel();

        if (executionSelect.Where != null)
        {
            if (!ExprCompiler.TryEmitJumpIfFalse(executionSelect.Where, skipRowLabel, ctx))
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(executionSelect.Where, condReg, ctx);
                b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
            }
        }

        EmitLimitBeforeRow(limit, sort, b, skipRowLabel);
        EmitOutputColumns(executionSelect, projectedColumns, cursor, sort, b, ctx, skipRowLabel);
        EmitLimitAfterRow(limit, sort, b, endLabel);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        EmitSortDrain(sort, projectedColumns.Count, limit, b);
        b.AddOp0(Opcode.Halt);

        SetColumnNames(executionSelect, projectedColumns, b);
        return true;
    }

    private static bool CanCompileValuesSourceProjection(
        Select select,
        DatabaseSchema schema,
        out FromItem from,
        out TableInfo table,
        out List<ColumnInfo> projectedColumns,
        out Select executionSelect)
    {
        from = null!;
        table = null!;
        projectedColumns = null!;
        executionSelect = select;

        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Ctes is { Count: > 0 } ||
            select.From.Count != 1 ||
            select.Columns.Count == 0 ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.WindowDefs is { Count: > 0 } ||
            !CanCompileSimpleLimit(select))
        {
            return false;
        }

        from = select.From[0];
        if (from.ValuesList == null ||
            from.TableName != null ||
            from.SchemaName != null ||
            from.SubSelect != null ||
            from.FuncName != null ||
            from.FuncArgs != null ||
            from.Join != JoinType.None ||
            from.JoinOn != null ||
            from.JoinUsing != null)
        {
            return false;
        }

        if (from.ValuesList.Count == 0)
            return false;

        int columnCount = from.ValuesList[0].Count;
        if (columnCount <= 0)
            return false;

        foreach (var row in from.ValuesList)
        {
            if (row.Count > columnCount)
                return false;
            foreach (var expr in row)
                if (!CanCompileValuesSourceExpression(expr, schema))
                    return false;
        }

        table = BuildValuesTableInfo(from, columnCount);

        if (select.Where != null && !CanCompileSingleTableExpression(select.Where, from, table))
            return false;

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
                if (!CanCompileSingleTableExpression(item.Expr, from, table))
                    return false;
        }

        foreach (var column in select.Columns)
        {
            if (column.Expression != null && !CanCompileSingleTableExpression(column.Expression, from, table))
                return false;
        }

        return TryBuildProjectionColumns(select, from, table, out executionSelect, out projectedColumns);
    }

    private static TableInfo BuildValuesTableInfo(FromItem from, int columnCount)
    {
        var table = new TableInfo
        {
            Name = from.Alias ?? "__values",
            Schema = "main",
            IsTransient = true,
        };

        for (int i = 0; i < columnCount; i++)
        {
            table.Columns.Add(new ColumnInfo
            {
                Name = from.ValuesColumns != null && i < from.ValuesColumns.Count
                    ? from.ValuesColumns[i]
                    : $"column{i + 1}",
                Index = i,
            });
        }

        return table;
    }

    private static CompileContext CreateValuesSourceContext(
        VdbeBuilder b,
        DatabaseSchema schema,
        FromItem from,
        TableInfo table,
        int cursor)
    {
        var ctx = new CompileContext
        {
            Builder = b,
            Schema = schema,
        };
        ctx.Tables.Add((from.Alias ?? table.Name, table, cursor));
        return ctx;
    }

    private static void MaterializeValuesRows(
        IReadOnlyList<List<Expr>> rows,
        int columnCount,
        int cursor,
        VdbeBuilder b,
        CompileContext ctx)
    {
        int rowidReg = b.AllocReg(1);
        int recordReg = b.AllocReg(1);
        int columnBase = b.AllocReg(columnCount);

        b.AddOp2(Opcode.Integer, 0, rowidReg);

        foreach (var row in rows)
        {
            for (int i = 0; i < columnCount; i++)
            {
                if (i < row.Count)
                    ExprCompiler.Compile(row[i], columnBase + i, ctx);
                else
                    b.AddOp2(Opcode.Null, 0, columnBase + i);
            }

            b.AddOp3(Opcode.MakeRecord, columnBase, columnCount, recordReg);
            b.AddOp2(Opcode.AddImm, rowidReg, 1);
            b.AddOp3(Opcode.Insert, cursor, recordReg, rowidReg);
        }
    }

    private static bool CanCompileValuesSourceExpression(Expr? expression, DatabaseSchema schema)
    {
        if (expression == null)
            return true;

        if (expression.Kind == ExprKind.Column)
            return IsTriggerPseudoColumnExpression(expression, schema);
        if (expression.Kind is ExprKind.Rowid or ExprKind.Subquery or ExprKind.In_Select or ExprKind.Exists)
            return false;

        if (expression.Kind == ExprKind.Function &&
            (expression.Over != null || expression.Filter != null || SqlCompilerUtilities.AggNames.Contains(expression.Name ?? "")))
        {
            return false;
        }

        if (!CanCompileValuesSourceExpression(expression.LeftExpr, schema))
            return false;
        if (!CanCompileValuesSourceExpression(expression.Filter, schema))
            return false;

        if (expression.Args != null)
            foreach (var arg in expression.Args)
                if (!CanCompileValuesSourceExpression(arg, schema))
                    return false;

        return true;
    }
}
