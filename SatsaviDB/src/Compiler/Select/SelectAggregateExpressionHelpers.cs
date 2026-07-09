using System.Collections.Generic;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static bool IsAggCall(Expr? e) => SqlCompilerUtilities.IsAggCall(e);
    private static bool ContainsAggCall(Expr? e) => SqlCompilerUtilities.ContainsAggCall(e);
    private static void CollectAggCalls(Expr? expr, List<Expr> result) => SqlCompilerUtilities.CollectAggCalls(expr, result);
}
