using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryCompileTableValuedFunctionCountStar(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (!CanCompileTableValuedFunctionCountStar(select, schema, out var from, out var table))
            return false;

        EmitProgramHeader(b);

        const int cursor = 0;
        b.AllocCursor(cursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, cursor, 0);

        var ctx = CreateTableValuedFunctionContext(b, schema, from, table, cursor);
        EmitTableValuedFunctionOpen(from, cursor, b, ctx);

        int endLabel = b.MakeLabel();
        int countReg = b.AllocReg(1);
        b.AddOp2(Opcode.Integer, 0, countReg);
        b.AddOp2(Opcode.Rewind, cursor, endLabel);

        int loopTop = b.Vdbe.NOp;
        int skipRowLabel = b.MakeLabel();
        if (select.Where != null)
        {
            if (!ExprCompiler.TryEmitJumpIfFalse(select.Where, skipRowLabel, ctx))
            {
                int condReg = ctx.AllocTemp();
                ExprCompiler.Compile(select.Where, condReg, ctx);
                b.AddOp2(Opcode.IfNot, condReg, skipRowLabel);
            }
        }

        b.AddOp2(Opcode.AddImm, countReg, 1);
        b.ResolveLabel(skipRowLabel);
        b.AddOp2(Opcode.Next, cursor, loopTop);
        b.ResolveLabel(endLabel);
        b.AddOp2(Opcode.ResultRow, countReg, 1);
        b.AddOp0(Opcode.Halt);

        b.SetNumCols(1);
        b.SetColName(0, 0, select.Columns[0].Alias ?? "COUNT(*)");
        return true;
    }

    private static bool TryCompileTableValuedFunctionProjection(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (!CanCompileTableValuedFunctionProjection(select, schema, out var from, out var table, out var projectedColumns, out var executionSelect))
            return false;

        EmitProgramHeader(b);

        const int cursor = 0;
        b.AllocCursor(cursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, cursor, 0);

        var ctx = CreateTableValuedFunctionContext(b, schema, from, table, cursor);
        EmitTableValuedFunctionOpen(from, cursor, b, ctx);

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

    private static bool CanCompileTableValuedFunctionCountStar(
        Select select,
        DatabaseSchema schema,
        out FromItem from,
        out TableInfo table)
    {
        from = null!;
        table = null!;

        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Ctes is { Count: > 0 } ||
            select.From.Count != 1 ||
            select.Columns.Count != 1 ||
            select.Distinct ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.OrderBy is { Count: > 0 } ||
            select.Limit != null ||
            select.Offset != null ||
            select.WindowDefs is { Count: > 0 })
        {
            return false;
        }

        if (!IsCountStarResult(select.Columns[0]))
            return false;

        from = select.From[0];
        if (!TryBuildSupportedTableValuedFunctionTable(from, schema, out table))
            return false;

        if (select.Where != null && !CanCompileSingleTableExpression(select.Where, from, table))
            return false;

        return true;
    }

    private static bool CanCompileTableValuedFunctionProjection(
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
        if (!TryBuildSupportedTableValuedFunctionTable(from, schema, out table))
            return false;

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

    private static bool TryBuildSupportedTableValuedFunctionTable(
        FromItem from,
        DatabaseSchema schema,
        out TableInfo table)
    {
        table = null!;

        if (from.FuncName == null ||
            from.TableName != null ||
            from.SchemaName != null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.ValuesColumns != null ||
            from.Join != JoinType.None ||
            from.JoinOn != null ||
            from.JoinUsing != null)
        {
            return false;
        }

        if (!IsSupportedPhysicalTableValuedFunction(from.FuncName))
            return false;

        if (from.FuncArgs is { } functionArguments)
        {
            foreach (var arg in functionArguments)
                if (!CanCompileValuesSourceExpression(arg, schema))
                    return false;
        }

        table = MetadataCompiler.MakeTvfTableInfo(from.FuncName, from.Alias ?? from.FuncName);
        return true;
    }

    private static bool IsCountStarResult(ResultColumn column)
    {
        var expr = column.Expression;
        return expr?.Kind == ExprKind.Function &&
               string.Equals(expr.Name, "count", System.StringComparison.OrdinalIgnoreCase) &&
               expr.Args is { Count: 1 } &&
               expr.Args[0].Kind == ExprKind.Star;
    }

    private static bool IsSupportedPhysicalTableValuedFunction(string name)
        => string.Equals(name, "json_each", System.StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "json_tree", System.StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "jsonb_each", System.StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "jsonb_tree", System.StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "generate_series", System.StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "pragma_table_info", System.StringComparison.OrdinalIgnoreCase) ||
           string.Equals(name, "pragma_table_xinfo", System.StringComparison.OrdinalIgnoreCase);

    private static CompileContext CreateTableValuedFunctionContext(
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
        ctx.Tables.Add((from.Alias ?? from.FuncName, table, cursor));
        return ctx;
    }

    private static void EmitTableValuedFunctionOpen(
        FromItem from,
        int cursor,
        VdbeBuilder b,
        CompileContext ctx)
    {
        IReadOnlyList<Expr> args = from.FuncArgs is null
            ? Array.Empty<Expr>()
            : from.FuncArgs;
        int argBase = ctx.AllocTemp(System.Math.Max(args.Count, 1));
        for (int i = 0; i < args.Count; i++)
            ExprCompiler.Compile(args[i], argBase + i, ctx);
        if (args.Count == 0)
            b.AddOp2(Opcode.Null, 0, argBase);

        b.AddOp4Str(Opcode.TvfOpen, cursor, argBase, args.Count, from.FuncName!);
    }
}
