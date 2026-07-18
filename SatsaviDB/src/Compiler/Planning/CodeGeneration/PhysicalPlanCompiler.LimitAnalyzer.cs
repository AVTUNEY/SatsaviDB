namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static bool CanCompileSimpleLimit(Select select)
    {
        if (select.WithTies)
            return false;

        if (select.Limit != null && !IsNonNegativeIntegerLiteral(select.Limit))
            return false;

        if (select.Offset != null && !IsNonNegativeIntegerLiteral(select.Offset))
            return false;

        return select.Offset == null || select.Limit != null;
    }

    private static bool IsNonNegativeIntegerLiteral(Expr expr)
        => expr.Kind == ExprKind.Lit_Int && expr.IntVal >= 0;
}
