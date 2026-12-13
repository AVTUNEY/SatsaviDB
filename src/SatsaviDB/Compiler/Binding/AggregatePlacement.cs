using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class AggregatePlacement
{
    internal static void Check(Select select)
    {
        foreach (ResultColumn column in select.Columns)
            RejectNestedAggregates(column.Expression);
        RejectNestedAggregates(select.Having);
        foreach (OrderByItem item in select.OrderBy ?? [])
            RejectNestedAggregates(item.Expr);
        foreach (FromItem item in select.From)
            RejectAggregates(item.JoinOn, static name => $"misuse of aggregate function {name}()");
        RejectAggregates(select.Where, static name => $"misuse of aggregate function {name}()");
        if (select.GroupBy is { Count: > 0 } groupBy)
        {
            foreach (Expr term in groupBy)
                RejectAggregates(term, static _ => "aggregate functions are not allowed in the GROUP BY clause");
            return;
        }

        if (select.Having != null && !select.Columns.Exists(column => SqlCompilerUtilities.ContainsAggCall(column.Expression)))
            throw new SatsaviException("HAVING clause on a non-aggregate query");
    }

    private static void RejectNestedAggregates(Expr? expression)
    {
        var calls = new List<Expr>();
        SqlCompilerUtilities.CollectAggCalls(expression, calls);
        foreach (Expr call in calls)
        {
            foreach (Expr argument in call.Args ?? [])
                RejectAggregates(argument, static name => $"misuse of aggregate function {name}()");
            RejectAggregates(call.Filter, static name => $"misuse of aggregate function {name}()");
        }
    }

    internal static void RejectAggregates(Expr? expression, System.Func<string, string> message)
    {
        if (!SqlCompilerUtilities.ContainsAggCall(expression))
            return;
        var calls = new List<Expr>();
        SqlCompilerUtilities.CollectAggCalls(expression, calls);
        if (calls.Count > 0)
            throw new SatsaviException(message(calls[0] is FunctionCallExpr { Spelling: { } spelling } ? spelling : calls[0].Name ?? ""));
    }
}
