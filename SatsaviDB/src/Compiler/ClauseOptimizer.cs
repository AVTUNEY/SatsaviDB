namespace SatsaviDB.Compiler;

public static class ClauseOptimizer
{
    public static bool IsSimpleCountStar(Select sel)
    {
        if (sel.Columns.Count != 1)
            return false;

        var resultCol = sel.Columns[0];
        
        if (resultCol.IsStar)
            return false;

        var expr = resultCol.Expression;
        if (expr == null)
            return false;

        if (expr.Kind != ExprKind.Function ||
            !string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase) ||
            expr.Args?.Count != 0)
            return false;

        if (sel.Where != null)
            return false;

        if (sel.GroupBy != null && sel.GroupBy.Count > 0)
            return false;

        if (sel.Having != null)
            return false;

        if (sel.From.Count != 1)
            return false;

        if (sel.Distinct)
            return false;

        var fromItem = sel.From[0];
        if (fromItem.TableName == null || fromItem.SubSelect != null || fromItem.ValuesList != null)
            return false;

        return true;
    }

    public static (bool isPrefix, string prefix)? DetectLikePrefix(string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return null;

        if (!pattern.EndsWith("%"))
            return null;
        int percentCount = 0;
        bool hasUnderscore = false;

        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];

            if (c == '%')
                percentCount++;
            else if (c == '_')
                hasUnderscore = true;
            else if (c == '\\' && i + 1 < pattern.Length)
                i++;
        }

        if (percentCount != 1 || hasUnderscore)
            return null;

        string prefix = pattern.Substring(0, pattern.Length - 1);

        if (prefix.Length < 2)
            return null;

        return (true, prefix);
    }

    public static Expr? ConvertLikePrefixToRange(Expr likeExpr, string prefix)
    {
        if (likeExpr.Args?.Count != 2)
            return null;

        var column = likeExpr.Args[0];

        var geExpr = new Expr
        {
            Kind = ExprKind.Binary,
            Name = ">=",
            Args = new List<Expr> { column, new Expr { Kind = ExprKind.Lit_String, StrVal = prefix } }
        };

        var ltExpr = new Expr
        {
            Kind = ExprKind.Binary,
            Name = "<",
            Args = new List<Expr>
            { 
                new Expr 
                { 
                    Kind = column.Kind,
                    Name = column.Name,
                    TableName = column.TableName
                },
                new Expr { Kind = ExprKind.Lit_String, StrVal = prefix + "~" }
            }
        };

        return new Expr
        {
            Kind = ExprKind.Binary,
            Name = "AND",
            Args = new List<Expr> { geExpr, ltExpr }
        };
    }

    public static int EstimatePredicateCost(Expr? expr)
    {
        if (expr == null)
            return 10;

        return expr.Kind switch
        {
            ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String or ExprKind.Lit_Null => 1,

            ExprKind.Binary => EstimateBinaryCost(expr),

            ExprKind.Function => 5,

            ExprKind.Column => 2,

            _ => 10
        };
    }

    private static int EstimateBinaryCost(Expr expr)
    {
        if (expr.Args?.Count != 2)
            return 10;

        var left = expr.Args[0];
        var right = expr.Args[1];

        bool leftLit = IsLiteral(left);
        bool rightLit = IsLiteral(right);
        bool leftCol = left.Kind == ExprKind.Column;
        bool rightCol = right.Kind == ExprKind.Column;
        bool leftFunc = ContainsFunction(left);
        bool rightFunc = ContainsFunction(right);

        if (leftLit && rightLit)
            return 1;

        if ((leftCol && rightLit) || (leftLit && rightCol))
            return 2;

        if (leftCol && rightCol)
            return 3;

        if ((leftCol || rightCol) && (leftFunc || rightFunc))
            return 4;

        return 5;
    }

    private static bool IsLiteral(Expr? e) =>
        e?.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String or ExprKind.Lit_Null;

    private static bool ContainsFunction(Expr? e)
    {
        if (e == null) return false;
        if (e.Kind == ExprKind.Function) return true;
        if (e.LeftExpr != null && ContainsFunction(e.LeftExpr)) return true;
        if (e.Args != null)
        {
            foreach (var arg in e.Args)
                if (ContainsFunction(arg))
                    return true;
        }
        return false;
    }

    public static Expr? ReorderAndPredicates(Expr? whereExpr)
    {
        if (whereExpr == null || whereExpr.Kind != ExprKind.Binary || whereExpr.Name != "AND")
            return whereExpr;

        var predicates = new List<Expr>();
        FlattenAndPredicates(whereExpr, predicates);

        if (predicates.Count < 2)
            return whereExpr;

        var sorted = predicates
            .Select(p => (cost: EstimatePredicateCost(p), pred: p))
            .OrderBy(x => x.cost)
            .Select(x => x.pred)
            .ToList();

        if (sorted.Count == 0)
            return whereExpr;

        var result = sorted[0];
        for (int i = 1; i < sorted.Count; i++)
        {
            result = new Expr
            {
                Kind = ExprKind.Binary,
                Name = "AND",
                Args = new List<Expr> { result, sorted[i] }
            };
        }

        return result;
    }

    private static void FlattenAndPredicates(Expr? expr, List<Expr> result)
    {
        if (expr == null)
            return;

        if (expr.Kind == ExprKind.Binary && expr.Name == "AND" && expr.Args?.Count == 2)
        {
            FlattenAndPredicates(expr.Args[0], result);
            FlattenAndPredicates(expr.Args[1], result);
        }
        else
        {
            result.Add(expr);
        }
    }

    public static bool CanUseTopKHeap(Select sel)
    {
        if (sel.Limit == null)
            return false;

        if (sel.OrderBy == null || sel.OrderBy.Count < 2)
            return false;

        if ((sel.GroupBy?.Count ?? 0) > 0 || sel.Having != null)
            return false;

        if (sel.Distinct)
            return false;

        return true;
    }
}
