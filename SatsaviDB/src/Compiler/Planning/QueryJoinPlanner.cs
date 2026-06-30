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
                strategy.EstimatedCost = outerCard + innerCard;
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
            var condStr = joinCondition.ToString();
            if (condStr?.Contains(outerTable.alias) == true &&
                condStr.Contains(innerTable.alias))
            {
                return false;
            }
        }

        return false;
    }

    private static long EstimateCardinality(TableInfo? ti)
    {
        if (ti == null)
            return DEFAULT_CARDINALITY;


        var stats = GlobalConfig.Instance.Statistics.GetTableStatistics(ti.Name);
        if (stats != null && stats.RowCount > 0)
        {
            return stats.RowCount;
        }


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


        var equalityPredicates = ExtractEqualityPredicates(joinCondition);
        if (equalityPredicates.Count == 0)
            return null;


        var tableIndices = schema.IndexesForTable(ti.Name ?? "");
        if (tableIndices.Count == 0)
            return null;

        if (equalityPredicates.Count == 1)
        {
            var pred = equalityPredicates[0];
            IndexInfo? index = null;
            for (int i = 0; i < tableIndices.Count; i++)
            {
                var idx = tableIndices[i];
                if (idx.Columns.Count == 1 &&
                    string.Equals(idx.Columns[0], pred.ColumnName, StringComparison.OrdinalIgnoreCase))
                { index = idx; break; }
            }

            if (index != null)
            {
                return new IndexJoinProbe
                {
                    IndexName = index.Name,
                    OuterKeyExpr = pred.Expression,
                    OuterKeyExprs = new List<Expr> { pred.Expression },
                    KeyColumnCount = 1,
                    Residual = null
                };
            }
        }

        if (equalityPredicates.Count > 1)
        {
            IndexInfo? index = null;
            for (int i = 0; i < tableIndices.Count; i++)
            {
                var idx = tableIndices[i];
                if (idx.Columns.Count < equalityPredicates.Count) continue;
                bool match = true;
                for (int j = 0; j < equalityPredicates.Count; j++)
                {
                    if (!string.Equals(idx.Columns[j], equalityPredicates[j].ColumnName, StringComparison.OrdinalIgnoreCase))
                    { match = false; break; }
                }
                if (match) { index = idx; break; }
            }

            if (index != null)
            {
                var keyExprs = new List<Expr>(equalityPredicates.Count);
                for (int i = 0; i < equalityPredicates.Count; i++)
                    keyExprs.Add(equalityPredicates[i].Expression);

                return new IndexJoinProbe
                {
                    IndexName = index.Name,
                    OuterKeyExpr = equalityPredicates[0].Expression,
                    OuterKeyExprs = keyExprs,
                    KeyColumnCount = equalityPredicates.Count,
                    Residual = null
                };
            }
        }

        return null;
    }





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
