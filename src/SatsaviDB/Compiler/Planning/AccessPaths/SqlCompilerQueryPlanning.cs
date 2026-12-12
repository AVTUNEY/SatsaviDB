using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal struct WhereTerm
{
    public string ColName = "";
    public string TableAlias = "";
    public string Op = "";
    public Expr ValueExpr = null!;
    public bool Reversed;
    public string? ExprSql;

    public WhereTerm() { }
}

internal sealed class QueryPlan
{
    public enum PlanType { FullScan, RowidEquality, RowidRange, IndexEquality, IndexRange, IndexIsNull, IndexMultiPoint, IndexLikePrefixRange }
    public PlanType Type = PlanType.FullScan;
    public WhereTerm? EqualityTerm;
    public WhereTerm? LowerBound;
    public WhereTerm? UpperBound;
    public string? LowerOp;
    public string? UpperOp;
    public string? IndexName;
    public List<WhereTerm>? IndexPrefixTerms;
    public List<WhereTerm> UsedTerms = new();
    public List<WhereTerm> RemainingTerms = new();
    public List<Expr>? InValues;
    public List<string>? LikePrefixes;
}

internal struct IndexJoinProbe
{
    public string IndexName = "";
    public Expr OuterKeyExpr = null!;
    public List<Expr>? OuterKeyExprs;
    public List<Execution.Affinity>? KeyAffinities;
    public int KeyColumnCount;
    public Expr? Residual;

    public IndexJoinProbe() { }
}

internal static class QueryPlanningHelpers
{
    public static string FlipOp(string op) => op switch
    {
        "<" => ">",
        "<=" => ">=",
        ">" => "<",
        ">=" => "<=",
        _ => op
    };

    public static List<WhereTerm> CollectWhereTerms(Expr? where)
    {
        var result = new List<WhereTerm>();
        if (where == null) return result;
        CollectWhereTermsRec(where, result);
        return result;
    }

    private static void CollectWhereTermsRec(Expr e, List<WhereTerm> result)
    {
        if (e.Kind == ExprKind.Binary &&
            string.Equals(e.Name, "AND", StringComparison.OrdinalIgnoreCase))
        {
            if (e.Args?.Count > 0 && e.Args[0] != null) CollectWhereTermsRec(e.Args[0], result);
            if (e.Args?.Count > 1 && e.Args[1] != null) CollectWhereTermsRec(e.Args[1], result);
            return;
        }
        if (e.Kind == ExprKind.Between && !e.Negated && e.Args?.Count == 3 && !HasCollatedOperand(e))
        {
            var col = e.Args[0];
            var lower = e.Args[1];
            var upper = e.Args[2];
            if (col.Kind == ExprKind.Column && IsComparableOperand(lower) && IsComparableOperand(upper))
            {
                result.Add(new WhereTerm
                {
                    ColName = col.Name ?? "",
                    TableAlias = col.TableName ?? "",
                    Op = ">=",
                    ValueExpr = lower
                });
                result.Add(new WhereTerm
                {
                    ColName = col.Name ?? "",
                    TableAlias = col.TableName ?? "",
                    Op = "<=",
                    ValueExpr = upper
                });
                return;
            }
        }
        var term = TryExtractColTerm(e);
        if (term != null) result.Add(term.Value);
    }

    private static WhereTerm? TryExtractColTerm(Expr e)
    {
        if (HasCollatedOperand(e))
            return null;

        if (e.Kind == ExprKind.In_List && !e.Negated)
        {
            var col = e.Args?.Count > 0 ? e.Args[0] : null;
            if (col?.Kind == ExprKind.Column && e.Args!.Count >= 2)
            {
                bool allLiteral = true;
                for (int i = 1; i < e.Args.Count; i++)
                    if (!IsLiteralOrParam(e.Args[i]) || IsInexactIndexKey(e.Args[i])) { allLiteral = false; break; }
                if (allLiteral)
                    return new WhereTerm { ColName = col.Name ?? "", TableAlias = col.TableName ?? "", Op = "IN", ValueExpr = e };
            }
            return null;
        }

        if (e.Kind == ExprKind.Like && !e.Negated)
        {
            var col = e.Args?.Count > 0 ? e.Args[0] : null;
            var pat = e.Args?.Count > 1 ? e.Args[1] : null;
            if (col?.Kind == ExprKind.Column && pat?.Kind == ExprKind.Lit_String)
            {
                string pattern = pat.StrVal ?? "";
                int pctPos = pattern.IndexOf('%');
                if (pctPos > 0 && pctPos == pattern.Length - 1 &&
                    pattern.IndexOf('_') < 0)
                {
                    string prefix = pattern[..pctPos];
                    return new WhereTerm
                    {
                        ColName    = col.Name ?? "",
                        TableAlias = col.TableName ?? "",
                        Op         = "LIKE_PREFIX",
                        ValueExpr  = new Expr { Kind = ExprKind.Lit_String, StrVal = prefix }
                    };
                }
            }
            return null;
        }

        if (e.Kind == ExprKind.IsNull)
        {
            var arg = e.Args?.Count > 0 ? e.Args[0] : null;
            if (arg?.Kind == ExprKind.Column)
                return new WhereTerm
                {
                    ColName = arg.Name ?? "",
                    TableAlias = arg.TableName ?? "",
                    Op = "IS NULL",
                    ValueExpr = new Expr { Kind = ExprKind.Lit_Null }
                };
            return null;
        }

        if (e.Kind != ExprKind.Binary) return null;
        string? op = e.Name switch
        {
            "=" => "=",
            "<" => "<",
            "<=" => "<=",
            ">" => ">",
            ">=" => ">=",
            _ => null,
        };
        if (op == null) return null;

        var lhs = e.Args?.Count > 0 ? e.Args[0] : null;
        var rhs = e.Args?.Count > 1 ? e.Args[1] : null;
        if (lhs == null || rhs == null) return null;

        if (lhs.Kind == ExprKind.Column && IsComparableOperand(rhs))
        {
            string name = lhs.Name ?? "";
            string alias = lhs.TableName ?? "";
            return new WhereTerm { ColName = name, TableAlias = alias, Op = op, ValueExpr = rhs };
        }

        if (rhs.Kind == ExprKind.Column && IsComparableOperand(lhs))
        {
            string name = rhs.Name ?? "";
            string alias = rhs.TableName ?? "";

            string flippedOp = op switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op };
            return new WhereTerm { ColName = name, TableAlias = alias, Op = flippedOp, ValueExpr = lhs, Reversed = true };
        }

        if (lhs.Kind == ExprKind.Function && IsComparableOperand(rhs))
        {
            string exprSql = StatementSerializer.ExprToSql(lhs).ToLowerInvariant();
            return new WhereTerm { ColName = "", TableAlias = "", Op = op, ValueExpr = rhs, ExprSql = exprSql };
        }

        if (rhs.Kind == ExprKind.Function && IsComparableOperand(lhs))
        {
            string exprSql = StatementSerializer.ExprToSql(rhs).ToLowerInvariant();
            string flippedOp = op switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op };
            return new WhereTerm { ColName = "", TableAlias = "", Op = flippedOp, ValueExpr = lhs, Reversed = true, ExprSql = exprSql };
        }

        return null;
    }

    public static bool TryBuildDistinctInValues(IReadOnlyList<Expr> values, out List<Expr> distinct)
    {
        distinct = new List<Expr>(values.Count);
        bool hasParameter = false;
        foreach (var value in values)
        {
            if (value.Collation != null || !IsLiteralOrParam(value) || IsInexactIndexKey(value))
                return false;
            if (value.Kind == ExprKind.Lit_Null)
                continue;
            if (value.Kind == ExprKind.Variable)
            {
                hasParameter = true;
                distinct.Add(value);
                continue;
            }

            bool duplicate = false;
            foreach (var kept in distinct)
            {
                if (SameIndexKeyLiteral(kept, value))
                {
                    duplicate = true;
                    break;
                }
            }

            if (!duplicate)
                distinct.Add(value);
        }

        return distinct.Count > 0 && (!hasParameter || distinct.Count == 1);
    }

    private static bool SameIndexKeyLiteral(Expr left, Expr right)
    {
        if (left.Kind == ExprKind.Variable || right.Kind == ExprKind.Variable)
            return false;

        if (left.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float &&
            right.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float)
        {
            if (left.Kind == ExprKind.Lit_Int && right.Kind == ExprKind.Lit_Int)
                return left.IntVal == right.IntVal;
            if (left.Kind == ExprKind.Lit_Float && right.Kind == ExprKind.Lit_Float)
                return left.FloatVal.Equals(right.FloatVal);

            long integer = left.Kind == ExprKind.Lit_Int ? left.IntVal : right.IntVal;
            double real = left.Kind == ExprKind.Lit_Float ? left.FloatVal : right.FloatVal;
            return real >= -9223372036854775808.0 && real < 9223372036854775808.0 &&
                   Math.Floor(real) == real && (long)real == integer;
        }

        return left.Kind == right.Kind &&
               left.Kind is ExprKind.Lit_String or ExprKind.Lit_Blob &&
               string.Equals(left.StrVal, right.StrVal, StringComparison.Ordinal);
    }

    private static bool HasCollatedOperand(Expr e)
    {
        if (!IndexInfo.IsBinaryCollation(e.Collation))
            return true;
        if (e.Args == null)
            return false;
        foreach (var arg in e.Args)
        {
            if (!IndexInfo.IsBinaryCollation(arg.Collation))
                return true;
        }
        return false;
    }

    private static bool IsComparableOperand(Expr e)
        => e.Kind != ExprKind.Lit_Null && IsLiteralOrParam(e) && !IsInexactIndexKey(e);

    public static bool IsInexactIndexKey(Expr e) => e.Kind switch
    {
        ExprKind.Lit_Int => e.IntVal >= MaxExactIndexInteger || e.IntVal <= -MaxExactIndexInteger,
        ExprKind.Lit_Float => Math.Abs(e.FloatVal) >= MaxExactIndexInteger,
        _ => false,
    };

    private const long MaxExactIndexInteger = 1L << 53;

    public static bool HasTextAffinity(ColumnInfo column)
    {
        string type = column.TypeName ?? "";
        if (type.Contains("INT", StringComparison.OrdinalIgnoreCase))
            return false;
        return type.Contains("CHAR", StringComparison.OrdinalIgnoreCase) ||
               type.Contains("CLOB", StringComparison.OrdinalIgnoreCase) ||
               type.Contains("TEXT", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsNonNullLiteral(Expr e)
        => e.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String or ExprKind.Lit_Blob;

    public static bool IsLiteralOrParam(Expr e)
        => e.Kind is ExprKind.Lit_Int or ExprKind.Lit_Float or ExprKind.Lit_String
                   or ExprKind.Lit_Blob or ExprKind.Lit_Null or ExprKind.Variable;

    public static bool IsIntegerPrimaryKey(ColumnInfo col)
        => col.PrimaryKey &&
           (col.TypeName ?? "").StartsWith("INT", StringComparison.OrdinalIgnoreCase);

    public static bool ExprRefsOnlyOuterCursors(Expr? e, int innerCursor, CompileContext ctx)
    {
        if (e == null) return true;
        switch (e.Kind)
        {
            case ExprKind.Column:
                {
                    var (cur, _) = ctx.ResolveColumn(e.TableName, e.Name ?? "");
                    if (cur >= innerCursor) return false;
                    break;
                }
            case ExprKind.Rowid:
                {
                    if (e.TableName == null) return false;
                    var (cur, _) = ctx.ResolveColumn(e.TableName, "rowid");
                    if (cur >= innerCursor) return false;
                    break;
                }
            case ExprKind.Subquery:
            case ExprKind.In_Select:
            case ExprKind.Exists:
                return false;
        }
        if (e.Args != null)
            foreach (var a in e.Args)
                if (!ExprRefsOnlyOuterCursors(a, innerCursor, ctx)) return false;
        return true;
    }

    public static Expr? TryGetRowidJoinProbe(
        Expr? joinOn, int innerCursor, TableInfo? innerTable, CompileContext ctx)
    {
        if (joinOn == null) return null;
        if (innerTable == null || innerTable.WithoutRowid) return null;
        if (innerTable.RootPage <= 0) return null;
        if (joinOn.Kind != ExprKind.Binary || joinOn.Name != "="
            || joinOn.Args == null || joinOn.Args.Count != 2) return null;

        bool IsInnerIpk(Expr e)
        {
            if (e.Kind == ExprKind.Rowid)
            {
                if (e.TableName == null) return false;
                var (cur, _) = ctx.ResolveColumn(e.TableName, "rowid");
                return cur == innerCursor;
            }
            if (e.Kind == ExprKind.Column)
            {
                var (cur, _, ci) = ctx.ResolveColumnFull(e.TableName, e.Name ?? "");
                if (cur != innerCursor) return false;
                return ci != null && IsIntegerPrimaryKey(ci);
            }
            return false;
        }

        var L = joinOn.Args[0];
        var R = joinOn.Args[1];
        if (IsInnerIpk(L) && ExprRefsOnlyOuterCursors(R, innerCursor, ctx)) return R;
        if (IsInnerIpk(R) && ExprRefsOnlyOuterCursors(L, innerCursor, ctx)) return L;
        return null;
    }
}
