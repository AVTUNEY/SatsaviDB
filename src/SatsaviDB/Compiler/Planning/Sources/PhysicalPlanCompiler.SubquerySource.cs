using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryCompileSubquerySourceProjection(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (!CanCompileSubquerySourceProjection(select, schema, out var from, out var table, out var projectedColumns, out var executionSelect))
            return false;

        EmitProgramHeader(b);

        const int cursor = 0;
        b.AllocCursor(cursor + 1);
        b.AddOp2(Opcode.OpenEphemeral, cursor, table.Columns.Count);
        b.AddOp4Str(Opcode.SubQueryEval, cursor, 0, 0, StatementSerializer.SelectToSql(from.SubSelect!));

        var ctx = CreateSubquerySourceContext(b, schema, from, table, cursor);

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

    private static bool CanCompileSubquerySourceProjection(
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
        if (from.SubSelect == null ||
            !string.IsNullOrEmpty(from.TableName) ||
            !string.IsNullOrEmpty(from.SchemaName) ||
            from.ValuesList != null ||
            from.ValuesColumns != null ||
            from.FuncName != null ||
            from.FuncArgs != null ||
            from.Join != JoinType.None ||
            from.JoinOn != null ||
            from.JoinUsing != null ||
            HasStarColumn(GetSubqueryResultShape(from.SubSelect)))
        {
            return false;
        }

        table = BuildSubquerySourceTableInfo(from, schema);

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

    private static TableInfo BuildSubquerySourceTableInfo(FromItem from, DatabaseSchema schema)
    {
        var source = GetSubqueryResultShape(from.SubSelect!);
        var table = new TableInfo
        {
            Name = from.Alias ?? "__subquery",
            Schema = "main",
            IsTransient = true,
        };

        var names = new List<string>(source.Columns.Count);
        for (int i = 0; i < source.Columns.Count; i++)
            names.Add(GetSubquerySourceColumnName(source.Columns[i], i));
        names = DerivedTableColumns.UniqueNames(names);

        for (int i = 0; i < source.Columns.Count; i++)
        {
            table.Columns.Add(new ColumnInfo
            {
                Name = names[i],
                Index = i,
                ResultAffinity = ResultAffinities.ColumnAffinity(from.SubSelect!, i, schema, null),
                Collation = ResultCollations.ColumnCollation(from.SubSelect!, i, schema, null),
            });
        }

        return table;
    }

    private static string GetSubquerySourceColumnName(ResultColumn column, int ordinal)
    {
        if (!string.IsNullOrEmpty(column.Alias))
            return column.Alias!;
        if (column.Expression?.Kind == ExprKind.Column && !string.IsNullOrEmpty(column.Expression.Name))
            return column.Expression.Name!;
        if (column.Expression != null)
            return StatementSerializer.ExprToSql(column.Expression);
        return $"column{ordinal + 1}";
    }

    private static bool HasStarColumn(Select select)
    {
        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star)
                return true;
        }
        return false;
    }

    private static Select GetSubqueryResultShape(Select source)
    {
        while (source.Prior != null)
            source = source.Prior;
        return source;
    }

    private static CompileContext CreateSubquerySourceContext(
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
}
