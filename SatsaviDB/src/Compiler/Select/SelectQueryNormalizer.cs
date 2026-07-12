namespace SatsaviDB.Compiler;

internal static class SelectNormalizer
{
    public static Select NormalizeForCompilation(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike)
    {
        select = QueryOptimizer.Optimize(select, caseSensitiveLike, schema);
        PhysicalJoinReorderRules.Apply(select, schema);
        return select;
    }
}
