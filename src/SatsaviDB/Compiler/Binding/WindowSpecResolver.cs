using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class WindowSpecResolver
{
    public static void Resolve(Select select)
    {
        Dictionary<string, WindowSpec> named = WindowDictionaryPool.Rent();
        try
        {
            if (select.WindowDefs != null)
            {
                for (int i = 0; i < select.WindowDefs.Count; i++)
                {
                    (string name, WindowSpec spec) = select.WindowDefs[i];
                    if (i == 0)
                        spec.WindowName = null;
                    named[name] = Resolve(spec, named);
                }
            }

            foreach (ResultColumn column in select.Columns)
                ResolveCalls(column.Expression, named);
            if (select.OrderBy != null)
            {
                foreach (OrderByItem item in select.OrderBy)
                    ResolveCalls(item.Expr, named);
            }
        }
        finally
        {
            WindowDictionaryPool.Return(named);
        }

        select.WindowDefs = null;
    }

    private static void ResolveCalls(Expr? expr, Dictionary<string, WindowSpec> named)
    {
        if (expr == null)
            return;
        if (expr.Over != null)
        {
            expr.Over = Resolve(expr.Over, named);
            if (expr.Over.FrameType == WindowFrameType.Range &&
                (expr.Over.FrameStartOffset != null || expr.Over.FrameEndOffset != null) &&
                expr.Over.OrderBy is not { Count: 1 })
                throw new SatsaviException("RANGE with offset PRECEDING/FOLLOWING requires one ORDER BY expression");
        }

        expr.Args?.ForEach(arg => ResolveCalls(arg, named));
        ResolveCalls(expr.LeftExpr, named);
    }

    private static WindowSpec Resolve(WindowSpec spec, Dictionary<string, WindowSpec> named)
    {
        if (spec.WindowName == null)
            return spec;
        if (!named.TryGetValue(spec.WindowName, out WindowSpec? definition))
            throw new SatsaviException($"no such window: {spec.WindowName}");
        if (spec.IsReference)
            return AstCloner.Clone(definition);

        if (spec.PartitionBy != null)
            throw CannotOverride("PARTITION clause", spec.WindowName);
        if (definition.OrderBy != null && spec.OrderBy != null)
            throw CannotOverride("ORDER BY clause", spec.WindowName);
        if (definition.HasExplicitFrame)
            throw CannotOverride("frame specification", spec.WindowName);

        WindowSpec derived = AstCloner.Clone(spec);
        WindowSpec inherited = AstCloner.Clone(definition);
        derived.WindowName = null;
        derived.PartitionBy = inherited.PartitionBy;
        derived.OrderBy ??= inherited.OrderBy;
        return derived;
    }

    private static SatsaviException CannotOverride(string clause, string window)
        => new($"cannot override {clause} of window: {window}");
}
