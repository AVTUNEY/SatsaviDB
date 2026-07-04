namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private static Select NormalizeForCompilation(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike)
    {
        select = QueryOptimizer.Optimize(select, caseSensitiveLike, schema);

        NormalizeRightJoins(select);
        JoinOrderPlanner.ApplyBestOrder(select, schema);
        TryReorderSelectiveInnerJoinGraph(select, schema);
        TryReorderTwoTableSelectiveInnerJoin(select, schema);
        TryReorderTwoTableAggregateJoin(select, schema);
        TryReorderThreeTableAggregateJoin(select, schema);

        return select;
    }
}
