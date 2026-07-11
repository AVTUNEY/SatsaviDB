using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool TryCompileConstantRowProjection(
        Select select,
        VdbeBuilder b,
        DatabaseSchema schema)
    {
        if (!CanCompileConstantRowProjection(select))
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

    private static bool CanCompileConstantRowProjection(Select select)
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
            if (!CanCompileConstantExpression(column.Expression))
                return false;
        }

        if (select.Where != null && !CanCompileConstantExpression(select.Where))
            return false;

        if (select.OrderBy != null)
        {
            foreach (var item in select.OrderBy)
                if (!CanCompileConstantExpression(item.Expr))
                    return false;
        }

        return true;
    }

    private static bool CanCompileConstantExpression(Expr? expression)
    {
        if (expression == null)
            return true;

        if (expression.Kind is ExprKind.Column or ExprKind.Star or ExprKind.Subquery or ExprKind.In_Select or ExprKind.Exists)
            return false;

        if (expression.Kind == ExprKind.Function &&
            (expression.Over != null ||
             expression.Filter != null ||
             SqlCompilerUtilities.AggNames.Contains(expression.Name ?? "")))
        {
            return false;
        }

        if (!CanCompileConstantExpression(expression.LeftExpr))
            return false;
        if (!CanCompileConstantExpression(expression.Filter))
            return false;

        if (expression.Args != null)
            foreach (var arg in expression.Args)
                if (!CanCompileConstantExpression(arg))
                    return false;

        return true;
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
