using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static class AccessPathPlanner
{
    public static QueryPlan Plan(
        List<WhereTerm> terms,
        string alias,
        TableInfo table,
        DatabaseSchema schema,
        bool caseSensitiveLike = false,
        List<WhereTerm>? exactKeyTerms = null)
    {
        var plan = new QueryPlan();
        plan.RemainingTerms.AddRange(terms);

        ColumnInfo? pkCol = null;
        foreach (var col in table.Columns)
        {
            if (QueryPlanningHelpers.IsIntegerPrimaryKey(col))
            {
                pkCol = col;
                break;
            }
        }

        if (pkCol != null)
        {
            WhereTerm? eqTerm = null;
            WhereTerm? lbTerm = null;
            WhereTerm? ubTerm = null;
            foreach (var t in terms)
            {
                if (!string.Equals(t.ColName, pkCol.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(t.TableAlias) &&
                    !string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (t.Op == "=") { eqTerm = t; break; }
                if ((t.Op == ">=" || t.Op == ">") && lbTerm == null) lbTerm = t;
                else if ((t.Op == "<=" || t.Op == "<") && ubTerm == null) ubTerm = t;
            }

            if (eqTerm != null)
            {
                plan.Type = QueryPlan.PlanType.RowidEquality;
                plan.EqualityTerm = eqTerm;
                plan.UsedTerms.Add(eqTerm.Value);
                plan.RemainingTerms.Remove(eqTerm.Value);
                return plan;
            }

            if (lbTerm != null || ubTerm != null)
            {
                plan.Type = QueryPlan.PlanType.RowidRange;
                plan.LowerBound = lbTerm;
                plan.UpperBound = ubTerm;
                plan.LowerOp = lbTerm?.Op;
                plan.UpperOp = ubTerm?.Op;
                if (lbTerm != null) { plan.UsedTerms.Add(lbTerm.Value); plan.RemainingTerms.Remove(lbTerm.Value); }
                if (ubTerm != null) { plan.UsedTerms.Add(ubTerm.Value); plan.RemainingTerms.Remove(ubTerm.Value); }
                return plan;
            }
        }

        QueryPlan? bestIndexPlan = null;
        int bestIndexCost = int.MaxValue;
        var indexTerms = WithoutNonTextLikePrefixTerms(terms, table);

        foreach (var idx in schema.IndexesForTable(table))
        {
            if (idx.Columns.Count == 0)
                continue;
            if (!IndexUsability.IsPartialPredicateImplied(idx, terms, alias))
                continue;

            var candidateTerms = idx.UsesCollatedOrder && exactKeyTerms is { Count: > 0 }
                ? WithExactKeyTerms(indexTerms, exactKeyTerms, table)
                : indexTerms;
            if (TryBuildCompositeIndexPlan(idx, candidateTerms, alias, plan, out var compositePlan))
            {
                int cost = ScoreIndexPlan(compositePlan, idx);
                if (cost < bestIndexCost)
                {
                    bestIndexCost = cost;
                    bestIndexPlan = compositePlan;
                }
            }

            if (TryBuildSingleColumnIndexPlan(idx, candidateTerms, alias, plan, caseSensitiveLike, out var singlePlan))
            {
                int cost = ScoreIndexPlan(singlePlan, idx);
                if (cost < bestIndexCost)
                {
                    bestIndexCost = cost;
                    bestIndexPlan = singlePlan;
                }
            }
        }

        return bestIndexPlan ?? plan;
    }

    private static List<WhereTerm> WithExactKeyTerms(List<WhereTerm> terms, List<WhereTerm> exactKeyTerms, TableInfo table)
    {
        var combined = new List<WhereTerm>(terms.Count + exactKeyTerms.Count);
        combined.AddRange(terms);
        combined.AddRange(WithoutNonTextLikePrefixTerms(exactKeyTerms, table));
        return combined;
    }

    private static List<WhereTerm> WithoutNonTextLikePrefixTerms(List<WhereTerm> terms, TableInfo table)
    {
        List<WhereTerm>? filtered = null;
        for (int i = 0; i < terms.Count; i++)
        {
            var term = terms[i];
            bool keep = term.Op != "LIKE_PREFIX" ||
                (table.FindColumn(term.ColName) is { } column && QueryPlanningHelpers.HasTextAffinity(column));
            if (!keep && filtered == null)
                filtered = terms.GetRange(0, i);
            else if (keep && filtered != null)
                filtered.Add(term);
        }

        return filtered ?? terms;
    }

    private static bool TryBuildSingleColumnIndexPlan(
        IndexInfo idx,
        List<WhereTerm> terms,
        string alias,
        QueryPlan basePlan,
        bool caseSensitiveLike,
        out QueryPlan indexPlan)
    {
        indexPlan = basePlan;

        string firstCol = idx.Columns[0];
        var firstExpr = idx.ColumnExprs.Count > 0 ? idx.ColumnExprs[0] : null;
        bool isExprIdx = firstExpr != null;
        string? firstCollation = idx.UsesCollatedOrder ? idx.KeyCollation(0) : null;
        if (isExprIdx && firstCollation != null)
            return false;
        string firstExprSql = isExprIdx ? StatementSerializer.ExprToSql(firstExpr).ToLowerInvariant() : "";

        WhereTerm? eqTerm = null;
        WhereTerm? lbTerm = null;
        WhereTerm? ubTerm = null;
        WhereTerm? nullTerm = null;
        WhereTerm? inTerm = null;
        WhereTerm? likePrefixTerm = null;

        foreach (var t in terms)
        {
            bool colMatch = isExprIdx
                ? t.ExprSql != null && string.Equals(t.ExprSql, firstExprSql, StringComparison.OrdinalIgnoreCase)
                : string.Equals(t.ColName, firstCol, StringComparison.OrdinalIgnoreCase);

            if (!colMatch || (!string.IsNullOrEmpty(t.TableAlias) && !string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase)))
                continue;

            if (t.Op == "=" && eqTerm == null) { eqTerm = t; }
            else if ((t.Op == ">=" || t.Op == ">") && lbTerm == null) { lbTerm = t; }
            else if ((t.Op == "<=" || t.Op == "<") && ubTerm == null) { ubTerm = t; }
            else if (t.Op == "IS NULL" && nullTerm == null) { nullTerm = t; }
            else if (t.Op == "IN" && inTerm == null) { inTerm = t; }
            else if (t.Op == "LIKE_PREFIX" && likePrefixTerm == null) { likePrefixTerm = t; }
        }

        if (eqTerm != null)
        {
            indexPlan = CreateIndexPlan(basePlan, QueryPlan.PlanType.IndexEquality, idx.Name);
            indexPlan.EqualityTerm = eqTerm;
            AddUsedTerm(indexPlan, eqTerm.Value);
            return true;
        }

        if (inTerm != null)
        {
            var inListExpr = inTerm.Value.ValueExpr;
            var listedValues = new List<Expr>();
            if (inListExpr.Args != null)
                for (int vi = 1; vi < inListExpr.Args.Count; vi++)
                    listedValues.Add(inListExpr.Args[vi]);
            if (QueryPlanningHelpers.TryBuildDistinctInValues(
                    listedValues, out var values, firstCollation, idx.UsesCollatedOrder))
            {
                indexPlan = CreateIndexPlan(basePlan, QueryPlan.PlanType.IndexMultiPoint, idx.Name);
                indexPlan.EqualityTerm = inTerm;
                indexPlan.InValues = values;
                AddUsedTerm(indexPlan, inTerm.Value);
                return true;
            }
        }

        if (nullTerm != null)
        {
            indexPlan = CreateIndexPlan(basePlan, QueryPlan.PlanType.IndexIsNull, idx.Name);
            indexPlan.EqualityTerm = nullTerm;
            AddUsedTerm(indexPlan, nullTerm.Value);
            return true;
        }

        if (lbTerm != null || ubTerm != null)
        {
            indexPlan = CreateIndexPlan(basePlan, QueryPlan.PlanType.IndexRange, idx.Name);
            indexPlan.LowerBound = lbTerm;
            indexPlan.UpperBound = ubTerm;
            indexPlan.LowerOp = lbTerm?.Op;
            indexPlan.UpperOp = ubTerm?.Op;
            AddEnforcedRangeTerms(indexPlan, lbTerm, ubTerm);
            return true;
        }

        if (firstCollation != null)
            likePrefixTerm = null;

        if (likePrefixTerm != null && caseSensitiveLike)
        {
            string prefix = likePrefixTerm.Value.ValueExpr.StrVal ?? "";
            string? nextPrefix = IncrementString(prefix);
            indexPlan = CreateIndexPlan(basePlan, QueryPlan.PlanType.IndexRange, idx.Name);
            indexPlan.LowerBound = new WhereTerm
            {
                ColName = likePrefixTerm.Value.ColName,
                TableAlias = likePrefixTerm.Value.TableAlias,
                Op = ">=",
                ValueExpr = new Expr { Kind = ExprKind.Lit_String, StrVal = prefix }
            };
            indexPlan.LowerOp = ">=";
            if (nextPrefix != null)
            {
                indexPlan.UpperBound = new WhereTerm
                {
                    ColName = likePrefixTerm.Value.ColName,
                    TableAlias = likePrefixTerm.Value.TableAlias,
                    Op = "<",
                    ValueExpr = new Expr { Kind = ExprKind.Lit_String, StrVal = nextPrefix }
                };
                indexPlan.UpperOp = "<";
            }
            AddUsedTerm(indexPlan, likePrefixTerm.Value);
            return true;
        }

        if (likePrefixTerm != null && TryBuildAsciiCaseLikePrefixes(
                likePrefixTerm.Value.ValueExpr.StrVal ?? "",
                out var likePrefixes))
        {
            indexPlan = CreateIndexPlan(basePlan, QueryPlan.PlanType.IndexLikePrefixRange, idx.Name);
            indexPlan.EqualityTerm = likePrefixTerm;
            indexPlan.LikePrefixes = likePrefixes;
            AddUsedTerm(indexPlan, likePrefixTerm.Value);
            return true;
        }

        return false;
    }

    private static QueryPlan CreateIndexPlan(QueryPlan basePlan, QueryPlan.PlanType type, string indexName)
    {
        var plan = new QueryPlan
        {
            Type = type,
            IndexName = indexName
        };
        plan.RemainingTerms.AddRange(basePlan.RemainingTerms);
        return plan;
    }

    private static void AddEnforcedRangeTerms(QueryPlan plan, WhereTerm? lower, WhereTerm? upper)
    {
        if (lower != null && QueryPlanningHelpers.IsNonNullLiteral(lower.Value.ValueExpr))
            AddUsedTerm(plan, lower.Value);
        if (upper != null && lower != null && QueryPlanningHelpers.IsNonNullLiteral(upper.Value.ValueExpr))
            AddUsedTerm(plan, upper.Value);
    }

    private static void AddUsedTerm(QueryPlan plan, WhereTerm term)
    {
        plan.UsedTerms.Add(term);
        plan.RemainingTerms.Remove(term);
    }

    private static int ScoreIndexPlan(QueryPlan plan, IndexInfo index)
    {
        if (index.Statistics != null)
            return ScoreIndexPlanWithStatistics(plan, index);

        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        return plan.Type switch
        {
            QueryPlan.PlanType.IndexEquality => 1_000 - (prefixCount * 100),
            QueryPlan.PlanType.IndexMultiPoint => 1_200,
            QueryPlan.PlanType.IndexIsNull => 1_400,
            QueryPlan.PlanType.IndexRange => 2_000 - (prefixCount * 100),
            QueryPlan.PlanType.IndexLikePrefixRange => 2_200,
            _ => 10_000,
        };
    }

    private static int ScoreIndexPlanWithStatistics(QueryPlan plan, IndexInfo index)
    {
        var stats = index.Statistics!;
        long totalRows = Math.Max(1, stats.RowCount);
        long estimatedRows = totalRows;
        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;

        switch (plan.Type)
        {
            case QueryPlan.PlanType.IndexEquality:
                estimatedRows = stats.AverageRowsPerPrefix(Math.Max(1, prefixCount));
                if (index.Unique && Math.Max(1, prefixCount) >= index.Columns.Count)
                    estimatedRows = 1;
                break;

            case QueryPlan.PlanType.IndexMultiPoint:
                int inCount = plan.InValues?.Count ?? 1;
                estimatedRows = stats.AverageRowsPerPrefix(1) * Math.Max(1, inCount);
                break;

            case QueryPlan.PlanType.IndexIsNull:
                estimatedRows = stats.AverageRowsPerPrefix(1);
                break;

            case QueryPlan.PlanType.IndexRange:
                if (TryEstimateLiteralRangeRows(index, plan, prefixCount, out long literalRangeRows))
                    estimatedRows = literalRangeRows;
                else
                {
                    long rangeBase = prefixCount > 0 ? stats.AverageRowsPerPrefix(prefixCount) : totalRows;
                    estimatedRows = Math.Max(1, rangeBase / 4);
                }
                break;

            case QueryPlan.PlanType.IndexLikePrefixRange:
                estimatedRows = Math.Max(1, totalRows / 10);
                break;
        }

        if (estimatedRows > int.MaxValue / 4)
            estimatedRows = int.MaxValue / 4;

        int typePenalty = plan.Type switch
        {
            QueryPlan.PlanType.IndexEquality => 0,
            QueryPlan.PlanType.IndexIsNull => 10,
            QueryPlan.PlanType.IndexMultiPoint => 20,
            QueryPlan.PlanType.IndexRange => 40,
            QueryPlan.PlanType.IndexLikePrefixRange => 60,
            _ => 1_000,
        };
        int residualPenalty = plan.RemainingTerms.Count * 5;
        int prefixBonus = prefixCount * 2;
        return (int)estimatedRows + typePenalty + residualPenalty - prefixBonus;
    }

    private static bool TryEstimateLiteralRangeRows(
        IndexInfo index,
        QueryPlan plan,
        int prefixCount,
        out long rowCount)
    {
        rowCount = 0;
        if (!index.StorageCurrent)
            return false;
        if (index.Entries.Count == 0)
            return true;

        if (!TryBuildRangePrefixKey(plan, prefixCount, out var prefixKey))
            return false;

        int nSearchCols = prefixCount + 1;
        int start;
        if (plan.LowerBound != null)
        {
            if (!TryBuildRangeBoundKey(prefixKey, plan.LowerBound.Value.ValueExpr, out var lowerKey))
                return false;
            start = plan.LowerOp == ">" ? index.FindFirstGT(lowerKey, nSearchCols) : index.FindFirstGE(lowerKey, nSearchCols);
        }
        else if (prefixCount > 0)
        {
            start = index.FindFirstGE(prefixKey, prefixCount);
        }
        else
        {
            start = 0;
        }

        int end;
        if (plan.UpperBound != null)
        {
            if (!TryBuildRangeBoundKey(prefixKey, plan.UpperBound.Value.ValueExpr, out var upperKey))
                return false;
            end = plan.UpperOp == "<" ? index.FindFirstGE(upperKey, nSearchCols) : index.FindFirstGT(upperKey, nSearchCols);
        }
        else if (prefixCount > 0)
        {
            end = index.FindFirstGT(prefixKey, prefixCount);
        }
        else
        {
            end = index.Entries.Count;
        }

        rowCount = Math.Max(1, end - start);
        return true;
    }

    private static bool TryBuildRangePrefixKey(QueryPlan plan, int prefixCount, out Mem[] key)
    {
        key = prefixCount == 0 ? Array.Empty<Mem>() : new Mem[prefixCount];
        if (prefixCount == 0)
            return true;
        if (plan.IndexPrefixTerms == null || plan.IndexPrefixTerms.Count < prefixCount)
            return false;

        for (int i = 0; i < prefixCount; i++)
        {
            if (!TryLiteralExprToMem(plan.IndexPrefixTerms[i].ValueExpr, out key[i]))
                return false;
        }

        return true;
    }

    private static bool TryBuildRangeBoundKey(Mem[] prefixKey, Expr boundExpr, out Mem[] key)
    {
        key = new Mem[prefixKey.Length + 1];
        for (int i = 0; i < prefixKey.Length; i++)
            key[i] = prefixKey[i];
        return TryLiteralExprToMem(boundExpr, out key[prefixKey.Length]);
    }

    private static bool TryLiteralExprToMem(Expr expr, out Mem mem)
    {
        mem = new Mem();
        switch (expr.Kind)
        {
            case ExprKind.Lit_Int:
                mem = new Mem { Flags = MemFlags.Int, I = expr.IntVal };
                return true;
            case ExprKind.Lit_Float:
                mem = new Mem { Flags = MemFlags.Real, R = expr.FloatVal };
                return true;
            case ExprKind.Lit_String:
                {
                    var bytes = Encoding.UTF8.GetBytes(expr.StrVal ?? "");
                    mem = new Mem { Flags = MemFlags.Str | MemFlags.Static, Z = bytes, N = bytes.Length, Enc = 1 };
                    return true;
                }
            case ExprKind.Lit_Null:
                mem = new Mem { Flags = MemFlags.Null };
                return true;
            default:
                return false;
        }
    }

    private static bool TryBuildCompositeIndexPlan(
        IndexInfo idx,
        List<WhereTerm> terms,
        string alias,
        QueryPlan basePlan,
        out QueryPlan compositePlan)
    {
        compositePlan = basePlan;
        if (idx.Columns.Count < 2)
            return false;

        for (int i = 0; i < idx.Columns.Count; i++)
            if (idx.ColumnExprs.Count > i && idx.ColumnExprs[i] != null)
                return false;

        var prefixTerms = new List<WhereTerm>(idx.Columns.Count);
        for (int i = 0; i < idx.Columns.Count; i++)
        {
            string col = idx.Columns[i];
            WhereTerm? eqTerm = null;
            WhereTerm? lbTerm = null;
            WhereTerm? ubTerm = null;

            foreach (var t in terms)
            {
                if (!string.Equals(t.ColName, col, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!string.IsNullOrEmpty(t.TableAlias) &&
                    !string.Equals(t.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (t.Op == "=" && eqTerm == null) eqTerm = t;
                else if ((t.Op == ">=" || t.Op == ">") && lbTerm == null) lbTerm = t;
                else if ((t.Op == "<=" || t.Op == "<") && ubTerm == null) ubTerm = t;
            }

            if (eqTerm != null)
            {
                prefixTerms.Add(eqTerm.Value);
                continue;
            }

            if (prefixTerms.Count == 0 || (lbTerm == null && ubTerm == null))
                break;

            compositePlan = new QueryPlan
            {
                Type = QueryPlan.PlanType.IndexRange,
                IndexName = idx.Name,
                IndexPrefixTerms = prefixTerms,
                LowerBound = lbTerm,
                UpperBound = ubTerm,
                LowerOp = lbTerm?.Op,
                UpperOp = ubTerm?.Op
            };
            compositePlan.RemainingTerms.AddRange(basePlan.RemainingTerms);
            foreach (var t in prefixTerms)
            {
                compositePlan.UsedTerms.Add(t);
                compositePlan.RemainingTerms.Remove(t);
            }
            AddEnforcedRangeTerms(compositePlan, lbTerm, ubTerm);
            return true;
        }

        if (prefixTerms.Count < 2)
        {
            if (prefixTerms.Count == 1 && idx.Columns.Count > 1)
            {
                compositePlan = new QueryPlan
                {
                    Type = QueryPlan.PlanType.IndexEquality,
                    IndexName = idx.Name,
                    EqualityTerm = prefixTerms[0],
                    IndexPrefixTerms = prefixTerms
                };
                compositePlan.RemainingTerms.AddRange(basePlan.RemainingTerms);
                AddUsedTerm(compositePlan, prefixTerms[0]);
                return true;
            }

            return false;
        }

        compositePlan = new QueryPlan
        {
            Type = QueryPlan.PlanType.IndexEquality,
            IndexName = idx.Name,
            EqualityTerm = prefixTerms[0],
            IndexPrefixTerms = prefixTerms
        };
        compositePlan.RemainingTerms.AddRange(basePlan.RemainingTerms);
        foreach (var t in prefixTerms)
        {
            compositePlan.UsedTerms.Add(t);
            compositePlan.RemainingTerms.Remove(t);
        }
        return true;
    }

    private static string? IncrementString(string s)
    {
        if (s.Length == 0) return null;
        var chars = s.ToCharArray();
        for (int i = chars.Length - 1; i >= 0; i--)
        {
            if (chars[i] < char.MaxValue)
            {
                chars[i]++;
                return new string(chars, 0, i + 1);
            }
        }
        return null;
    }

    private static bool TryBuildAsciiCaseLikePrefixes(string prefix, out List<string> prefixes)
    {
        prefixes = new List<string>(1);
        if (prefix.Length == 0)
            return false;

        int alphaCount = 0;
        for (int i = 0; i < prefix.Length; i++)
        {
            char c = prefix[i];
            if (c > 0x7f)
                return false;
            if (IsAsciiLetter(c))
                alphaCount++;
        }

        const int MaxCaseVariants = 64;
        if (alphaCount >= 31 || (1 << alphaCount) > MaxCaseVariants)
            return false;

        int variantCount = 1 << alphaCount;
        var chars = prefix.ToCharArray();
        for (int mask = 0; mask < variantCount; mask++)
        {
            int bit = 0;
            for (int i = 0; i < chars.Length; i++)
            {
                char c = prefix[i];
                if (!IsAsciiLetter(c))
                {
                    chars[i] = c;
                    continue;
                }

                bool upper = ((mask >> bit) & 1) == 0;
                chars[i] = upper ? ToAsciiUpper(c) : ToAsciiLower(c);
                bit++;
            }
            prefixes.Add(new string(chars));
        }

        prefixes.Sort(StringComparer.Ordinal);
        return prefixes.Count > 0;
    }

    private static bool IsAsciiLetter(char c)
        => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');

    private static char ToAsciiUpper(char c)
        => c >= 'a' && c <= 'z' ? (char)(c - ('a' - 'A')) : c;

    private static char ToAsciiLower(char c)
        => c >= 'A' && c <= 'Z' ? (char)(c + ('a' - 'A')) : c;
}
