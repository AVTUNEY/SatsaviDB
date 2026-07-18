using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private sealed record ConstantDerivedColumn(string Name, int SourceRegister);

    private static bool TryCompileConstantRowProjection(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (!CanCompileConstantRowProjection(select, schema))
            return false;

        EmitProgramHeader(b);

        var ctx = new CompileContext
        {
            Builder = b,
            Schema = schema
        };

        int endLabel = b.MakeLabel();
        var limit = EmitLimitSetup(select, ctx, b, endLabel);

        if (select.Where != null)
        {
            int whereReg = ctx.AllocTemp();
            ExprCompiler.Compile(select.Where, whereReg, ctx);
            b.AddOp2(Opcode.IfNot, whereReg, endLabel);
        }

        EmitLimitBeforeRow(limit, new SortState(-1, -1, 0), b, endLabel);

        int nCols = select.Columns.Count;
        int resultBase = b.AllocReg(nCols);
        for (int i = 0; i < nCols; i++)
            ExprCompiler.Compile(select.Columns[i].Expression!, resultBase + i, ctx);

        b.AddOp2(Opcode.ResultRow, resultBase, nCols);
        EmitLimitAfterRow(limit, new SortState(-1, -1, 0), b, endLabel);

        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);
        SetConstantRowColumnNames(select, b);
        return true;
    }

    private static bool TryCompileConstantDerivedTableProjection(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (!CanCompileConstantDerivedTableProjection(select, schema, out var from, out var source))
            return false;

        EmitProgramHeader(b);

        var ctx = new CompileContext
        {
            Builder = b,
            Schema = schema
        };

        int endLabel = b.MakeLabel();
        var limit = EmitLimitSetup(select, ctx, b, endLabel);
        EmitLimitBeforeRow(limit, new SortState(-1, -1, 0), b, endLabel);

        int sourceBase = b.AllocReg(source.Columns.Count);
        var sourceColumns = new ConstantDerivedColumn[source.Columns.Count];
        for (int i = 0; i < source.Columns.Count; i++)
        {
            ExprCompiler.Compile(source.Columns[i].Expression!, sourceBase + i, ctx);
            sourceColumns[i] = new ConstantDerivedColumn(GetConstantColumnName(source.Columns[i]), sourceBase + i);
        }

        int outputCount = CountConstantDerivedOutputColumns(select, sourceColumns);
        int resultBase = b.AllocReg(outputCount);
        if (!EmitConstantDerivedOutputColumns(select, from, sourceColumns, resultBase, b, ctx, out var outputNames))
            return false;

        b.AddOp2(Opcode.ResultRow, resultBase, outputCount);
        EmitLimitAfterRow(limit, new SortState(-1, -1, 0), b, endLabel);

        b.ResolveLabel(endLabel);
        b.AddOp0(Opcode.Halt);
        SetConstantDerivedColumnNames(outputNames, b);
        return true;
    }

    private static bool CanCompileConstantRowProjection(Select select, DatabaseSchema schema)
    {
        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Ctes is { Count: > 0 } ||
            select.From.Count != 0 ||
            select.Columns.Count == 0 ||
            select.Distinct ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.WindowDefs is { Count: > 0 } ||
            !CanCompileSimpleLimit(select))
        {
            return false;
        }

        foreach (var column in select.Columns)
        {
            if (column.IsStar || column.TableStar != null || column.Expression == null)
                return false;
            if (!CanCompileConstantExpression(column.Expression, schema))
                return false;
        }

        if (select.Where != null && !CanCompileConstantExpression(select.Where, schema))
            return false;

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
                if (!CanCompileConstantExpression(item.Expr, schema))
                    return false;
        }

        return true;
    }

    private static bool CanCompileConstantDerivedTableProjection(
        Select select,
        DatabaseSchema schema,
        out FromItem from,
        out Select source)
    {
        from = null!;
        source = null!;

        if (select.Prior != null ||
            select.CompoundOp != CompoundOp.None ||
            select.Ctes is { Count: > 0 } ||
            select.From.Count != 1 ||
            select.Columns.Count == 0 ||
            select.Distinct ||
            select.GroupBy is { Count: > 0 } ||
            select.Having != null ||
            select.WindowDefs is { Count: > 0 } ||
            select.Where != null ||
            select.OrderBy is { Count: > 0 } ||
            !CanCompileSimpleLimit(select))
        {
            return false;
        }

        from = select.From[0];
        if (from.SubSelect == null ||
            from.TableName != null ||
            from.SchemaName != null ||
            from.ValuesList != null ||
            from.ValuesColumns != null ||
            from.FuncName != null ||
            from.FuncArgs != null ||
            from.Join != JoinType.None ||
            from.JoinOn != null ||
            from.JoinUsing != null)
        {
            return false;
        }

        source = from.SubSelect;
        if (!CanCompilePlainConstantSource(source, schema))
            return false;

        foreach (var column in select.Columns)
        {
            if (column.TableStar != null &&
                !MatchesConstantDerivedTableName(column.TableStar, from))
            {
                return false;
            }

            if (IsConstantDerivedStarColumn(column, from))
                continue;

            if (column.Expression == null)
                return false;

            if (column.Expression.Kind == ExprKind.Column)
            {
                if (!TryResolveConstantDerivedColumn(column.Expression, from, source, out _))
                    return false;
                continue;
            }

            if (!CanCompileConstantExpression(column.Expression, schema))
                return false;
        }

        return true;
    }

    private static bool CanCompilePlainConstantSource(Select source, DatabaseSchema schema)
    {
        if (!CanCompileConstantRowProjection(source, schema))
            return false;

        return source.Where == null &&
               source.OrderBy is not { Count: > 0 } &&
               source.Limit == null &&
               source.Offset == null;
    }

    private static bool CanCompileConstantExpression(Expr? expression, DatabaseSchema schema)
    {
        if (expression == null)
            return true;

        if (expression.Kind == ExprKind.Column)
            return IsTriggerPseudoColumnExpression(expression, schema);

        if (expression.Kind is ExprKind.Star or ExprKind.Subquery or ExprKind.In_Select or ExprKind.Exists)
            return false;

        if (expression.Kind == ExprKind.Function &&
            (expression.Over != null ||
             expression.Filter != null ||
             SqlCompilerUtilities.AggNames.Contains(expression.Name ?? "")))
        {
            return false;
        }

        if (!CanCompileConstantExpression(expression.LeftExpr, schema))
            return false;
        if (!CanCompileConstantExpression(expression.Filter, schema))
            return false;

        if (expression.Args != null)
            foreach (var arg in expression.Args)
                if (!CanCompileConstantExpression(arg, schema))
                    return false;

        return true;
    }

    private static bool IsTriggerPseudoColumnExpression(Expr expression, DatabaseSchema schema)
    {
        if (expression.Kind != ExprKind.Column ||
            expression.TableName == null ||
            expression.Name == null ||
            schema.TriggerTableInfo == null)
        {
            return false;
        }

        bool hasPseudoRow =
            (string.Equals(expression.TableName, "NEW", StringComparison.OrdinalIgnoreCase) &&
             schema.TriggerNewRow != null) ||
            (string.Equals(expression.TableName, "OLD", StringComparison.OrdinalIgnoreCase) &&
             schema.TriggerOldRow != null);

        return hasPseudoRow &&
               schema.TriggerTableInfo.ColumnIndex(expression.Name) >= 0;
    }

    private static int CountConstantDerivedOutputColumns(
        Select select,
        IReadOnlyList<ConstantDerivedColumn> sourceColumns)
    {
        int count = 0;
        foreach (var column in select.Columns)
            count += IsConstantDerivedStarColumn(column, null) ? sourceColumns.Count : 1;
        return count;
    }

    private static bool EmitConstantDerivedOutputColumns(
        Select select,
        FromItem from,
        IReadOnlyList<ConstantDerivedColumn> sourceColumns,
        int resultBase,
        VdbeBuilder b,
        CompileContext ctx,
        out List<string> outputNames)
    {
        outputNames = new List<string>();
        int outputIndex = 0;

        foreach (var column in select.Columns)
        {
            if (IsConstantDerivedStarColumn(column, from))
            {
                for (int i = 0; i < sourceColumns.Count; i++)
                {
                    b.AddOp2(Opcode.SCopy, sourceColumns[i].SourceRegister, resultBase + outputIndex);
                    outputNames.Add(sourceColumns[i].Name);
                    outputIndex++;
                }

                continue;
            }

            if (column.Expression!.Kind == ExprKind.Column)
            {
                if (!TryResolveConstantDerivedColumn(column.Expression, from, sourceColumns, out var sourceIndex))
                    return false;

                b.AddOp2(Opcode.SCopy, sourceColumns[sourceIndex].SourceRegister, resultBase + outputIndex);
                outputNames.Add(column.Alias ?? sourceColumns[sourceIndex].Name);
                outputIndex++;
                continue;
            }

            ExprCompiler.Compile(column.Expression, resultBase + outputIndex, ctx);
            outputNames.Add(column.Alias ?? StatementSerializer.ExprToSql(column.Expression));
            outputIndex++;
        }

        return true;
    }

    private static bool TryResolveConstantDerivedColumn(
        Expr expression,
        FromItem from,
        Select source,
        out int sourceIndex)
    {
        var sourceColumns = new ConstantDerivedColumn[source.Columns.Count];
        for (int i = 0; i < source.Columns.Count; i++)
            sourceColumns[i] = new ConstantDerivedColumn(GetConstantColumnName(source.Columns[i]), -1);

        return TryResolveConstantDerivedColumn(expression, from, sourceColumns, out sourceIndex);
    }

    private static bool TryResolveConstantDerivedColumn(
        Expr expression,
        FromItem from,
        IReadOnlyList<ConstantDerivedColumn> sourceColumns,
        out int sourceIndex)
    {
        sourceIndex = -1;
        if (expression.Kind != ExprKind.Column || expression.Name == null)
            return false;

        if (expression.TableName != null &&
            !MatchesConstantDerivedTableName(expression.TableName, from))
        {
            return false;
        }

        for (int i = 0; i < sourceColumns.Count; i++)
        {
            if (!string.Equals(sourceColumns[i].Name, expression.Name, StringComparison.OrdinalIgnoreCase))
                continue;

            if (sourceIndex >= 0)
                return false;

            sourceIndex = i;
        }

        return sourceIndex >= 0;
    }

    private static bool MatchesConstantDerivedTableName(string name, FromItem from)
        => from.Alias != null &&
           string.Equals(name, from.Alias, StringComparison.OrdinalIgnoreCase);

    private static bool IsConstantDerivedStarColumn(ResultColumn column, FromItem? from)
    {
        if (column.IsStar || column.TableStar != null)
            return true;

        if (column.Expression?.Kind != ExprKind.Star)
            return false;

        return column.Expression.TableName == null ||
               from == null ||
               MatchesConstantDerivedTableName(column.Expression.TableName, from);
    }

    private static string GetConstantColumnName(ResultColumn column)
        => column.Alias ?? StatementSerializer.ExprToSql(column.Expression!);

    private static void SetConstantDerivedColumnNames(IReadOnlyList<string> outputNames, VdbeBuilder b)
    {
        b.SetNumCols(outputNames.Count);
        for (int i = 0; i < outputNames.Count; i++)
            b.SetColName(i, 0, outputNames[i]);
    }

    private static void SetConstantRowColumnNames(Select select, VdbeBuilder b)
    {
        b.SetNumCols(select.Columns.Count);
        for (int i = 0; i < select.Columns.Count; i++)
        {
            var column = select.Columns[i];
            string name = column.Alias ?? StatementSerializer.ExprToSql(column.Expression!);
            b.SetColName(i, 0, name);
        }
    }
}
