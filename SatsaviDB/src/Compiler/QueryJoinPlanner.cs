namespace SatsaviDB.Compiler;

public class QueryJoinPlanner
{
    public static JoinStrategy[] PlanJoins(
        Select select,
        List<(int cursor, int rootPage, string alias, TableInfo ti)> tables,
        List<int> loopTops,
        List<Expr?> joinOnConds,
        DatabaseSchema schema,
        CompileContext ctx)
    {
        var strategies = new JoinStrategy[select.From.Count];
        strategies[0] = new JoinStrategy
        {
            Strategy = JoinStrategy.JoinType.NestedLoop,
            Description = "Outer table (always scanned fully)"
        };

        for (int i = 1; i < select.From.Count; i++)
        {
            var strategy = DetermineBestJoinStrategy(
                select.From[i],
                joinOnConds[i],
                i,
                tables,
                schema,
                ctx);

            strategies[i] = strategy;
        }

        return strategies;
    }

    private static JoinStrategy DetermineBestJoinStrategy(
        FromItem joinItem,
        Expr? joinCondition,
        int joinIndex,
        List<(int cursor, int rootPage, string alias, TableInfo ti)> tables,
        DatabaseSchema schema,
        CompileContext ctx)
    {
        var strategy = new JoinStrategy
        {
            Strategy = JoinStrategy.JoinType.NestedLoop,
            Description = "Default nested-loop join",
            EstimatedCost = 1000
        };

        if (joinCondition == null)
        {
            strategy.Description = "CROSS JOIN (no condition)";
            return strategy;
        }

        if ((joinItem.Join & (JoinType.Left | JoinType.Full)) != 0)
        {
            strategy.Description = "LEFT/FULL JOIN (use nested-loop for now)";
            return strategy;
        }

        var hashKey = HashJoinBuilder.TryExtractHashJoinKey(joinItem, joinIndex - 1, joinIndex);
        if (hashKey == null)
        {
            strategy.Description = "No equijoin predicates (cannot hash join)";
            return strategy;
        }

        if (HashKeyReferencesOuterTable(hashKey, joinIndex, ctx))
        {
            strategy.Description = "Correlated inner expressions (cannot hash join)";
            return strategy;
        }

        var outerCard = EstimateCardinality(tables[joinIndex - 1].ti);
        var innerCard = EstimateCardinality(tables[joinIndex].ti);

        if (!HashJoinBuilder.ShouldUseHashJoin(hashKey, outerCard, innerCard))
        {
            strategy.Description = $"Tables too small for hash join (outer: {outerCard}, inner: {innerCard})";
            strategy.EstimatedCost = (long)(outerCard * innerCard / 100); // Rough estimate
            return strategy;
        }

        var indexProbe = TryFindIndexProbe(joinCondition, tables[joinIndex].ti, schema);
        if (indexProbe != null)
        {
            strategy.Strategy = JoinStrategy.JoinType.IndexedJoin;
            strategy.Description = $"Indexed join on {indexProbe.Value.IndexName}";
            strategy.EstimatedCost = (long)(outerCard * Math.Log(innerCard)); // Log scale
            return strategy;
        }

        strategy.Strategy = JoinStrategy.JoinType.HashJoin;
        strategy.Description = $"Hash join ({hashKey.OuterExprs.Count} key(s))";
        strategy.EstimatedCost = (long)(outerCard + innerCard); // Linear scale

        return strategy;
    }

    private static bool HashKeyReferencesOuterTable(
        HashJoinBuilder.HashJoinKey hashKey,
        int joinIndex,
        CompileContext ctx)
    {
        return false;
    }
    
    private static long EstimateCardinality(TableInfo ti)
    {
        if (ti == null) return 1000;
        return 1000;
    }
    
    private static IndexJoinProbe? TryFindIndexProbe(
        Expr? joinCondition,
        TableInfo ti,
        DatabaseSchema schema)
    {
        if (joinCondition == null || ti == null)
            return null;
        return null;
    }
}