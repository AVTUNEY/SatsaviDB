using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static class SqlCompilerUtilities
{
    public static readonly HashSet<string> AggNames =
        new(StringComparer.OrdinalIgnoreCase)
        { "count", "sum", "total", "avg", "min", "max", "group_concat", "string_agg",
          "json_group_array", "json_group_object",
          "median", "percentile", "percentile_cont", "percentile_disc",
          "first", "last" };

    public static bool IsAggCall(Expr? e)
        => e != null && e.Kind == ExprKind.Function && e.Over == null && AggNames.Contains(e.Name ?? "");

    public static bool ContainsAggCall(Expr? e)
    {
        if (e == null) return false;
        if (IsAggCall(e)) return true;
        if (e.Args != null) foreach (var a in e.Args) if (ContainsAggCall(a)) return true;
        return false;
    }

    public static void CollectAggCalls(Expr? expr, List<Expr> result)
    {
        if (expr == null) return;
        if (IsAggCall(expr)) { result.Add(expr); return; }
        if (expr.Args != null)
            foreach (var arg in expr.Args)
                CollectAggCalls(arg, result);
    }
}
