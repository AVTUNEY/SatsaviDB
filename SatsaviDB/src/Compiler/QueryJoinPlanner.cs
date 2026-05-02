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
            var hashKeyy = HashJoinBuilder.TryExtractHashJoinKey(joinItem, joinIndex - 1, joinIndex);
            if (hashKeyy != null && !HashKeyReferencesOuterTable(hashKeyy, joinIndex, ctx))
            {
                var outerCard = EstimateCardinality(outerTable.ti);
                var innerCard = EstimateCardinality(innerTable.ti);

                if (outerCard >= MIN_HASH_CARDINALITY || innerCard >= MIN_HASH_CARDINALITY)
                {
                    strategy.Strategy = JoinStrategy.JoinType.HashJoin;
                    strategy.Description = $"LEFT/FULL OUTER HASH JOIN on {hashKeyy.OuterExprs.Count} key(s)";
                    strategy.EstimatedCost = outerCard + innerCard;
                    strategy.IsOuterJoin = true;
                    return strategy;
                }
            }
            
            strategy.Description = "LEFT/FULL JOIN (hash join unavailable, using nested-loop)";
            strategy.EstimatedCost = EstimateCardinality(outerTable.ti) * EstimateCardinality(innerTable.ti);
            strategy.IsOuterJoin = true;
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

        // Check if we have statistics from ANALYZE
        var stats = GlobalConfig.Instance.Statistics.GetTableStatistics(ti.Name);
        if (stats != null && stats.RowCount > 0)
        {
            return stats.RowCount;
        }

        // Fall back to heuristics if no statistics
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
        if (joinCondition == null || ti == null || schema == null)
            return null;

        // Extract equality predicates from join condition
        var equalityPredicates = ExtractEqualityPredicates(joinCondition);
        if (equalityPredicates.Count == 0)
            return null;

        // Get all indices for this table
        var tableIndices = schema.IndexesForTable(ti.Name ?? "").ToList();
        if (tableIndices.Count == 0)
            return null;

        // Try to find an index matching these predicates
        // First, try single-column matches (fastest)
        if (equalityPredicates.Count == 1)
        {
            var pred = equalityPredicates[0];
            var index = tableIndices
                .FirstOrDefault(idx => 
                    idx.Columns.Count == 1 && 
                    string.Equals(idx.Columns[0], pred.ColumnName, StringComparison.OrdinalIgnoreCase));
            
            if (index != null)
            {
                return new IndexJoinProbe
                {
                    IndexName = index.Name,
                    OuterKeyExpr = pred.Expression,
                    Residual = null
                };
            }
        }

        // Try composite index match - columns must match in order
        if (equalityPredicates.Count > 1)
        {
            var index = tableIndices
                .FirstOrDefault(idx =>
                {
                    if (idx.Columns.Count < equalityPredicates.Count)
                        return false;

                    // Check if index columns match the predicate columns in order
                    for (int i = 0; i < equalityPredicates.Count; i++)
                    {
                        if (!string.Equals(idx.Columns[i], equalityPredicates[i].ColumnName, StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                    return true;
                });

            if (index != null)
            {
                return new IndexJoinProbe
                {
                    IndexName = index.Name,
                    OuterKeyExpr = equalityPredicates[0].Expression, // First predicate as key
                    Residual = null // Could build residual from remaining predicates
                };
            }
        }

        return null;
    }

    /// <summary>
    /// Extract equality predicates from join condition
    /// Returns list of (columnName, expression) tuples
    /// </summary>
    private static List<(string ColumnName, Expr Expression)> ExtractEqualityPredicates(Expr expr)
    {
        var predicates = new List<(string, Expr)>();

        if (expr.Kind == ExprKind.Binary && expr.Name == "=")
        {
            var left = expr.LeftExpr;
            var right = expr.Args?[0];

            if (left?.Kind == ExprKind.Column && left.Name != null)
            {
                predicates.Add((left.Name, right ?? expr));
            }
            else if (right?.Kind == ExprKind.Column && right.Name != null)
            {
                predicates.Add((right.Name, left ?? expr));
            }
        }
        else if (expr.Kind == ExprKind.Binary && expr.Name == "and")
        {
            var left = expr.LeftExpr;
            var right = expr.Args?[0];

            if (left != null)
                predicates.AddRange(ExtractEqualityPredicates(left));
            if (right != null)
                predicates.AddRange(ExtractEqualityPredicates(right));
        }

        return predicates;
    }
}