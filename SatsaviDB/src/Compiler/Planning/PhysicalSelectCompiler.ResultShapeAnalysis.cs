using System.Collections.Generic;

namespace SatsaviDB.Compiler;

// Specialized physical-plan emission for SELECT shapes not handled by the generic node emitter.
internal static partial class PhysicalSelectCompiler
{
    private sealed class PhysicalResultShape
    {
        public required List<ResultColumn> ResultExprs { get; init; }
        public int ColumnCount => ResultExprs.Count;
        public bool IsAggregate { get; init; }
        public bool HasWindowFunctions { get; init; }
    }

    private static PhysicalResultShape AnalyzePhysicalResultShape(Select sel, CompileContext ctx)
    {
        var resultExprs = ExpandResultColumns(sel.Columns, ctx);

        ResolveOrderByAliases(sel.OrderBy, resultExprs);
        ResolveGroupByOrdinals(sel.GroupBy, resultExprs);
        ResolveWindowNames(sel, resultExprs);

        bool isAgg = sel.GroupBy != null && sel.GroupBy.Count > 0;
        bool hasWindowFuncs = false;
        foreach (var re in resultExprs)
        {
            if (!isAgg && ContainsAggCall(re.Expression))
                isAgg = true;

            if (!hasWindowFuncs && HasWindowFunc(re.Expression))
                hasWindowFuncs = true;

            if (isAgg && hasWindowFuncs)
                break;
        }

        return new PhysicalResultShape
        {
            ResultExprs = resultExprs,
            IsAggregate = isAgg,
            HasWindowFunctions = hasWindowFuncs
        };
    }

    private static void ResolveWindowNames(Select sel, List<ResultColumn> resultExprs)
    {
        if (sel.WindowDefs == null || sel.WindowDefs.Count == 0)
            return;

        var namedWindows = WindowDictionaryPool.Rent();
        foreach (var (wname, wspec) in sel.WindowDefs)
            namedWindows[wname] = wspec;

        foreach (var re in resultExprs)
            ResolveWindowNames(re.Expression, namedWindows);

        WindowDictionaryPool.Return(namedWindows);
    }
}
