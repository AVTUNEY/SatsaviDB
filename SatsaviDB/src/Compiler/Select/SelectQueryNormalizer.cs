namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static Select NormalizeForCompilation(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike)
    {
        select = QueryOptimizer.Optimize(select, caseSensitiveLike);

        NormalizeRightJoins(select);
        TryReorderTwoTableAggregateJoin(select, schema);
        TryReorderThreeTableAggregateJoin(select, schema);

        return select;
    }
}
