namespace SatsaviDB.Compiler;

public class QueryJoinPlanner
{
    private const long DEFAULT_CARDINALITY = 10_000;
    private const long MIN_HASH_CARDINALITY = 1_000;

    public static JoinStrategy[] PlanJoins(
        Select select,
        List<(int cursor, int rootPage, string alias, TableInfo ti)> tables,
        List<int> loopTops,
        List<Expr?> joinOnConds,
        DatabaseSchema schema,
        CompileContext ctx)
    {
        if (select.From.Count <= 1)
        {
            return new[] { new JoinStrategy { Strategy = JoinStrategy.JoinType.NestedLoop, Description = "Single table scan" } };
        }

        var strategies = new JoinStrategy[select.From.Count];
        
        strategies[0] = new JoinStrategy
        {
            Strategy = JoinStrategy.JoinType.NestedLoop,
            Description = "Outer table (always scanned fully)",
            EstimatedCost = EstimateCardinality(tables[0].ti),
            TableAlias = tables[0].alias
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
        var outerTable = tables[joinIndex - 1];
        var innerTable = tables[joinIndex];
        
        var strategy = new JoinStrategy
        {
            Strategy = JoinStrategy.JoinType.NestedLoop,
            Description = "Default nested-loop join",
            EstimatedCost = long.MaxValue,
            TableAlias = innerTable.alias,
            IsSelfJoin = DetectSelfJoin(outerTable, innerTable, joinCondition)
        };

        if (strategy.IsSelfJoin)
        {
            strategy.Strategy = JoinStrategy.JoinType.HashJoin;
            strategy.Description = "SELF-JOIN (using hash join for efficiency)";
            strategy.EstimatedCost = EstimateCardinality(innerTable.ti) * 2;
            return strategy;
        }

        if (joinCondition == null)
        {
            strategy.Description = "CROSS JOIN (no condition)";
            strategy.EstimatedCost = EstimateCardinality(outerTable.ti) * EstimateCardinality(innerTable.ti);
            return strategy;
        }

        if ((joinItem.Join & (JoinType.Left | JoinType.Full)) != 0)
        {
            strategy.Description = "LEFT/FULL JOIN (must use nested-loop)";
            strategy.EstimatedCost = EstimateCardinality(outerTable.ti) * EstimateCardinality(innerTable.ti);
            return strategy;
        }

        var hashKey = HashJoinBuilder.TryExtractHashJoinKey(joinItem, joinIndex - 1, joinIndex);
        if (hashKey != null && !HashKeyReferencesOuterTable(hashKey, joinIndex, ctx))
        {
            var outerCard = EstimateCardinality(outerTable.ti);
            var innerCard = EstimateCardinality(innerTable.ti);

            if (outerCard >= MIN_HASH_CARDINALITY || innerCard >= MIN_HASH_CARDINALITY)
            {
                strategy.Strategy = JoinStrategy.JoinType.HashJoin;
                strategy.Description = $"Hash join on {hashKey.OuterExprs.Count} key(s)";
                strategy.EstimatedCost = outerCard + innerCard; // Linear for hash
                return strategy;
            }
        }

        var indexProbe = TryFindIndexProbe(joinCondition, innerTable.ti, schema);
        if (indexProbe != null)
        {
            var outerCard = EstimateCardinality(outerTable.ti);
            var innerCard = EstimateCardinality(innerTable.ti);
            
            strategy.Strategy = JoinStrategy.JoinType.IndexedJoin;
            strategy.Description = $"Indexed join on {indexProbe.Value.IndexName}";
            strategy.EstimatedCost = (long)(outerCard * Math.Log10(Math.Max(2, innerCard)));
            return strategy;
        }

        var outerCard2 = EstimateCardinality(outerTable.ti);
        var innerCard2 = EstimateCardinality(innerTable.ti);
        strategy.Strategy = JoinStrategy.JoinType.NestedLoop;
        strategy.Description = "Nested-loop join (no better option found)";
        strategy.EstimatedCost = outerCard2 * innerCard2;

        return strategy;
    }
    
    private static bool DetectSelfJoin(
        (int cursor, int rootPage, string alias, TableInfo ti) outerTable,
        (int cursor, int rootPage, string alias, TableInfo ti) innerTable,
        Expr? joinCondition)
    {
        if (outerTable.ti?.Name == innerTable.ti?.Name)
        {
            return true;
        }

        if (joinCondition != null && outerTable.alias != null && innerTable.alias != null)
        {
            if (joinCondition.ToString()?.Contains(outerTable.alias) == true &&
                joinCondition.ToString()?.Contains(innerTable.alias) == true)
            {
                return false; // Different aliases, not self-join
            }
        }

        return false;
    }
    
    private static long EstimateCardinality(TableInfo? ti)
    {
        if (ti == null)
            return DEFAULT_CARDINALITY;
        
        if (ti.Name?.Contains("log") == true || ti.Name?.Contains("event") == true)
            return 100_000;
        
        if (ti.Name?.Contains("large") == true || ti.Name?.Contains("big") == true)
            return 50_000;

        return DEFAULT_CARDINALITY;
    }

    private static bool HashKeyReferencesOuterTable(
        HashJoinBuilder.HashJoinKey hashKey,
        int joinIndex,
        CompileContext ctx)
    {
        return false;
    }
    
    private static IndexJoinProbe? TryFindIndexProbe(
        Expr? joinCondition,
        TableInfo? ti,
        DatabaseSchema schema)
    {
        if (joinCondition == null || ti == null)
            return null;

        return null;
    }
}