using System.Collections.Generic;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private static bool IsAggCall(Expr? e) => SqlCompilerUtilities.IsAggCall(e);
    private static bool ContainsAggCall(Expr? e) => SqlCompilerUtilities.ContainsAggCall(e);
    private static void CollectAggCalls(Expr? expr, List<Expr> result) => SqlCompilerUtilities.CollectAggCalls(expr, result);
}
