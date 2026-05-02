using System;
using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

public class HashJoinBuilder
{
    public class HashJoinKey
    {
        public int OuterCursor { get; set; }
        public int InnerCursor { get; set; }
        public List<Expr> OuterExprs { get; set; } = new();
        public List<Expr> InnerExprs { get; set; } = new();
        public string? Description { get; set; }

        public override string ToString() => Description ?? $"HashJoin(c{OuterCursor}=c{InnerCursor})";
    }
    
    public static HashJoinKey? TryExtractHashJoinKey(FromItem joinItem, int outerCursor, int innerCursor)
    {
        if (joinItem?.JoinOn == null) return null;

        var key = new HashJoinKey
        {
            OuterCursor = outerCursor,
            InnerCursor = innerCursor,
            Description = joinItem.JoinOn.ToString()
        };

        if (!ExtractEqualityPredicates(joinItem.JoinOn, key))
            return null;

        return key.OuterExprs.Count > 0 ? key : null;
    }
    
    private static bool ExtractEqualityPredicates(Expr expr, HashJoinKey key)
    {
        if (expr.Kind == ExprKind.Binary && expr.Name == "=")
        {
            var left = expr.LeftExpr;
            var right = expr.Args?[0];

            if (left != null && right != null)
            {
                if (IsColumnFromCursor(left, key.OuterCursor) && IsColumnFromCursor(right, key.InnerCursor))
                {
                    key.OuterExprs.Add(left);
                    key.InnerExprs.Add(right);
                    return true;
                }
                else if (IsColumnFromCursor(right, key.OuterCursor) && IsColumnFromCursor(left, key.InnerCursor))
                {
                    key.OuterExprs.Add(right);
                    key.InnerExprs.Add(left);
                    return true;
                }
            }
        }
        else if (expr.Kind == ExprKind.Binary && expr.Name == "and")
        {
            var left = expr.LeftExpr;
            var right = expr.Args?[0];

            bool leftOk = left != null && ExtractEqualityPredicates(left, key);
            bool rightOk = right != null && ExtractEqualityPredicates(right, key);

            return leftOk || rightOk;
        }

        return false;
    }
    
    private static bool IsColumnFromCursor(Expr expr, int cursor)
    {
        return expr?.Kind == ExprKind.Column && expr.TableName != null;
    }
    
    public static bool ShouldUseHashJoin(HashJoinKey? key, long outerCardinality, long innerCardinality)
    {
        if (key == null) return false;
        const long MIN_INNER_CARDINALITY = 1_000;
        const long MIN_OUTER_CARDINALITY = 100;

        return innerCardinality >= MIN_INNER_CARDINALITY &&
               outerCardinality >= MIN_OUTER_CARDINALITY;
    }
}
public class JoinStrategy
{
    public enum JoinType
    {
        NestedLoop,
        HashJoin,
        IndexedJoin,
        MergeJoin,
    }

    public JoinType Strategy { get; set; }
    public string? Description { get; set; }
    public long EstimatedCost { get; set; }
    public string? TableAlias { get; set; }
    public bool IsSelfJoin { get; set; }
    public bool IsOuterJoin { get; set; }

    public override string ToString() => $"{Strategy} (est: {EstimatedCost}ms, table: {TableAlias}, self-join: {IsSelfJoin}, outer: {IsOuterJoin})";
}
