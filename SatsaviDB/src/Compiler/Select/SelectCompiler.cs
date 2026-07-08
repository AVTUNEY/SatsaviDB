using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Compiler;

public static partial class SelectCompiler
{
    private const ushort NotExistsExistsOnly = 0x01;
    private const ushort NotExistsPayloadCache = 0x02;
    private const ushort NotExistsPayloadCacheOnRepeat = 0x04;

    public static SatsaviStatement Compile(
        Statement stmt,
        DatabaseSchema schema,
        StringInterningPool? pool = null,
        bool caseSensitiveLike = false) =>
        SqlStatementCompiler.Compile(stmt, schema, pool, caseSensitiveLike);


    private static bool IsAggCall(Expr? e) => SqlCompilerUtilities.IsAggCall(e);
    private static bool ContainsAggCall(Expr? e) => SqlCompilerUtilities.ContainsAggCall(e);
    private static void CollectAggCalls(Expr? expr, List<Expr> result) => SqlCompilerUtilities.CollectAggCalls(expr, result);

    private static void TryReorderTwoTableAggregateJoin(Select sel, DatabaseSchema schema)
    {
        if (sel.From.Count != 2 || sel.GroupBy == null || sel.GroupBy.Count == 0)
            return;
        if (HasStarProjection(sel.Columns))
            return;
        if (!HasAggregateProjection(sel.Columns))
            return;

        var dim = sel.From[0];
        var fact = sel.From[1];
        if (!IsPlainTable(dim) || !IsPlainTable(fact))
            return;
        if (dim.Join != JoinType.None || dim.JoinOn != null || dim.JoinUsing != null)
            return;
        if ((fact.Join & (JoinType.Left | JoinType.Right | JoinType.Full | JoinType.Cross | JoinType.Natural | JoinType.Outer)) != 0)
            return;
        if (fact.JoinOn == null || fact.JoinUsing != null)
            return;

        string dimAlias = dim.Alias ?? dim.TableName!;
        string factAlias = fact.Alias ?? fact.TableName!;
        if (!AllGroupByColumnsFromAlias(sel.GroupBy, dimAlias))
            return;

        var aggCalls = new List<Expr>();
        foreach (var col in sel.Columns)
            CollectAggCalls(col.Expression, aggCalls);
        if (!AnyAggregateArgumentReferencesAlias(aggCalls, factAlias))
            return;

        var dimTable = schema.FindTable(dim.TableName!, dim.SchemaName ?? "main");
        var factTable = schema.FindTable(fact.TableName!, fact.SchemaName ?? "main");
        if (dimTable == null || factTable == null)
            return;

        if (!TryGetDimensionFactJoin(fact.JoinOn, dimAlias, factAlias, dimTable, factTable,
                out var factJoinColumn))
            return;
        if (!HasUnfilteredIndexStartingWith(schema, factTable.Name, factJoinColumn))
            return;

        sel.From[0] = CloneFromItem(fact, JoinType.None, null);
        sel.From[1] = CloneFromItem(dim, JoinType.Inner, fact.JoinOn);
    }

    private static void TryReorderThreeTableAggregateJoin(Select sel, DatabaseSchema schema)
    {
        if (sel.From.Count != 3 || sel.GroupBy == null || sel.GroupBy.Count == 0)
            return;
        if (HasStarProjection(sel.Columns))
            return;
        if (!HasAggregateProjection(sel.Columns))
            return;

        var dimA = sel.From[0];
        var fact = sel.From[1];
        var dimB = sel.From[2];
        if (!IsPlainTable(dimA) || !IsPlainTable(fact) || !IsPlainTable(dimB))
            return;
        if (dimA.Join != JoinType.None || dimA.JoinOn != null || dimA.JoinUsing != null)
            return;
        if (!IsSimpleInnerJoin(fact) || !IsSimpleInnerJoin(dimB))
            return;

        string dimAAlias = dimA.Alias ?? dimA.TableName!;
        string factAlias = fact.Alias ?? fact.TableName!;
        string dimBAlias = dimB.Alias ?? dimB.TableName!;
        if (string.Equals(dimAAlias, factAlias, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(dimAAlias, dimBAlias, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(factAlias, dimBAlias, StringComparison.OrdinalIgnoreCase))
            return;

        if (!AllGroupByColumnsFromEitherAlias(sel.GroupBy, dimAAlias, dimBAlias))
            return;

        var aggCalls = new List<Expr>();
        foreach (var col in sel.Columns)
            CollectAggCalls(col.Expression, aggCalls);
        bool hasFactMeasure = false;
        foreach (var agg in aggCalls)
        {
            if (agg.Args == null || agg.Args.Count == 0)
                continue;
            foreach (var arg in agg.Args)
            {
                if (ExprRefsAlias(arg, dimAAlias) || ExprRefsAlias(arg, dimBAlias))
                    return;
                if (ExprRefsAlias(arg, factAlias))
                    hasFactMeasure = true;
            }
        }
        if (!hasFactMeasure && !HasZeroArgAggregate(aggCalls))
            return;

        var dimATable = schema.FindTable(dimA.TableName!, dimA.SchemaName ?? "main");
        var factTable = schema.FindTable(fact.TableName!, fact.SchemaName ?? "main");
        var dimBTable = schema.FindTable(dimB.TableName!, dimB.SchemaName ?? "main");
        if (dimATable == null || factTable == null || dimBTable == null)
            return;

        if (!TryGetDimensionFactJoin(fact.JoinOn!, dimAAlias, factAlias, dimATable, factTable,
                out _))
            return;
        if (!TryGetDimensionFactJoin(dimB.JoinOn!, dimBAlias, factAlias, dimBTable, factTable,
                out _))
            return;

        sel.From[0] = CloneFromItem(fact, JoinType.None, null);
        sel.From[1] = CloneFromItem(dimA, JoinType.Inner, fact.JoinOn);
        sel.From[2] = CloneFromItem(dimB, JoinType.Inner, dimB.JoinOn);
    }

    private static void TryReorderSelectiveInnerJoinGraph(Select sel, DatabaseSchema schema)
    {
        if (sel.From.Count < 3 || sel.From.Count > 6)
            return;
        if (HasStarProjection(sel.Columns))
            return;
        if (sel.OrderBy == null && sel.GroupBy == null && !HasAggregateProjection(sel.Columns))
            return;

        int count = sel.From.Count;
        var aliases = new string[count];
        var tables = new TableInfo?[count];
        var joinPredicates = new Expr?[count];

        for (int i = 0; i < count; i++)
        {
            var item = sel.From[i];
            if (!IsPlainTable(item))
                return;
            if (i == 0)
            {
                if (item.Join != JoinType.None || item.JoinOn != null || item.JoinUsing != null)
                    return;
            }
            else if (!IsSimpleInnerJoin(item))
            {
                return;
            }

            aliases[i] = item.Alias ?? item.TableName!;
            for (int j = 0; j < i; j++)
                if (string.Equals(aliases[i], aliases[j], StringComparison.OrdinalIgnoreCase))
                    return;

            tables[i] = schema.FindTable(item.TableName!, item.SchemaName ?? "main");
            if (tables[i] == null)
                return;
            joinPredicates[i] = item.JoinOn;
        }

        int driver = -1;
        int bestScore = int.MinValue;
        for (int i = 1; i < count; i++)
        {
            if (!HasLocalSelectiveWhereTerm(sel.Where, aliases[i]))
                continue;

            int score = ScoreSelectiveJoinDriver(sel.Where, aliases[i]);
            if (score > bestScore)
            {
                bestScore = score;
                driver = i;
            }
        }

        if (driver <= 0)
            return;
        if (HasLocalSelectiveWhereTerm(sel.Where, aliases[0]) && bestScore <= ScoreSelectiveJoinDriver(sel.Where, aliases[0]))
            return;

        var placed = new bool[count];
        var consumedPredicate = new bool[count];
        var placedAliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { aliases[driver] };
        var reordered = new List<FromItem>(count)
        {
            CloneFromItem(sel.From[driver], JoinType.None, null)
        };
        placed[driver] = true;

        while (reordered.Count < count)
        {
            int bestTable = -1;
            int bestPredicate = -1;
            int bestAttachScore = int.MinValue;

            for (int tableIdx = 0; tableIdx < count; tableIdx++)
            {
                if (placed[tableIdx])
                    continue;

                for (int predIdx = 1; predIdx < count; predIdx++)
                {
                    if (consumedPredicate[predIdx] || joinPredicates[predIdx] == null)
                        continue;
                    if (!ExprRefsAlias(joinPredicates[predIdx], aliases[tableIdx]))
                        continue;
                    if (!ExprRefsAnyAlias(joinPredicates[predIdx], placedAliases))
                        continue;
                    if (ExprRefsUnplacedAliasExcept(joinPredicates[predIdx], aliases, placed, tableIdx))
                        continue;
                    if (!CanProbeInnerFromJoin(joinPredicates[predIdx]!, aliases[tableIdx], tables[tableIdx]!, schema))
                        continue;

                    int attachScore = ScoreJoinAttachment(sel.Where, aliases[tableIdx], joinPredicates[predIdx]!, tables[tableIdx]!, schema);
                    if (attachScore > bestAttachScore)
                    {
                        bestAttachScore = attachScore;
                        bestTable = tableIdx;
                        bestPredicate = predIdx;
                    }
                }
            }

            if (bestTable < 0 || bestPredicate < 0)
                return;

            reordered.Add(CloneFromItem(sel.From[bestTable], JoinType.Inner, joinPredicates[bestPredicate]));
            placed[bestTable] = true;
            consumedPredicate[bestPredicate] = true;
            placedAliases.Add(aliases[bestTable]);
        }

        for (int i = 1; i < count; i++)
            if (!consumedPredicate[i])
                return;

        for (int i = 0; i < count; i++)
            sel.From[i] = reordered[i];
    }

    private static void TryReorderTwoTableSelectiveInnerJoin(Select sel, DatabaseSchema schema)
    {
        if (sel.From.Count != 2)
            return;
        if (HasStarProjection(sel.Columns))
            return;

        var left = sel.From[0];
        var right = sel.From[1];
        if (!IsPlainTable(left) || !IsPlainTable(right))
            return;
        if (left.Join != JoinType.None || left.JoinOn != null || left.JoinUsing != null)
            return;
        if (!IsSimpleInnerJoin(right))
            return;

        string leftAlias = left.Alias ?? left.TableName!;
        string rightAlias = right.Alias ?? right.TableName!;
        if (string.Equals(leftAlias, rightAlias, StringComparison.OrdinalIgnoreCase))
            return;

        var leftTable = schema.FindTable(left.TableName!, left.SchemaName ?? "main");
        var rightTable = schema.FindTable(right.TableName!, right.SchemaName ?? "main");
        if (leftTable == null || rightTable == null)
            return;

        bool leftFiltered = HasLocalSelectiveWhereTerm(sel.Where, leftAlias);
        bool rightFiltered = HasLocalSelectiveWhereTerm(sel.Where, rightAlias);
        if (!rightFiltered || leftFiltered)
            return;

        if (!CanProbeInnerFromJoin(right.JoinOn!, leftAlias, leftTable, schema))
            return;

        sel.From[0] = CloneFromItem(right, JoinType.None, null);
        sel.From[1] = CloneFromItem(left, JoinType.Inner, right.JoinOn);
    }

    private static bool IsSimpleInnerJoin(FromItem item)
        => (item.Join & (JoinType.Left | JoinType.Right | JoinType.Full | JoinType.Cross | JoinType.Natural | JoinType.Outer)) == 0 &&
           item.JoinOn != null &&
           item.JoinUsing == null;

    private static bool IsPlainTable(FromItem item)
        => item.TableName != null &&
           item.SubSelect == null &&
           item.ValuesList == null &&
           item.FuncName == null;

    private static FromItem CloneFromItem(FromItem item, JoinType join, Expr? joinOn)
        => new()
        {
            TableName = item.TableName,
            SchemaName = item.SchemaName,
            Alias = item.Alias,
            SubSelect = item.SubSelect,
            ValuesList = item.ValuesList,
            ValuesColumns = item.ValuesColumns,
            Join = join,
            JoinOn = joinOn,
            JoinUsing = null,
            FuncName = item.FuncName,
            FuncArgs = item.FuncArgs
        };

    private static bool TryGetDimensionFactJoin(
        Expr joinOn,
        string dimAlias,
        string factAlias,
        TableInfo dimTable,
        TableInfo factTable,
        out string factJoinColumn)
    {
        factJoinColumn = "";
        if (joinOn.Kind != ExprKind.Binary || joinOn.Name != "=" ||
            joinOn.Args == null || joinOn.Args.Count != 2)
            return false;

        return TryMatchDimensionFactJoinSide(joinOn.Args[0], joinOn.Args[1],
                   dimAlias, factAlias, dimTable, factTable, out factJoinColumn) ||
               TryMatchDimensionFactJoinSide(joinOn.Args[1], joinOn.Args[0],
                   dimAlias, factAlias, dimTable, factTable, out factJoinColumn);
    }

    private static bool TryMatchDimensionFactJoinSide(
        Expr factExpr,
        Expr dimExpr,
        string dimAlias,
        string factAlias,
        TableInfo dimTable,
        TableInfo factTable,
        out string factJoinColumn)
    {
        factJoinColumn = "";
        if (!IsColumnFromAlias(factExpr, factAlias) || !IsColumnFromAlias(dimExpr, dimAlias))
            return false;

        var factCol = FindColumn(factTable, factExpr.Name);
        var dimCol = FindColumn(dimTable, dimExpr.Name);
        if (factCol == null || dimCol == null || !IsIntegerPrimaryKey(dimCol) || IsIntegerPrimaryKey(factCol))
            return false;

        factJoinColumn = factCol.Name;
        return true;
    }

    private static bool IsColumnFromAlias(Expr? expr, string alias)
        => expr?.Kind == ExprKind.Column &&
           string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase);

    private static bool HasLocalSelectiveWhereTerm(Expr? where, string alias)
    {
        var terms = QueryPlanningHelpers.CollectWhereTerms(where);
        for (int i = 0; i < terms.Count; i++)
        {
            var term = terms[i];
            if (!string.Equals(term.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                continue;
            if (term.Op is "=" or "IN" or "IS NULL" or "LIKE_PREFIX" or ">" or ">=" or "<" or "<=")
                return true;
        }
        return false;
    }

    private static int ScoreSelectiveJoinDriver(Expr? where, string alias)
    {
        int score = 0;
        var terms = QueryPlanningHelpers.CollectWhereTerms(where);
        for (int i = 0; i < terms.Count; i++)
        {
            var term = terms[i];
            if (!string.Equals(term.TableAlias, alias, StringComparison.OrdinalIgnoreCase))
                continue;

            score += term.Op switch
            {
                "=" => 100,
                "IN" => 90,
                "IS NULL" => 80,
                "LIKE_PREFIX" => 70,
                ">" or ">=" or "<" or "<=" => 60,
                _ => 0
            };
        }
        return score;
    }

    private static int ScoreJoinAttachment(
        Expr? where,
        string alias,
        Expr joinOn,
        TableInfo table,
        DatabaseSchema schema)
    {
        int score = ScoreSelectiveJoinDriver(where, alias);
        var conjuncts = new List<Expr>();
        CollectAndConjuncts(joinOn, conjuncts);
        for (int i = 0; i < conjuncts.Count; i++)
        {
            var expr = conjuncts[i];
            if (expr.Kind != ExprKind.Binary || expr.Name != "=" || expr.Args == null || expr.Args.Count != 2)
                continue;

            if (TryProbeColumn(expr.Args[0], alias, table, schema) ||
                TryProbeColumn(expr.Args[1], alias, table, schema))
            {
                score += 50;
            }
        }
        return score;
    }

    private static bool CanProbeInnerFromJoin(
        Expr joinOn,
        string innerAlias,
        TableInfo innerTable,
        DatabaseSchema schema)
    {
        var conjuncts = new List<Expr>();
        CollectAndConjuncts(joinOn, conjuncts);
        for (int i = 0; i < conjuncts.Count; i++)
        {
            var expr = conjuncts[i];
            if (expr.Kind != ExprKind.Binary || expr.Name != "=" || expr.Args == null || expr.Args.Count != 2)
                continue;

            if (TryProbeColumn(expr.Args[0], innerAlias, innerTable, schema) &&
                ExprRefsOtherAlias(expr.Args[1], innerAlias))
                return true;
            if (TryProbeColumn(expr.Args[1], innerAlias, innerTable, schema) &&
                ExprRefsOtherAlias(expr.Args[0], innerAlias))
                return true;
        }
        return false;
    }

    private static void CollectAndConjuncts(Expr expr, List<Expr> result)
    {
        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expr.Args != null && expr.Args.Count == 2)
        {
            CollectAndConjuncts(expr.Args[0], result);
            CollectAndConjuncts(expr.Args[1], result);
            return;
        }
        result.Add(expr);
    }

    private static bool TryProbeColumn(
        Expr expr,
        string innerAlias,
        TableInfo innerTable,
        DatabaseSchema schema)
    {
        if (!IsColumnFromAlias(expr, innerAlias))
            return false;

        var col = FindColumn(innerTable, expr.Name);
        if (col == null)
            return false;
        if (IsIntegerPrimaryKey(col))
            return true;
        return HasUnfilteredIndexStartingWith(schema, innerTable.Name, col.Name);
    }

    private static bool ExprRefsOtherAlias(Expr? expr, string alias)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Column)
            return expr.TableName != null &&
                   !string.Equals(expr.TableName, alias, StringComparison.OrdinalIgnoreCase);
        if (expr.Args == null)
            return false;
        for (int i = 0; i < expr.Args.Count; i++)
            if (ExprRefsOtherAlias(expr.Args[i], alias))
                return true;
        return false;
    }

    private static bool ExprRefsAnyAlias(Expr? expr, HashSet<string> aliases)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Column)
            return expr.TableName != null && aliases.Contains(expr.TableName);
        if (expr.Args == null)
            return false;
        for (int i = 0; i < expr.Args.Count; i++)
            if (ExprRefsAnyAlias(expr.Args[i], aliases))
                return true;
        return false;
    }

    private static bool ExprRefsUnplacedAliasExcept(
        Expr? expr,
        string[] aliases,
        bool[] placed,
        int allowedUnplaced)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Column)
        {
            if (expr.TableName == null)
                return false;
            for (int i = 0; i < aliases.Length; i++)
            {
                if (!string.Equals(expr.TableName, aliases[i], StringComparison.OrdinalIgnoreCase))
                    continue;
                return !placed[i] && i != allowedUnplaced;
            }
            return false;
        }
        if (expr.Args == null)
            return false;
        for (int i = 0; i < expr.Args.Count; i++)
            if (ExprRefsUnplacedAliasExcept(expr.Args[i], aliases, placed, allowedUnplaced))
                return true;
        return false;
    }

    private static bool HasStarProjection(List<ResultColumn> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            if (column.IsStar || column.TableStar != null)
                return true;
        }
        return false;
    }

    private static bool HasAggregateProjection(List<ResultColumn> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (ContainsAggCall(columns[i].Expression))
                return true;
        }
        return false;
    }

    private static bool AllGroupByColumnsFromAlias(List<Expr> groupBy, string alias)
    {
        for (int i = 0; i < groupBy.Count; i++)
        {
            if (!IsColumnFromAlias(groupBy[i], alias))
                return false;
        }
        return true;
    }

    private static bool AllGroupByColumnsFromEitherAlias(List<Expr> groupBy, string aliasA, string aliasB)
    {
        for (int i = 0; i < groupBy.Count; i++)
        {
            var expr = groupBy[i];
            if (!IsColumnFromAlias(expr, aliasA) && !IsColumnFromAlias(expr, aliasB))
                return false;
        }
        return true;
    }

    private static bool AnyAggregateArgumentReferencesAlias(List<Expr> aggregateCalls, string alias)
    {
        for (int i = 0; i < aggregateCalls.Count; i++)
        {
            var args = aggregateCalls[i].Args;
            if (args == null)
                continue;
            for (int j = 0; j < args.Count; j++)
            {
                if (ExprRefsAlias(args[j], alias))
                    return true;
            }
        }
        return false;
    }

    private static bool HasZeroArgAggregate(List<Expr> aggregateCalls)
    {
        for (int i = 0; i < aggregateCalls.Count; i++)
        {
            var args = aggregateCalls[i].Args;
            if (args == null || args.Count == 0)
                return true;
        }
        return false;
    }

    private static bool HasUnfilteredIndexStartingWith(DatabaseSchema schema, string tableName, string columnName)
    {
        foreach (var index in schema.IndexesForTable(tableName))
        {
            if (index.WhereExpr == null &&
                index.Columns.Count > 0 &&
                string.Equals(index.Columns[0], columnName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static ColumnInfo? FindColumn(TableInfo table, string? columnName)
    {
        if (columnName == null)
            return null;
        for (int i = 0; i < table.Columns.Count; i++)
        {
            var column = table.Columns[i];
            if (string.Equals(column.Name, columnName, StringComparison.OrdinalIgnoreCase))
                return column;
        }
        return null;
    }

    private static bool ExprRefsAlias(Expr? expr, string alias)
    {
        if (expr == null)
            return false;
        if (IsColumnFromAlias(expr, alias))
            return true;
        if (expr.Args == null)
            return false;
        foreach (var arg in expr.Args)
            if (ExprRefsAlias(arg, alias))
                return true;
        return false;
    }

    private static bool DistinctOrderByMatchesProjection(List<OrderByItem>? orderBy, List<ResultColumn> resultExprs)
    {
        if (orderBy == null || orderBy.Count != resultExprs.Count)
            return false;

        for (int i = 0; i < orderBy.Count; i++)
        {
            if (orderBy[i].Desc)
                return false;

            var orderExpr = orderBy[i].Expr;
            var resultExpr = resultExprs[i].Expression;
            if (orderExpr.Kind != ExprKind.Column ||
                resultExpr?.Kind != ExprKind.Column ||
                !string.Equals(orderExpr.Name, resultExpr.Name, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(orderExpr.TableName, resultExpr.TableName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsForwardRowidOrderColumn(string columnName, TableInfo table)
    {
        if (string.Equals(columnName, "rowid", StringComparison.OrdinalIgnoreCase))
            return true;

        var column = table.FindColumn(columnName);
        return column != null && QueryPlanningHelpers.IsIntegerPrimaryKey(column);
    }

    private static void SplitWhereForCursor(
        Expr where,
        int cursor,
        CompileContext ctx,
        out Expr? cursorOnlyWhere,
        out Expr? remainingWhere)
    {
        var cursorOnly = new List<Expr>();
        var remaining = new List<Expr>();
        SplitAndConjuncts(where, cursorOnly, remaining, e => ExprReferencesOnlyCursor(e, cursor, ctx));
        cursorOnlyWhere = CombineAndConjuncts(cursorOnly);
        remainingWhere = CombineAndConjuncts(remaining);
    }

    private static void SplitAndConjuncts(
        Expr expr,
        List<Expr> matches,
        List<Expr> remaining,
        Func<Expr, bool> predicate)
    {
        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expr.Args?.Count == 2)
        {
            SplitAndConjuncts(expr.Args[0], matches, remaining, predicate);
            SplitAndConjuncts(expr.Args[1], matches, remaining, predicate);
            return;
        }

        if (predicate(expr))
            matches.Add(expr);
        else
            remaining.Add(expr);
    }

    private static Expr? CombineAndConjuncts(List<Expr> conjuncts)
    {
        if (conjuncts.Count == 0)
            return null;
        Expr acc = conjuncts[0];
        for (int i = 1; i < conjuncts.Count; i++)
        {
            acc = new Expr
            {
                Kind = ExprKind.Binary,
                Name = "AND",
                Args = new List<Expr> { acc, conjuncts[i] }
            };
        }
        return acc;
    }

    private static Expr? RemovePlannedAccessTerms(Expr? where, QueryPlan plan)
    {
        if (where == null || plan.UsedTerms.Count == 0)
            return where;

        var kept = new List<Expr>();
        RemovePlannedAccessTerms(where, plan.UsedTerms, kept);
        return CombineAndConjuncts(kept);
    }

    private static void RemovePlannedAccessTerms(Expr expr, List<WhereTerm> usedTerms, List<Expr> kept)
    {
        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expr.Args?.Count == 2)
        {
            RemovePlannedAccessTerms(expr.Args[0], usedTerms, kept);
            RemovePlannedAccessTerms(expr.Args[1], usedTerms, kept);
            return;
        }

        foreach (var term in usedTerms)
            if (ExprMatchesWhereTerm(expr, term))
                return;

        kept.Add(expr);
    }

    private static bool ExprMatchesWhereTerm(Expr expr, WhereTerm term)
    {
        if (expr.Kind != ExprKind.Binary || expr.Args?.Count != 2)
            return false;

        var op = expr.Name ?? "";
        if (string.Equals(op, term.Op, StringComparison.OrdinalIgnoreCase) &&
            ExprSideMatchesWhereTerm(expr.Args[0], term, matchColumn: true) &&
            ExprSideMatchesWhereTerm(expr.Args[1], term, matchColumn: false))
        {
            return true;
        }

        var flippedOp = QueryPlanningHelpers.FlipOp(op);
        return string.Equals(flippedOp, term.Op, StringComparison.OrdinalIgnoreCase) &&
               ExprSideMatchesWhereTerm(expr.Args[1], term, matchColumn: true) &&
               ExprSideMatchesWhereTerm(expr.Args[0], term, matchColumn: false);
    }

    private static bool ExprSideMatchesWhereTerm(Expr expr, WhereTerm term, bool matchColumn)
    {
        if (!matchColumn)
            return string.Equals(StatementSerializer.ExprToSql(expr),
                StatementSerializer.ExprToSql(term.ValueExpr),
                StringComparison.OrdinalIgnoreCase);

        if (term.ExprSql != null)
            return string.Equals(StatementSerializer.ExprToSql(expr), term.ExprSql, StringComparison.OrdinalIgnoreCase);

        if (expr.Kind == ExprKind.Column)
        {
            if (!string.Equals(expr.Name ?? "", term.ColName, StringComparison.OrdinalIgnoreCase))
                return false;
            return string.IsNullOrEmpty(term.TableAlias) ||
                   string.Equals(expr.TableName ?? "", term.TableAlias, StringComparison.OrdinalIgnoreCase);
        }

        if (expr.Kind == ExprKind.Rowid)
            return string.Equals(term.ColName, "rowid", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(term.ColName, "id", StringComparison.OrdinalIgnoreCase);

        return false;
    }

    private static bool ExprReferencesOnlyCursor(Expr expr, int cursor, CompileContext ctx)
    {
        bool sawReference = false;
        return ExprReferencesOnlyCursor(expr, cursor, ctx, ref sawReference) && sawReference;
    }

    private static bool ExprReferencesOnlyCursor(Expr? expr, int cursor, CompileContext ctx, ref bool sawReference)
    {
        if (expr == null)
            return true;

        if (expr.Kind == ExprKind.Subquery || expr.Kind == ExprKind.In_Select || expr.Kind == ExprKind.Exists)
            return false;

        if (expr.Kind == ExprKind.Column)
        {
            var (colCursor, _) = ctx.ResolveColumn(expr.TableName, expr.Name ?? "");
            sawReference = true;
            return colCursor == cursor;
        }

        if (expr.Kind == ExprKind.Rowid)
        {
            if (expr.TableName == null)
                return false;
            var (rowidCursor, _) = ctx.ResolveColumn(expr.TableName, "rowid");
            sawReference = true;
            return rowidCursor == cursor;
        }

        if (!ExprReferencesOnlyCursor(expr.LeftExpr, cursor, ctx, ref sawReference))
            return false;
        if (expr.Args != null)
            foreach (var arg in expr.Args)
                if (!ExprReferencesOnlyCursor(arg, cursor, ctx, ref sawReference))
                    return false;
        return true;
    }

    private static bool InnerCursorRefsRequireOnlyRowid(
        Select sel,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        int innerCursor,
        CompileContext ctx)
    {
        if (ExprRefsCursor(sel.Where, innerCursor, ctx))
            return false;
        if (sel.GroupBy != null)
            foreach (var groupExpr in sel.GroupBy)
                if (ExprRefsCursor(groupExpr, innerCursor, ctx))
                    return false;

        foreach (var (ci, _) in nonAggInfoList)
            if (ExprRefsCursor(resultExprs[ci].Expression, innerCursor, ctx))
                return false;

        foreach (var (ci, _, _, star, _) in aggInfoList)
        {
            if (star)
                continue;
            var args = resultExprs[ci].Expression?.Args;
            if (args == null)
                continue;
            foreach (var arg in args)
                if (!ExprRefsCursorOnlyAsRowid(arg, innerCursor, ctx))
                    return false;
        }

        return true;
    }

    private static bool InnerCursorUnusedAfterPlanning(
        Expr? where,
        List<Expr>? groupBy,
        Expr? having,
        List<OrderByItem>? orderBy,
        List<ResultColumn> resultExprs,
        List<(int ci, string fn, int na, bool star, int slot)> aggInfoList,
        List<(int ci, int slot)> nonAggInfoList,
        int innerCursor,
        CompileContext ctx)
    {
        if (ExprRefsCursor(where, innerCursor, ctx))
            return false;
        if (groupBy != null)
            foreach (var groupExpr in groupBy)
                if (ExprRefsCursor(groupExpr, innerCursor, ctx))
                    return false;
        if (ExprRefsCursor(having, innerCursor, ctx))
            return false;
        if (orderBy != null)
            foreach (var item in orderBy)
                if (ExprRefsCursor(item.Expr, innerCursor, ctx))
                    return false;

        foreach (var (ci, _) in nonAggInfoList)
            if (ExprRefsCursor(resultExprs[ci].Expression, innerCursor, ctx))
                return false;

        foreach (var (ci, _, _, star, _) in aggInfoList)
        {
            if (star)
                continue;
            var args = resultExprs[ci].Expression?.Args;
            if (args == null)
                continue;
            foreach (var arg in args)
                if (ExprRefsCursor(arg, innerCursor, ctx))
                    return false;
            if (ExprRefsCursor(resultExprs[ci].Expression?.Filter, innerCursor, ctx))
                return false;
        }

        return true;
    }

    private static bool TryPlanOuterIndexScan(
        Expr? outerWhere,
        CompileContext ctx,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        int outerCursor,
        out QueryPlan plan)
    {
        plan = new QueryPlan();
        if (outerWhere == null)
            return false;

        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            var (alias, table, cursor) = ctx.Tables[i];
            if (cursor != outerCursor || table.IsFts5 || table.IsRTree || table.IsFts5Vocab)
                continue;

            var terms = CollectWhereTerms(outerWhere);
            if (terms.Count == 0)
            {
                var orInTerm = TryExtractOrAsInList(outerWhere);
                if (orInTerm != null)
                    terms.Add(orInTerm.Value);
            }

            if (terms.Count == 0)
                return false;

            var candidate = SelectQueryPlan(terms, alias ?? table.Name, table, schema, caseSensitiveLike);
            if (candidate.Type is not (
                QueryPlan.PlanType.IndexEquality or
                QueryPlan.PlanType.IndexRange or
                QueryPlan.PlanType.IndexIsNull or
                QueryPlan.PlanType.IndexMultiPoint))
                return false;
            if (candidate.Type == QueryPlan.PlanType.IndexMultiPoint &&
                (candidate.InValues == null || candidate.InValues.Count == 0))
                return false;
            if (candidate.IndexName == null || schema.FindIndex(candidate.IndexName) == null)
                return false;

            plan = candidate;
            return true;
        }

        return false;
    }

    private static bool TryPlanOuterRowidScan(
        Expr? outerWhere,
        CompileContext ctx,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        int outerCursor,
        out QueryPlan plan)
    {
        plan = new QueryPlan();
        if (outerWhere == null)
            return false;

        for (int i = 0; i < ctx.Tables.Count; i++)
        {
            var (alias, table, cursor) = ctx.Tables[i];
            if (cursor != outerCursor || table.IsFts5 || table.IsRTree || table.IsFts5Vocab || table.WithoutRowid)
                continue;

            var terms = CollectWhereTerms(outerWhere);
            if (terms.Count == 0)
                return false;

            var candidate = SelectQueryPlan(terms, alias ?? table.Name, table, schema, caseSensitiveLike);
            if (candidate.Type is not (QueryPlan.PlanType.RowidEquality or QueryPlan.PlanType.RowidRange))
                return false;

            plan = candidate;
            return true;
        }

        return false;
    }

    private static void CompileIndexPrefix(QueryPlan plan, int destReg, CompileContext ctx)
    {
        if (plan.IndexPrefixTerms == null)
            return;

        for (int i = 0; i < plan.IndexPrefixTerms.Count; i++)
            ExprCompiler.Compile(plan.IndexPrefixTerms[i].ValueExpr, destReg + i, ctx);
    }

    private static bool CanUseCoveredOuterIndexJoinScan(
        IndexInfo index,
        TableInfo table,
        int outerCursor,
        Expr? where,
        Expr? lateWhere,
        Expr?[] joinOnConds,
        List<OrderByItem>? orderBy,
        List<ResultColumn> resultExprs,
        CompileContext ctx)
    {
        if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, where, ctx) ||
            !CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, lateWhere, ctx))
            return false;

        for (int i = 1; i < joinOnConds.Length; i++)
            if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, joinOnConds[i], ctx))
                return false;

        if (orderBy != null)
        {
            for (int i = 0; i < orderBy.Count; i++)
                if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, orderBy[i].Expr, ctx))
                    return false;
        }

        for (int i = 0; i < resultExprs.Count; i++)
            if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, outerCursor, resultExprs[i].Expression, ctx))
                return false;

        return true;
    }

    private static bool CanUseCoveredAggregateJoinScan(
        IndexInfo index,
        TableInfo table,
        int cursor,
        Expr? where,
        Expr? lateWhere,
        Expr?[] joinOnConds,
        List<OrderByItem>? orderBy,
        List<ResultColumn> resultExprs,
        Select sel,
        CompileContext ctx)
    {
        if (!CanUseCoveredOuterIndexJoinScan(index, table, cursor, where, lateWhere, joinOnConds, orderBy, resultExprs, ctx))
            return false;

        if (sel.GroupBy != null)
        {
            for (int i = 0; i < sel.GroupBy.Count; i++)
                if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, sel.GroupBy[i], ctx))
                    return false;
        }

        if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, sel.Having, ctx))
            return false;

        return true;
    }

    private static IndexInfo? FindCoveringReplacementIndex(
        DatabaseSchema schema,
        TableInfo table,
        QueryPlan plan,
        List<ResultColumn> resultExprs,
        Expr? where,
        List<OrderByItem>? orderBy,
        bool withTies,
        bool distinct,
        CompileContext ctx)
    {
        foreach (var candidate in schema.IndexesForTable(table.Name))
        {
            if (string.Equals(candidate.Name, plan.IndexName, StringComparison.OrdinalIgnoreCase))
                continue;
            if (candidate.WhereExpr != null)
                continue;
            if (!PlanMatchesIndexPrefix(plan, candidate))
                continue;
            if (!CanUseCoveredIndexResult(candidate, table, resultExprs, ctx))
                continue;
            if (!CanEvaluatePredicateFromCoveredIndex(candidate, table, where, ctx))
                continue;

            if (orderBy != null &&
                !TryUseIndexForSingleColumnOrder(candidate, orderBy, withTies, distinct, out _) &&
                !TryUseIndexForEqualityPrefixOrder(candidate, plan, orderBy, withTies, distinct, out _))
            {
                continue;
            }

            return candidate;
        }

        return null;
    }

    private static bool PlanMatchesIndexPrefix(QueryPlan plan, IndexInfo index)
    {
        if (index.Columns.Count == 0)
            return false;
        for (int i = 0; i < index.Columns.Count; i++)
            if (index.ColumnExprs.Count > i && index.ColumnExprs[i] != null)
                return false;

        int prefixCount = plan.IndexPrefixTerms?.Count ?? 0;
        for (int i = 0; i < prefixCount; i++)
            if (!TermMatchesIndexColumn(plan.IndexPrefixTerms![i], index.Columns[i]))
                return false;

        if (plan.Type == QueryPlan.PlanType.IndexRange)
        {
            var rangeTerm = plan.LowerBound ?? plan.UpperBound;
            if (rangeTerm == null)
                return prefixCount > 0;
            return index.Columns.Count > prefixCount &&
                   TermMatchesIndexColumn(rangeTerm.Value, index.Columns[prefixCount]);
        }

        if (prefixCount > 0)
            return true;

        return plan.EqualityTerm != null &&
               TermMatchesIndexColumn(plan.EqualityTerm.Value, index.Columns[0]);
    }

    private static bool TermMatchesIndexColumn(WhereTerm term, string indexColumn)
        => term.ExprSql == null &&
           string.Equals(term.ColName, indexColumn, StringComparison.OrdinalIgnoreCase);

    private static bool CoveredCacheNeedsRowid(TableInfo table, HashSet<int>? requiredColumns)
    {
        if (requiredColumns == null)
            return true;

        for (int i = 0; i < table.Columns.Count; i++)
            if (IsIntegerPrimaryKey(table.Columns[i]))
                return requiredColumns.Contains(i);

        return false;
    }

    private static bool CanEvaluateCursorRefsFromCoveredIndex(
        IndexInfo index,
        TableInfo table,
        int cursor,
        Expr? expr,
        CompileContext ctx)
    {
        if (expr == null)
            return true;

        if (expr.Kind == ExprKind.Column)
        {
            var (colCursor, _, _) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
            return colCursor != cursor || IsCoveredColumnRef(index, table, expr, ctx);
        }

        if (expr.Kind == ExprKind.Rowid)
        {
            if (expr.TableName == null)
                return false;
            var (rowidCursor, _, _) = ctx.ResolveColumnFull(expr.TableName, "rowid");
            if (rowidCursor != cursor)
                return true;
            for (int i = 0; i < table.Columns.Count; i++)
                if (IsIntegerPrimaryKey(table.Columns[i]))
                    return true;
            return false;
        }

        if (expr.Kind == ExprKind.Subquery || expr.Kind == ExprKind.In_Select || expr.Kind == ExprKind.Exists)
            return false;

        if (expr.LeftExpr != null && !CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, expr.LeftExpr, ctx))
            return false;

        if (expr.Filter != null && !CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, expr.Filter, ctx))
            return false;

        if (expr.Args != null)
        {
            for (int i = 0; i < expr.Args.Count; i++)
                if (!CanEvaluateCursorRefsFromCoveredIndex(index, table, cursor, expr.Args[i], ctx))
                    return false;
        }

        return true;
    }

    private static bool TryCompileIndexProbeRowidArg(
        Expr? expr,
        int innerCursor,
        int indexCursor,
        int targetReg,
        CompileContext ctx,
        VdbeBuilder b)
    {
        if (!ExprIsCursorRowid(expr, innerCursor, ctx))
            return false;
        b.AddOp2(Opcode.IdxRowid, indexCursor, targetReg);
        return true;
    }

    private static void CompileIndexProbeKey(
        IndexJoinProbe probe,
        int targetReg,
        CompileContext ctx,
        Dictionary<(int Cursor, int Column), int>? columnRegs)
    {
        var keyExprs = probe.OuterKeyExprs;
        int keyCount = Math.Max(1, probe.KeyColumnCount);
        if (keyExprs == null || keyExprs.Count < keyCount)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(probe.OuterKeyExpr, targetReg, ctx, columnRegs);
            else
                ExprCompiler.Compile(probe.OuterKeyExpr, targetReg, ctx);
            return;
        }

        for (int i = 0; i < keyCount; i++)
        {
            if (columnRegs != null)
                ExprCompiler.CompileWithColumnCache(keyExprs[i], targetReg + i, ctx, columnRegs);
            else
                ExprCompiler.Compile(keyExprs[i], targetReg + i, ctx);
        }
    }

    private static bool ExprRefsCursorOnlyAsRowid(Expr? expr, int cursor, CompileContext ctx)
    {
        if (expr == null)
            return true;
        if (expr.Kind == ExprKind.Column || expr.Kind == ExprKind.Rowid)
            return !ExprRefsCursor(expr, cursor, ctx) || ExprIsCursorRowid(expr, cursor, ctx);
        if (expr.Args == null)
            return true;
        foreach (var arg in expr.Args)
            if (!ExprRefsCursorOnlyAsRowid(arg, cursor, ctx))
                return false;
        return true;
    }

    private static bool ExprIsCursorRowid(Expr? expr, int cursor, CompileContext ctx)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Rowid)
        {
            if (expr.TableName == null)
                return false;
            var (rowidCursor, _) = ctx.ResolveColumn(expr.TableName, "rowid");
            return rowidCursor == cursor;
        }
        if (expr.Kind != ExprKind.Column)
            return false;

        var (colCursor, _, colInfo) = ctx.ResolveColumnFull(expr.TableName, expr.Name ?? "");
        return colCursor == cursor && colInfo != null && IsIntegerPrimaryKey(colInfo);
    }

    private static bool ExprRefsCursor(Expr? expr, int cursor, CompileContext ctx)
    {
        if (expr == null)
            return false;
        if (expr.Kind == ExprKind.Column)
        {
            var (colCursor, _) = ctx.ResolveColumn(expr.TableName, expr.Name ?? "");
            return colCursor == cursor;
        }
        if (expr.Kind == ExprKind.Rowid)
        {
            if (expr.TableName == null)
                return false;
            var (rowidCursor, _) = ctx.ResolveColumn(expr.TableName, "rowid");
            return rowidCursor == cursor;
        }
        if (expr.Args == null)
            return false;
        foreach (var arg in expr.Args)
            if (ExprRefsCursor(arg, cursor, ctx))
                return true;
        return false;
    }

    private static bool ExprRefsPriorIndexProbe(
        Expr? expr,
        int tableIndex,
        List<(int cursor, int endLabel)> cursorMap,
        IndexJoinProbe?[] indexProbe,
        CompileContext ctx)
    {
        if (expr == null)
            return false;
        for (int i = 1; i < tableIndex && i < cursorMap.Count && i < indexProbe.Length; i++)
            if (indexProbe[i] != null && ExprRefsCursor(expr, cursorMap[i].cursor, ctx))
                return true;
        return false;
    }

    private static bool IndexProbeRefsPriorIndexProbe(
        IndexJoinProbe probe,
        int tableIndex,
        List<(int cursor, int endLabel)> cursorMap,
        IndexJoinProbe?[] indexProbe,
        CompileContext ctx)
    {
        if (ExprRefsPriorIndexProbe(probe.OuterKeyExpr, tableIndex, cursorMap, indexProbe, ctx))
            return true;
        if (probe.OuterKeyExprs == null)
            return false;
        foreach (var expr in probe.OuterKeyExprs)
            if (ExprRefsPriorIndexProbe(expr, tableIndex, cursorMap, indexProbe, ctx))
                return true;
        return false;
    }

    private static IEnumerable<Expr?> IndexProbeCacheExpressions(
        List<ResultColumn> resultExprs,
        List<OrderByItem>? orderBy,
        Expr? where,
        Expr? residual,
        Expr? having,
        Expr?[] joinOnConds,
        int tableIndex,
        List<Expr>? groupBy = null)
    {
        foreach (var resultExpr in resultExprs)
            yield return resultExpr.Expression;
        if (orderBy != null)
            foreach (var item in orderBy)
                yield return item.Expr;
        if (groupBy != null)
            foreach (var item in groupBy)
                yield return item;
        yield return where;
        yield return residual;
        yield return having;
        for (int i = tableIndex + 1; i < joinOnConds.Length; i++)
            yield return joinOnConds[i];
    }

    private static bool HasSelfRef(List<FromItem> froms, string cteName)
    {
        foreach (var f in froms)
            if (string.Equals(f.TableName, cteName, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool TryGetOrderByColumnProduct(
        Select sel,
        CompileContext ctx,
        out int cursor,
        out int leftCol,
        out int rightCol)
    {
        cursor = -1;
        leftCol = -1;
        rightCol = -1;

        if (sel.OrderBy == null || sel.OrderBy.Count != 1)
            return false;
        if (sel.From.Count != 1)
            return false;

        var from = sel.From[0];
        if (from.TableName == null ||
            from.SubSelect != null ||
            from.ValuesList != null ||
            from.FuncName != null ||
            ctx.Schema.FindTable(from.TableName, from.SchemaName ?? "main") == null)
        {
            return false;
        }

        var expr = sel.OrderBy[0].Expr;
        if (expr.Kind != ExprKind.Binary ||
            !string.Equals(expr.Name, "*", StringComparison.Ordinal) ||
            expr.Args == null ||
            expr.Args.Count != 2 ||
            expr.Args[0].Kind != ExprKind.Column ||
            expr.Args[1].Kind != ExprKind.Column)
        {
            return false;
        }

        var (leftCursor, resolvedLeftCol, leftInfo) = ctx.ResolveColumnFull(expr.Args[0].TableName, expr.Args[0].Name ?? "");
        var (rightCursor, resolvedRightCol, rightInfo) = ctx.ResolveColumnFull(expr.Args[1].TableName, expr.Args[1].Name ?? "");
        if (leftInfo == null ||
            rightInfo == null ||
            leftCursor != rightCursor ||
            resolvedLeftCol < 0 ||
            resolvedRightCol < 0 ||
            leftInfo.IsGenerated ||
            rightInfo.IsGenerated ||
            QueryPlanningHelpers.IsIntegerPrimaryKey(leftInfo) ||
            QueryPlanningHelpers.IsIntegerPrimaryKey(rightInfo) ||
            !IsNumericColumn(leftInfo) ||
            !IsNumericColumn(rightInfo))
        {
            return false;
        }

        cursor = leftCursor;
        leftCol = resolvedLeftCol;
        rightCol = resolvedRightCol;
        return true;
    }

    private static bool IsNumericColumn(ColumnInfo col)
    {
        string type = (col.TypeName ?? "").Trim();
        return type.StartsWith("INT", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("REAL", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("DOUBLE", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("FLOAT", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("NUM", StringComparison.OrdinalIgnoreCase) ||
               type.StartsWith("DEC", StringComparison.OrdinalIgnoreCase);
    }

    private static QueryPlan? TryBuildLogicalExecutionAccessPath(Select sel, DatabaseSchema schema, bool caseSensitiveLike)
    {
        if (sel.From.Count != 1 ||
            sel.From[0].TableName == null ||
            sel.From[0].SubSelect != null ||
            sel.From[0].ValuesList != null ||
            sel.From[0].FuncName != null ||
            sel.Where == null)
        {
            return null;
        }

        try
        {
            var bound = new Binder(schema).BindSelect(sel);
            var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);
            var accessPath = FindSingleTableAccessPath(physical);
            if (accessPath == null)
                return null;

            if (accessPath.UsedTerms.Count == 0)
                return null;

            var residualWhere = RemovePlannedAccessTerms(sel.Where, accessPath);
            if (residualWhere != null && accessPath.RemainingTerms.Count == 0)
                return null;
            if (residualWhere != null && sel.OrderBy is { Count: > 0 })
                return null;

            var source = sel.From[0];
            var tableName = source.TableName!;
            var table = schema.FindTable(tableName, source.SchemaName ?? "main");
            if (table == null)
                return null;

            var oldAccessPath = SelectQueryPlan(
                CollectWhereTerms(sel.Where),
                source.Alias ?? tableName,
                table,
                schema,
                caseSensitiveLike);
            if (!SameExecutionAccessPath(accessPath, oldAccessPath))
                return null;

            return accessPath;
        }
        catch (SatsaviException)
        {
            return null;
        }
    }

    private static QueryPlan? FindSingleTableAccessPath(PhysicalPlanNode node)
    {
        if (node.AccessPath != null &&
            node.Kind is PhysicalPlanKind.RowidSeek or
                PhysicalPlanKind.RowidRangeScan or
                PhysicalPlanKind.IndexScan or
                PhysicalPlanKind.IndexSeek or
                PhysicalPlanKind.IndexRangeScan)
        {
            return node.AccessPath;
        }

        foreach (var child in node.Children)
        {
            var accessPath = FindSingleTableAccessPath(child);
            if (accessPath != null)
                return accessPath;
        }

        return null;
    }

    private static bool SameExecutionAccessPath(QueryPlan left, QueryPlan right)
    {
        if (left.Type != right.Type)
            return false;

        if (!string.Equals(left.IndexName ?? "", right.IndexName ?? "", StringComparison.OrdinalIgnoreCase))
            return false;

        return (left.IndexPrefixTerms?.Count ?? 0) == (right.IndexPrefixTerms?.Count ?? 0);
    }

    private static void MarkUntrackedResidualIfNeeded(Expr? where, QueryPlan plan)
    {
        var residualWhere = RemovePlannedAccessTerms(where, plan);
        if (residualWhere == null || plan.RemainingTerms.Count > 0)
            return;

        plan.RemainingTerms.Add(new WhereTerm
        {
            ExprSql = StatementSerializer.ExprToSql(residualWhere),
            ValueExpr = residualWhere,
        });
    }

    internal static void CompileSelect(
        Select sel,
        VdbeBuilder b,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike)
        => SelectPipeline.Compile(sel, b, schema, pool, caseSensitiveLike);

    internal static void CompileLegacySelect(
        Select sel,
        VdbeBuilder b,
        DatabaseSchema schema,
        StringInterningPool? pool,
        bool caseSensitiveLike)
    {
        sel = NormalizeForCompilation(sel, schema, caseSensitiveLike);
        var selectPlan = SelectPlanBuilder.Build(sel, schema, caseSensitiveLike, out var plannedForExecution);
        sel = plannedForExecution;
        PlanInvariantValidator.Validate(sel, selectPlan, schema);
        var logicalExecutionAccessPath = TryBuildLogicalExecutionAccessPath(sel, schema, caseSensitiveLike);

        int initAddr = b.AddOp1(Opcode.Init, 0);

        var ctx = new CompileContext { Builder = b, Schema = schema };

        if (TryCompileRecursiveCounterMax(sel, b, ctx, initAddr))
            return;

        int cursorCount = 0;
        var cursorMap = new List<(int cursor, int endLabel)>();

        var pendingOpens = new List<(int cursor, int rootPage, string alias, TableInfo ti)>();
        var pendingValues = new List<(int cursor, List<List<Expr>> rows, int nCols)>();
        var pendingTvfs = new List<(int cursor, string funcName, List<Expr> args, string alias, TableInfo ti)>();
        var pendingSubSelects = new List<(int cursor, Select subSel)>();

        var cteNameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (sel.Ctes != null)
            foreach (var cte in sel.Ctes) cteNameSet.Add(cte.Name);

        foreach (var fromItem in sel.From)
        {
            if (fromItem.ValuesList != null)
            {

                int vCursor = cursorCount++;
                int nValCols = fromItem.ValuesList.Count > 0 ? fromItem.ValuesList[0].Count : 1;
                var vColNames = fromItem.ValuesColumns;
                var vTi = new TableInfo { Name = fromItem.Alias ?? "__values", Schema = "main" };
                for (int ci = 0; ci < nValCols; ci++)
                    vTi.Columns.Add(new ColumnInfo
                    {
                        Name = (vColNames != null && ci < vColNames.Count) ? vColNames[ci] : $"column{ci + 1}",
                        Index = ci
                    });
                ctx.Tables.Add((fromItem.Alias ?? "__values", vTi, vCursor));
                int vEndLabel = b.MakeLabel();
                cursorMap.Add((vCursor, vEndLabel));
                pendingOpens.Add((vCursor, -2, fromItem.Alias ?? "__values", vTi));
                pendingValues.Add((vCursor, fromItem.ValuesList, nValCols));
            }
            else if (fromItem.TableName != null)
            {
                bool isCte = cteNameSet.Contains(fromItem.TableName);
                var table = !isCte ? schema.FindTable(fromItem.TableName, fromItem.SchemaName ?? "main") : null;
                int cursor = cursorCount++;

                string alias = fromItem.Alias ?? fromItem.TableName;

                if (!isCte && table != null && table.IsView && !string.IsNullOrEmpty(table.ViewSql))
                {
                    var viewSelect = new Parser(table.ViewSql, pool).ParseSelect();
                    var subTi = MetadataCompiler.MakeSubSelectTableInfo(alias, viewSelect);
                    ctx.Tables.Add((alias, subTi, cursor));
                    int endLabel = b.MakeLabel();
                    cursorMap.Add((cursor, endLabel));
                    pendingOpens.Add((cursor, -1, alias, subTi));
                    pendingSubSelects.Add((cursor, viewSelect));
                }
                else
                {
                    if (!isCte && table == null)
                        throw new SatsaviException($"no such table: {fromItem.TableName}");
                    int rootPage = table?.RootPage > 0 ? table.RootPage : 1;
                    var ti = table ?? MetadataCompiler.MakeStubTable(fromItem.TableName);
                    ctx.Tables.Add((alias, ti, cursor));
                    int endLabel = b.MakeLabel();
                    cursorMap.Add((cursor, endLabel));
                    if (!isCte)
                        pendingOpens.Add((cursor, rootPage, alias, ti));
                }

            }
            else if (fromItem.SubSelect != null)
            {
                int cursor = cursorCount++;

                var subTi = MetadataCompiler.MakeSubSelectTableInfo(fromItem.Alias ?? "__sub", fromItem.SubSelect);
                ctx.Tables.Add((fromItem.Alias, subTi, cursor));
                int endLabel = b.MakeLabel();
                cursorMap.Add((cursor, endLabel));
                pendingOpens.Add((cursor, -1, fromItem.Alias, subTi));
                pendingSubSelects.Add((cursor, fromItem.SubSelect));
            }
            else if (fromItem.FuncName != null)
            {

                int cursor = cursorCount++;
                string tvfAlias = fromItem.Alias ?? fromItem.FuncName;
                var tvfTi = MetadataCompiler.MakeTvfTableInfo(fromItem.FuncName, tvfAlias);
                ctx.Tables.Add((tvfAlias, tvfTi, cursor));
                int endLabel = b.MakeLabel();
                cursorMap.Add((cursor, endLabel));

                pendingTvfs.Add((cursor, fromItem.FuncName, fromItem.FuncArgs ?? new List<Expr>(), tvfAlias, tvfTi));
            }
        }

        b.JumpHere(initAddr);

        b.AddOp3(Opcode.Transaction, 0, 0, 0);

        if (sel.Ctes != null)
        {
            var processedCteDefs = new List<CteDefinition>();
            foreach (var cte in sel.Ctes)
            {

                bool isRecursive = cte.Body.CompoundOp == CompoundOp.UnionAll
                    && cte.Body.Prior != null
                    && HasSelfRef(cte.Body.From, cte.Name);


                if (isRecursive)
                {
                    CompileRecursiveCte(cte, b, schema, ctx, ref cursorCount, cursorMap);
                    processedCteDefs.Add(cte);
                    continue;
                }

                int cteCursor = cursorCount++;
                b.AllocCursor(cteCursor + 1);
                b.AddOp2(Opcode.OpenEphemeral, cteCursor, 0);


                var cteTi = MetadataCompiler.MakeSubSelectTableInfo(cte.Name, cte.Body, cte.ColumnNames);



                string cteBodySql = StatementSerializer.SelectToSql(cte.Body);

                if (processedCteDefs.Count > 0)
                {
                    var withSb = new System.Text.StringBuilder();
                    for (int _wi = 0; _wi < processedCteDefs.Count; _wi++)
                    {
                        if (_wi > 0) withSb.Append(", ");
                        withSb.Append(processedCteDefs[_wi].Name)
                              .Append(" AS (")
                              .Append(StatementSerializer.SelectToSql(processedCteDefs[_wi].Body))
                              .Append(')');
                    }
                    if (withSb.Length > 0)
                        cteBodySql = "WITH " + withSb + " " + cteBodySql;
                }
                b.AddOp4Str(Opcode.SubQueryEval, cteCursor, 0, 0, cteBodySql);

                ctx.CteDefs[cte.Name] = (cteCursor, cteTi);

                for (int i = 0; i < ctx.Tables.Count; i++)
                {
                    var (alias, ti, oldCursor) = ctx.Tables[i];
                    if (string.Equals(ti.Name, cte.Name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(alias, cte.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        ctx.Tables[i] = (alias, cteTi, cteCursor);
                        for (int j = 0; j < cursorMap.Count; j++)
                            if (cursorMap[j].cursor == oldCursor)
                            { cursorMap[j] = (cteCursor, cursorMap[j].endLabel); break; }
                    }
                }
                processedCteDefs.Add(cte);
            }
        }

        foreach (var (cursor, rootPage, alias, ti) in pendingOpens)
        {

            b.AllocCursor(cursor + 1);
            if (ti.IsFts5 || ti.IsRTree || ti.IsFts5Vocab)
                b.AddOp4Str(Opcode.OpenRead, cursor, 0, 0, ti.Name);
            else if (rootPage >= 0)
            {
                bool isAttached = !string.Equals(ti.Schema, "main", StringComparison.OrdinalIgnoreCase);
                if (isAttached)
                    b.AddOp4Str(Opcode.OpenRead, cursor, rootPage, 0, $"{ti.Schema}.{ti.Name}");
                else
                    b.AddOp3(Opcode.OpenRead, cursor, rootPage, 0);
            }
            else
                b.AddOp2(Opcode.OpenEphemeral, cursor, 0);
        }

        var rTreeCursors = new Dictionary<int, (TableInfo ti, string? alias)>();
        for (int _ri = 0; _ri < pendingOpens.Count; _ri++)
        {
            var p = pendingOpens[_ri];
            if (p.ti.IsRTree) rTreeCursors[p.cursor] = (p.ti, p.alias);
        }

        foreach (var (vCur, rows, nvc) in pendingValues)
        {
            int vRowidReg = b.AllocReg(1);
            int vRecReg = b.AllocReg(1);
            int vColBase = b.AllocReg(Math.Max(nvc, 1));
            b.AddOp2(Opcode.Integer, 0, vRowidReg);
            foreach (var row in rows)
            {
                for (int ci = 0; ci < nvc; ci++)
                {
                    if (ci < row.Count)
                        ExprCompiler.Compile(row[ci], vColBase + ci, ctx);
                    else
                        b.AddOp2(Opcode.Null, 0, vColBase + ci);
                }
                b.AddOp3(Opcode.MakeRecord, vColBase, nvc, vRecReg);
                b.AddOp2(Opcode.AddImm, vRowidReg, 1);
                b.AddOp3(Opcode.Insert, vCur, vRecReg, vRowidReg);
            }
        }

        var tvfJoinInfo = new Dictionary<int, (string funcName, List<Expr> args, int argReg)>();
        foreach (var (tvfCur, funcName, args, tvfAlias, _) in pendingTvfs)
        {
            b.AllocCursor(tvfCur + 1);
            b.AddOp2(Opcode.OpenEphemeral, tvfCur, 0);

            int arg0Reg = ctx.AllocTemp(Math.Max(args.Count, 1));
            int tvfPos = cursorMap.FindIndex(c => c.cursor == tvfCur);
            if (tvfPos > 0)
            {
                tvfJoinInfo[tvfCur] = (funcName, args, arg0Reg);
            }
            else
            {
                for (int ai = 0; ai < args.Count; ai++)
                    ExprCompiler.Compile(args[ai], arg0Reg + ai, ctx);
                if (args.Count == 0)
                    b.AddOp2(Opcode.Null, 0, arg0Reg);
                b.AddOp4Str(Opcode.TvfOpen, tvfCur, arg0Reg, args.Count, funcName);
            }
        }

        foreach (var (subCur, subSel) in pendingSubSelects)
        {
            string subSql = StatementSerializer.SelectToSql(subSel);
            b.AddOp4Str(Opcode.SubQueryEval, subCur, 0, 0, subSql);
        }

        var resultExprs = ExpandResultColumns(sel.Columns, ctx);
        int nCols = resultExprs.Count;


        ResolveOrderByAliases(sel.OrderBy, resultExprs);
        ResolveGroupByOrdinals(sel.GroupBy, resultExprs);

        if (sel.WindowDefs != null && sel.WindowDefs.Count > 0)
        {
            var namedWindows = WindowDictionaryPool.Rent();
            foreach (var (wname, wspec) in sel.WindowDefs)
                namedWindows[wname] = wspec;
            foreach (var re in resultExprs)
                ResolveWindowNames(re.Expression, namedWindows);
            WindowDictionaryPool.Return(namedWindows);
        }

        bool isAgg = sel.GroupBy != null && sel.GroupBy.Count > 0;
        bool hasWindowFuncs = false;
        foreach (var re in resultExprs)
        {
            if (!isAgg && ContainsAggCall(re.Expression)) isAgg = true;
            if (!hasWindowFuncs && HasWindowFunc(re.Expression)) hasWindowFuncs = true;
            if (isAgg && hasWindowFuncs) break;
        }

        if (TryCompileSimpleCountStar(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return;
        }

        if (TryCompileSimpleTableAggregates(sel, resultExprs, ctx, b, cursorMap))
        {
            return;
        }

        if (TryCompileThreeBucketCaseCount(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return;
        }

        if (hasWindowFuncs && TryCompileStreamingBoundedRowsSumWindow(sel, resultExprs, ctx, b, ref cursorCount))
        {
            return;
        }

        if (hasWindowFuncs && TryCompileStreamingRankDenseRankWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return;
        }

        if (hasWindowFuncs && TryCompileStreamingPartitionedRowNumberWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return;
        }

        if (hasWindowFuncs && TryCompileStreamingOrderedRunningWindow(sel, resultExprs, schema, ctx, b, ref cursorCount, cursorMap))
        {
            return;
        }

        if (TryCompileIndexedCountGroupBy(sel, resultExprs, schema, ctx, b, ref cursorCount))
        {
            return;
        }

        if (hasWindowFuncs && !isAgg)
        {
            List<OrderByItem>? overOrderBy = null;
            List<Expr>? partitionBy = null;
            foreach (var rc in resultExprs)
            {
                if (overOrderBy == null)
                {
                    var found = FindWindowFuncWithOverOrderBy(rc.Expression);
                    if (found != null) overOrderBy = found.Over!.OrderBy;
                }
                if (partitionBy == null)
                {
                    var found = FindWindowFuncWithOverPartition(rc.Expression);
                    if (found != null) partitionBy = found.Over!.PartitionBy;
                }
                if (overOrderBy != null && partitionBy != null) break;
            }
            overOrderBy ??= new List<OrderByItem>();
            partitionBy ??= new List<Expr>();
            int nWinOrderBy = overOrderBy.Count;
            int nPartitionBy = partitionBy.Count;
            int nSortKey = nPartitionBy + nWinOrderBy;

            var nonWinCols = new List<ResultColumn>(resultExprs.Count);
            foreach (var re in resultExprs)
                if (!HasWindowFunc(re.Expression)) nonWinCols.Add(re);
            int nNonWin = nonWinCols.Count;

            var lagLeadArgExprs = new List<Expr>(8);
            var lagLeadSorterCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);

            var aggWinFuncs = new List<(Expr expr, string name, int argDataCol)>(8);
            var aggWinArgExprs = new List<Expr>(8);
            var aggWinArgCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
            var winAggNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "SUM", "AVG", "COUNT", "MIN", "MAX", "TOTAL" };

            var tempWinExprs = new List<Expr>(8);
            bool needsTotalRowsFromExprs = false, needsCumeDist = false;

            foreach (var re in resultExprs)
            {
                tempWinExprs.Clear();
                CollectWindowFuncExprs(re.Expression, tempWinExprs);
                foreach (var e in tempWinExprs)
                {
                    var eName = e.Name;
                    if (eName != null)
                    {
                        if (eName.Equals("NTILE", StringComparison.OrdinalIgnoreCase) ||
                            eName.Equals("PERCENT_RANK", StringComparison.OrdinalIgnoreCase))
                            needsTotalRowsFromExprs = true;
                        if (eName.Equals("CUME_DIST", StringComparison.OrdinalIgnoreCase))
                        { needsTotalRowsFromExprs = true; needsCumeDist = true; }
                    }

                    if (e.Over == null || !winAggNames.Contains(eName ?? "")) continue;
                    if (aggWinArgCols.ContainsKey(e)) continue;
                    Expr? argExpr = (e.Args?.Count >= 1
                        && !(string.Equals(eName, "COUNT", StringComparison.OrdinalIgnoreCase)
                             && e.Args[0].Kind == ExprKind.Star))
                        ? e.Args[0] : null;
                    int dataCol;
                    if (argExpr != null)
                    {
                        if (!aggWinArgCols.TryGetValue(argExpr, out dataCol))
                        {
                            dataCol = nNonWin + lagLeadArgExprs.Count + aggWinArgExprs.Count;
                            aggWinArgCols[argExpr] = dataCol;
                            aggWinArgExprs.Add(argExpr);
                        }
                    }
                    else
                    {
                        dataCol = -1;
                    }
                    aggWinArgCols[e] = dataCol;
                    aggWinFuncs.Add((e, eName!, dataCol));
                }
            }

            foreach (var re in resultExprs)
            {
                tempWinExprs.Clear();
                CollectWindowFuncExprs(re.Expression, tempWinExprs);
                foreach (var e in tempWinExprs)
                {
                    if (e.Args?.Count >= 1 &&
                        (string.Equals(e.Name, "LAG", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(e.Name, "LEAD", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!lagLeadSorterCols.ContainsKey(e))
                        {
                            lagLeadSorterCols[e] = nNonWin + lagLeadArgExprs.Count + aggWinArgExprs.Count;
                            lagLeadArgExprs.Add(e.Args[0]);
                        }
                    }
                }
            }
            int nStoredData = nNonWin + aggWinArgExprs.Count + lagLeadArgExprs.Count;

            var firstLastNthArgExprs = new List<Expr>();
            var firstLastNthSorterCols = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
            var flnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { "FIRST_VALUE", "LAST_VALUE", "NTH_VALUE" };
            foreach (var re in resultExprs)
            {
                tempWinExprs.Clear();
                CollectWindowFuncExprs(re.Expression, tempWinExprs);
                foreach (var e in tempWinExprs)
                {
                    if (!flnNames.Contains(e.Name ?? "") || e.Args?.Count < 1) continue;
                    if (!firstLastNthSorterCols.ContainsKey(e))
                    {
                        int dataColFln = nStoredData + firstLastNthArgExprs.Count;
                        firstLastNthSorterCols[e] = dataColFln;
                        firstLastNthArgExprs.Add(e.Args[0]);
                    }
                }
            }
            nStoredData += firstLastNthArgExprs.Count;

            var outerOBStoredExprs = new List<Expr>();
            int outerOBStoredOffset = nStoredData;
            if ((sel.OrderBy?.Count ?? 0) > 0)
            {
                foreach (var ob in sel.OrderBy!)
                    outerOBStoredExprs.Add(ob.Expr);
                nStoredData += outerOBStoredExprs.Count;
            }

            bool needsTotalRows = needsTotalRowsFromExprs;
            if (!needsTotalRows)
                foreach (var f in aggWinFuncs)
                {
                    var over = f.expr.Over;
                    if (over?.FrameEnd == WindowFrameBound.UnboundedFollowing ||
                        over?.FrameStart == WindowFrameBound.UnboundedFollowing ||
                        over?.FrameEnd == WindowFrameBound.Following ||
                        over?.FrameStart == WindowFrameBound.Following)
                    { needsTotalRows = true; break; }
                }

            int wSorterCur = cursorCount++;
            b.AllocCursor(wSorterCur + 1);
            var wDescFlags = new int[Math.Max(nSortKey, 1)];
            for (int k = 0; k < nWinOrderBy; k++)
                wDescFlags[nPartitionBy + k] = overOrderBy[k].Desc ? 1 : 0;
            b.AddOp4(Opcode.SorterOpen, wSorterCur, Math.Max(nSortKey, 1), 0,
                     new P4Union { Ai = wDescFlags },
                     P4Type.IntArray);

            int wSortBase = ctx.AllocTemp(Math.Max(nSortKey, 1) + Math.Max(nStoredData, 1));
            var wLoopTops = new List<int>();

            var wJoinOnConds = new Expr?[cursorMap.Count];
            for (int i = 1; i < cursorMap.Count; i++)
            {
                var fi = sel.From.Count > i ? sel.From[i] : null;
                if (fi != null) wJoinOnConds[i] = BuildJoinCondExpr(fi);
            }

            for (int i = 0; i < cursorMap.Count; i++)
            {
                var (wcur, wendLabel) = cursorMap[i];
                b.AddOp2(Opcode.Rewind, wcur, wendLabel);
                wLoopTops.Add(b.Vdbe.NOp);
            }

            int wSkipLabel = b.MakeLabel();

            for (int i = 1; i < cursorMap.Count; i++)
            {
                if (wJoinOnConds[i] == null) continue;
                int condR = ctx.AllocTemp();
                ExprCompiler.Compile(wJoinOnConds[i]!, condR, ctx);
                b.AddOp2(Opcode.IfNot, condR, wSkipLabel);
            }
            if (sel.Where != null)
            {
                int wCondReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Where, wCondReg, ctx);
                b.AddOp2(Opcode.IfNot, wCondReg, wSkipLabel);
            }

            for (int k = 0; k < nPartitionBy; k++)
                ExprCompiler.Compile(partitionBy[k], wSortBase + k, ctx);
            for (int k = 0; k < nWinOrderBy; k++)
                ExprCompiler.Compile(overOrderBy[k].Expr, wSortBase + nPartitionBy + k, ctx);

            for (int k = 0; k < nNonWin; k++)
                ExprCompiler.Compile(nonWinCols[k].Expression!, wSortBase + nSortKey + k, ctx);

            for (int k = 0; k < aggWinArgExprs.Count; k++)
                ExprCompiler.Compile(aggWinArgExprs[k], wSortBase + nSortKey + nNonWin + k, ctx);

            for (int k = 0; k < lagLeadArgExprs.Count; k++)
                ExprCompiler.Compile(lagLeadArgExprs[k], wSortBase + nSortKey + nNonWin + aggWinArgExprs.Count + k, ctx);

            int flnBaseOff = nNonWin + aggWinArgExprs.Count + lagLeadArgExprs.Count;
            for (int k = 0; k < firstLastNthArgExprs.Count; k++)
                ExprCompiler.Compile(firstLastNthArgExprs[k], wSortBase + nSortKey + flnBaseOff + k, ctx);
            for (int k = 0; k < outerOBStoredExprs.Count; k++)
                ExprCompiler.Compile(outerOBStoredExprs[k], wSortBase + nSortKey + outerOBStoredOffset + k, ctx);
            b.AddOp3(Opcode.SorterInsert, wSorterCur, wSortBase, Math.Max(nSortKey, 1) + nStoredData);

            b.ResolveLabel(wSkipLabel);
            for (int i = cursorMap.Count - 1; i >= 0; i--)
            {
                var (wcur, wendLabel) = cursorMap[i];
                b.AddOp2(Opcode.Next, wcur, wLoopTops[i]);
                b.ResolveLabel(wendLabel);
            }

            b.AddOp1(Opcode.SorterSort, wSorterCur);

            var windowAggRegs = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
            foreach (var (aggExpr, aggFn, _) in aggWinFuncs)
            {
                string fn = aggFn.ToUpperInvariant();
                if (fn == "AVG")
                {
                    int sumR = ctx.AllocTemp();
                    int cntR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, sumR);
                    b.AddOp2(Opcode.Integer, 0, cntR);
                    windowAggRegs[aggExpr] = sumR;
                }
                else if (fn == "COUNT")
                {
                    int cntR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, cntR);
                    windowAggRegs[aggExpr] = cntR;
                }
                else if (fn is "MIN" or "MAX")
                {
                    int minMaxR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, minMaxR);
                    windowAggRegs[aggExpr] = minMaxR;
                }
                else
                {
                    int sumR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, sumR);
                    windowAggRegs[aggExpr] = sumR;
                }
            }
            ctx.WindowAggRegs = windowAggRegs.Count > 0 ? windowAggRegs : null;

            var rangeRunningRegs = new Dictionary<Expr, int>(ReferenceEqualityComparer.Instance);
            if (nWinOrderBy > 0)
            {
                foreach (var (aggExpr, aggFn, _) in aggWinFuncs)
                {
                    if (!IsRangeIncrementalOptimized(aggExpr.Over, aggFn)) continue;
                    int runR = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, runR);
                    rangeRunningRegs[aggExpr] = runR;
                }
            }

            int wCounterReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, wCounterReg);
            ctx.WindowCounterReg = wCounterReg;

            int wRowIdxReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, -1, wRowIdxReg);

            int wAbsRowIdxReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, -1, wAbsRowIdxReg);

            int wPartStartReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 0, wPartStartReg);

            int wRankReg = ctx.AllocTemp();
            int wDenseRankReg = ctx.AllocTemp();
            int isFirstRowReg = ctx.AllocTemp();
            b.AddOp2(Opcode.Integer, 1, wRankReg);
            b.AddOp2(Opcode.Integer, 1, wDenseRankReg);
            b.AddOp2(Opcode.Integer, 1, isFirstRowReg);
            ctx.WindowRankReg = wRankReg;
            ctx.WindowDenseRankReg = wDenseRankReg;

            int curKeyBase = -1;
            int prevKeyBase = -1;
            if (nSortKey > 0)
            {
                curKeyBase = ctx.AllocTemp(nSortKey);
                prevKeyBase = ctx.AllocTemp(nSortKey);
                for (int k = 0; k < nSortKey; k++)
                    b.AddOp2(Opcode.Null, 0, prevKeyBase + k);
                ctx.WindowPrevKeyBase = prevKeyBase;
                ctx.WindowCurKeyBase = curKeyBase;
                ctx.WindowNOrderBy = nSortKey;
            }

            ctx.WindowSorterCur = wSorterCur;
            ctx.WindowPartStartReg = wPartStartReg;
            ctx.WindowLagLeadSorterCols = lagLeadSorterCols;
            ctx.WindowFirstLastNthSorterCols = firstLastNthSorterCols.Count > 0
                                                ? firstLastNthSorterCols : null;

            int wTotalRowsReg = -1;
            if (needsTotalRows)
            {
                wTotalRowsReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, wTotalRowsReg);
                int preScanEndLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, wSorterCur, preScanEndLabel);
                int preScanTop = b.Vdbe.NOp;
                b.AddOp2(Opcode.AddImm, wTotalRowsReg, 1);
                b.AddOp2(Opcode.SorterNext, wSorterCur, preScanTop);
                b.ResolveLabel(preScanEndLabel);
                ctx.WindowTotalRowsReg = wTotalRowsReg;
            }

            bool needsPerPartitionTotal = needsTotalRows && nPartitionBy > 0;
            int wPartTotalRowsReg = -1;
            if (needsPerPartitionTotal)
            {
                wPartTotalRowsReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 1, wPartTotalRowsReg);
                ctx.WindowTotalRowsReg = wPartTotalRowsReg;
            }

            int wCumeDistNumReg = -1;
            if (needsCumeDist)
            {
                wCumeDistNumReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 1, wCumeDistNumReg);
                ctx.WindowCumeDistNumReg = wCumeDistNumReg;
            }

            bool needsPartEnd = nPartitionBy > 0 && wTotalRowsReg >= 0;
            if (needsPartEnd)
            {
                needsPartEnd = false;
                foreach (var f in aggWinFuncs)
                {
                    var over = f.expr.Over;
                    var ft = over?.FrameType ?? WindowFrameType.Rows;
                    if (over?.FrameEnd == WindowFrameBound.UnboundedFollowing ||
                        (ft == WindowFrameType.Range &&
                         (over?.FrameEnd == WindowFrameBound.Following ||
                          over?.FrameEnd == WindowFrameBound.CurrentRow ||
                          over?.FrameStart == WindowFrameBound.Preceding ||
                          over?.FrameStart == WindowFrameBound.Following)))
                    { needsPartEnd = true; break; }
                }
            }
            int wPartEndReg = -1;
            if (needsPartEnd)
            {
                wPartEndReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Integer, 0, wPartEndReg);
            }

            bool hasRangeFrames = false;
            foreach (var f in aggWinFuncs)
                if (!IsDefaultFrame(f.expr.Over) &&
                    (f.expr.Over?.FrameType ?? WindowFrameType.Rows) == WindowFrameType.Range)
                { hasRangeFrames = true; break; }
            int orderBySorterKeyIdx = nPartitionBy;

            int wSortEndLabel = b.MakeLabel();


            bool hasOuterOrderBy = (sel.OrderBy?.Count ?? 0) > 0;
            int outerSortCur = -1;
            int outerSortBase = -1;
            int nOuterOB = sel.OrderBy?.Count ?? 0;
            if (hasOuterOrderBy)
            {
                outerSortCur = cursorCount++;
                b.AllocCursor(outerSortCur + 1);
                var outerDescFlags = new int[nOuterOB];
                var outerCollFlags = new string?[nOuterOB];
                for (int k = 0; k < nOuterOB; k++)
                {
                    outerDescFlags[k] = sel.OrderBy![k].Desc ? 1 : 0;
                    outerCollFlags[k] = ExprCompiler.GetOrderByCollation(sel.OrderBy[k].Expr, ctx);
                }
                b.AddOp4(Opcode.SorterOpen, outerSortCur, nOuterOB, 0,
                         new P4Union { Ai = outerDescFlags, P = outerCollFlags }, P4Type.IntArray);
                outerSortBase = ctx.AllocTemp(nOuterOB + nCols);
            }

            int wLimitReg = -1;
            int wOffsetReg = -1;
            bool hasWLimit = sel.Limit != null;
            int wLimitHitLabel = hasWLimit ? b.MakeLabel() : -1;
            if (sel.Limit != null)
            {
                wLimitReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Limit, wLimitReg, ctx);
                int wLimitZeroLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, wLimitReg, wLimitZeroLabel);
                int wLimitSkipZero = b.MakeLabel();
                b.AddOp2(Opcode.Goto, 0, wLimitSkipZero);
                b.ResolveLabel(wLimitZeroLabel);
                b.AddOp0(Opcode.Halt);
                b.ResolveLabel(wLimitSkipZero);
            }
            if (sel.Offset != null)
            {
                wOffsetReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Offset, wOffsetReg, ctx);
            }

            b.AddOp2(Opcode.Rewind, wSorterCur, wSortEndLabel);
            int wSortLoopTop = b.Vdbe.NOp;

            b.AddOp2(Opcode.AddImm, wCounterReg, 1);
            b.AddOp2(Opcode.AddImm, wRowIdxReg, 1);
            b.AddOp2(Opcode.AddImm, wAbsRowIdxReg, 1);

            if (nSortKey > 0)
            {
                b.AddOp3(Opcode.SorterKeys, wSorterCur, curKeyBase, nSortKey);

                int firstRowLabel = b.MakeLabel();
                int partChangedLabel = b.MakeLabel();
                int orderChangedLabel = b.MakeLabel();
                int notChangedLabel = b.MakeLabel();

                b.AddOp2(Opcode.If, isFirstRowReg, firstRowLabel);


                if (nPartitionBy > 0)
                {
                    for (int k = 0; k < nPartitionBy; k++)
                        b.AddOp3(Opcode.Ne, prevKeyBase + k, partChangedLabel, curKeyBase + k);
                }

                if (nWinOrderBy > 0)
                {
                    for (int k = 0; k < nWinOrderBy; k++)
                        b.AddOp3(Opcode.Ne, prevKeyBase + nPartitionBy + k, orderChangedLabel, curKeyBase + nPartitionBy + k);
                }
                b.AddOp2(Opcode.Goto, 0, notChangedLabel);


                b.ResolveLabel(orderChangedLabel);
                b.AddOp2(Opcode.SCopy, wCounterReg, wRankReg);
                b.AddOp2(Opcode.AddImm, wDenseRankReg, 1);
                for (int k = 0; k < nSortKey; k++)
                    b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
                if (needsCumeDist && wCumeDistNumReg >= 0)
                    EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);
                b.AddOp2(Opcode.Goto, 0, notChangedLabel);


                b.ResolveLabel(partChangedLabel);
                b.AddOp2(Opcode.Integer, 1, wCounterReg);
                b.AddOp2(Opcode.Integer, 1, wRankReg);
                b.AddOp2(Opcode.Integer, 1, wDenseRankReg);
                b.AddOp2(Opcode.Integer, 0, wRowIdxReg);
                b.AddOp2(Opcode.SCopy, wAbsRowIdxReg, wPartStartReg);

                foreach (var (wAggExpr, wAggFn, _) in aggWinFuncs)
                {
                    if (!IsDefaultFrame(wAggExpr.Over)) continue;
                    int runReg = windowAggRegs[wAggExpr];
                    string wFn = wAggFn.ToUpperInvariant();
                    if (wFn is "COUNT" or "SUM" or "TOTAL")
                        b.AddOp2(Opcode.Integer, 0, runReg);
                    else if (wFn == "AVG")
                    { b.AddOp2(Opcode.Integer, 0, runReg); b.AddOp2(Opcode.Integer, 0, runReg + 1); }
                    else if (wFn is "MIN" or "MAX")
                        b.AddOp2(Opcode.Null, 0, runReg);
                }
                foreach (var (wAggExpr2, _, _) in aggWinFuncs)
                    if (rangeRunningRegs.TryGetValue(wAggExpr2, out int rr))
                        b.AddOp2(Opcode.Integer, 0, rr);
                for (int k = 0; k < nSortKey; k++)
                    b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
                if (needsPartEnd)
                    EmitPartitionEndScan(wSorterCur, wAbsRowIdxReg, wPartEndReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, ctx, b);
                if (needsPerPartitionTotal && wPartTotalRowsReg >= 0)
                    EmitPartitionRowCountScan(wSorterCur, wAbsRowIdxReg, wTotalRowsReg,
                        curKeyBase, nPartitionBy, wPartTotalRowsReg, ctx, b);
                if (needsCumeDist && wCumeDistNumReg >= 0)
                    EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);
                b.AddOp2(Opcode.Goto, 0, notChangedLabel);


                b.ResolveLabel(firstRowLabel);
                for (int k = 0; k < nSortKey; k++)
                    b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
                b.AddOp2(Opcode.Integer, 0, isFirstRowReg);
                if (needsPartEnd)
                    EmitPartitionEndScan(wSorterCur, wAbsRowIdxReg, wPartEndReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, ctx, b);
                if (needsPerPartitionTotal && wPartTotalRowsReg >= 0)
                    EmitPartitionRowCountScan(wSorterCur, wAbsRowIdxReg, wTotalRowsReg,
                        curKeyBase, nPartitionBy, wPartTotalRowsReg, ctx, b);
                if (needsCumeDist && wCumeDistNumReg >= 0)
                    EmitCumeDistScan(wSorterCur, wAbsRowIdxReg, wPartStartReg,
                        wTotalRowsReg, curKeyBase, nPartitionBy, nWinOrderBy, wCumeDistNumReg, ctx, b);

                b.ResolveLabel(notChangedLabel);
            }

            int nAllStoredData = nStoredData;
            int wDataBase = ctx.AllocTemp(Math.Max(nAllStoredData, 1));
            if (nAllStoredData > 0)
                b.AddOp3(Opcode.SorterData, wSorterCur, wDataBase, nAllStoredData);

            if (windowAggRegs.Count > 0)
            {

                int nAggArgCols = aggWinArgExprs.Count;
                int aggArgBase = nAggArgCols > 0 ? wDataBase + nNonWin : -1;

                foreach (var (aggExpr, aggFn, argDataCol) in aggWinFuncs)
                {

                    if (!IsDefaultFrame(aggExpr.Over)) continue;

                    string fn = aggFn.ToUpperInvariant();
                    int runReg = windowAggRegs[aggExpr];

                    if (fn == "COUNT")
                    {
                        b.AddOp2(Opcode.AddImm, runReg, 1);
                    }
                    else if (fn == "AVG")
                    {

                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                            b.AddOp3(Opcode.Add, runReg, argReg, runReg);
                            b.AddOp2(Opcode.AddImm, runReg + 1, 1);
                            b.ResolveLabel(skipNullL);
                        }
                    }
                    else if (fn is "SUM" or "TOTAL")
                    {
                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                            b.AddOp3(Opcode.Add, runReg, argReg, runReg);
                            b.ResolveLabel(skipNullL);
                        }
                    }
                    else if (fn == "MIN")
                    {
                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);

                            int alreadySetL = b.MakeLabel();
                            b.AddOp2(Opcode.NotNull, runReg, alreadySetL);
                            b.AddOp2(Opcode.SCopy, argReg, runReg);
                            b.AddOp2(Opcode.Goto, 0, skipNullL);
                            b.ResolveLabel(alreadySetL);

                            b.AddOp3(Opcode.Ge, argReg, skipNullL, runReg);
                            b.AddOp2(Opcode.SCopy, argReg, runReg);
                            b.ResolveLabel(skipNullL);
                        }
                    }
                    else if (fn == "MAX")
                    {
                        if (argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                            int alreadySetL = b.MakeLabel();
                            b.AddOp2(Opcode.NotNull, runReg, alreadySetL);
                            b.AddOp2(Opcode.SCopy, argReg, runReg);
                            b.AddOp2(Opcode.Goto, 0, skipNullL);
                            b.ResolveLabel(alreadySetL);

                            b.AddOp3(Opcode.Le, argReg, skipNullL, runReg);
                            b.AddOp2(Opcode.SCopy, argReg, runReg);
                            b.ResolveLabel(skipNullL);
                        }
                    }
                }

                if (rangeRunningRegs.Count > 0)
                {
                    foreach (var (aggExpr, aggFn, argDataCol) in aggWinFuncs)
                    {
                        if (!rangeRunningRegs.TryGetValue(aggExpr, out int rangeRunReg)) continue;
                        string fn = aggFn.ToUpperInvariant();
                        int resultReg = windowAggRegs[aggExpr];

                        if (fn == "COUNT")
                        {
                            if (argDataCol >= 0 && aggArgBase >= 0)
                            {
                                int argReg = aggArgBase + (argDataCol - nNonWin);
                                int skipNullL = b.MakeLabel();
                                b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                                b.AddOp2(Opcode.AddImm, rangeRunReg, 1);
                                b.ResolveLabel(skipNullL);
                            }
                            else
                                b.AddOp2(Opcode.AddImm, rangeRunReg, 1);
                        }
                        else if (fn is "SUM" or "TOTAL" && argDataCol >= 0 && aggArgBase >= 0)
                        {
                            int argReg = aggArgBase + (argDataCol - nNonWin);
                            int skipNullL = b.MakeLabel();
                            b.AddOp2(Opcode.IsNull, argReg, skipNullL);
                            b.AddOp3(Opcode.Add, rangeRunReg, argReg, rangeRunReg);
                            b.ResolveLabel(skipNullL);
                        }

                        int peerExtraReg = ctx.AllocTemp();
                        EmitRangeForwardPeerScan(
                            wSorterCur, wAbsRowIdxReg, wPartEndReg, wTotalRowsReg,
                            orderBySorterKeyIdx, fn, argDataCol,
                            peerExtraReg, ctx, b);

                        b.AddOp3(Opcode.Add, rangeRunReg, peerExtraReg, resultReg);
                    }
                }
            }

            foreach (var (aggExpr, aggFn, argDataCol) in aggWinFuncs)
            {
                if (IsDefaultFrame(aggExpr.Over)) continue;
                if (rangeRunningRegs.ContainsKey(aggExpr)) continue;
                var spec = aggExpr.Over!;
                EmitFrameWindowAgg(
                    wSorterCur, wAbsRowIdxReg, wPartStartReg, wTotalRowsReg, wPartEndReg,
                    aggFn, argDataCol,
                    spec.FrameStartOffset, spec.FrameEndOffset,
                    spec.FrameStart, spec.FrameEnd,
                    spec.FrameType, orderBySorterKeyIdx,
                    windowAggRegs[aggExpr],
                    ctx, b);
            }



            var winResultMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var winResultExprMap = new Dictionary<Expr, int>();
            for (int k = 0; k < nNonWin; k++)
            {
                AddHavingResultMapping(winResultMap, winResultExprMap, nonWinCols[k].Expression, wDataBase + k);
            }

            for (int k = 0; k < aggWinArgExprs.Count; k++)
            {
                AddHavingResultMapping(winResultMap, winResultExprMap, aggWinArgExprs[k], wDataBase + nNonWin + k);
            }

            for (int k = 0; k < lagLeadArgExprs.Count; k++)
            {
                AddHavingResultMapping(winResultMap, winResultExprMap, lagLeadArgExprs[k], wDataBase + nNonWin + aggWinArgExprs.Count + k);
            }

            int wResultBase = ctx.AllocTemp(nCols);

            ctx.HavingResultMap = winResultMap.Count > 0 ? winResultMap : null;
            ctx.HavingResultExprMap = winResultExprMap.Count > 0 ? winResultExprMap : null;

            int nonWinIdx = 0;
            for (int i = 0; i < nCols; i++)
            {
                if (HasWindowFunc(resultExprs[i].Expression))
                    ExprCompiler.Compile(resultExprs[i].Expression!, wResultBase + i, ctx);
                else
                {
                    b.AddOp2(Opcode.SCopy, wDataBase + nonWinIdx, wResultBase + i);
                    nonWinIdx++;
                }
            }


            for (int k = 0; k < nCols; k++)
            {
                if (resultExprs[k].Alias != null)
                    winResultMap[resultExprs[k].Alias!] = wResultBase + k;
                AddHavingResultMapping(winResultMap, winResultExprMap, resultExprs[k].Expression, wResultBase + k);
            }
            ctx.HavingResultMap = winResultMap.Count > 0 ? winResultMap : null;
            ctx.HavingResultExprMap = winResultExprMap.Count > 0 ? winResultExprMap : null;

            if (hasOuterOrderBy)
            {
                for (int k = 0; k < nOuterOB; k++)
                    b.AddOp2(Opcode.SCopy, wDataBase + outerOBStoredOffset + k, outerSortBase + k);
                for (int k = 0; k < nCols; k++)
                    b.AddOp2(Opcode.SCopy, wResultBase + k, outerSortBase + nOuterOB + k);
                b.AddOp3(Opcode.SorterInsert, outerSortCur, outerSortBase, nOuterOB + nCols);
            }
            else
            {
                // OFFSET: if offset > 0 decrement and skip this row
                int wSkipRowLabel = -1;
                if (wOffsetReg >= 0)
                {
                    wSkipRowLabel = b.MakeLabel();
                    int wDontSkipLabel = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, wOffsetReg, wDontSkipLabel);  // offset==0 → don't skip
                    b.AddOp2(Opcode.AddImm, wOffsetReg, -1);              // decrement offset
                    b.AddOp2(Opcode.Goto, 0, wSkipRowLabel);              // jump past ResultRow
                    b.ResolveLabel(wDontSkipLabel);
                }
                b.AddOp2(Opcode.ResultRow, wResultBase, nCols);
                // LIMIT: decrement; jump to end when exhausted
                if (wLimitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, wLimitReg, wLimitHitLabel);
                if (wSkipRowLabel >= 0)
                    b.ResolveLabel(wSkipRowLabel);
            }
            ctx.HavingResultMap = null;
            ctx.HavingResultExprMap = null;

            b.AddOp2(Opcode.SorterNext, wSorterCur, wSortLoopTop);
            if (hasWLimit && !hasOuterOrderBy)
                b.ResolveLabel(wLimitHitLabel);
            b.ResolveLabel(wSortEndLabel);

            if (hasOuterOrderBy)
            {
                int outerDrainBase = ctx.AllocTemp(nCols);
                b.AddOp1(Opcode.SorterSort, outerSortCur);
                int outerDrainEnd = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, outerSortCur, outerDrainEnd);
                int outerDrainTop = b.Vdbe.NOp;
                b.AddOp3(Opcode.SorterData, outerSortCur, outerDrainBase, nCols);
                int outerSkipRowLabel = -1;
                if (wOffsetReg >= 0)
                {
                    outerSkipRowLabel = b.MakeLabel();
                    int outerDontSkipLabel = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, wOffsetReg, outerDontSkipLabel);
                    b.AddOp2(Opcode.AddImm, wOffsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, outerSkipRowLabel);
                    b.ResolveLabel(outerDontSkipLabel);
                }
                b.AddOp2(Opcode.ResultRow, outerDrainBase, nCols);
                if (wLimitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, wLimitReg, wLimitHitLabel);
                if (outerSkipRowLabel >= 0)
                    b.ResolveLabel(outerSkipRowLabel);
                b.AddOp2(Opcode.SorterNext, outerSortCur, outerDrainTop);
                b.ResolveLabel(outerDrainEnd);
                if (hasWLimit)
                    b.ResolveLabel(wLimitHitLabel);
            }

            b.AddOp0(Opcode.Halt);
            b.SetNumCols(nCols);
            for (int i = 0; i < nCols; i++)
            {
                string colName = resultExprs[i].Alias
                    ?? ExprToName(resultExprs[i].Expression)
                    ?? $"col{i}";
                b.SetColName(i, 0, colName);
            }
            return;
        }

        if (!isAgg)
        {

            int nOrderBy = sel.OrderBy?.Count ?? 0;
            bool hasOrderBy = nOrderBy > 0;

            int limitReg = -1;
            int offsetReg = -1;
            if (sel.Limit != null)
            {
                limitReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Limit, limitReg, ctx);
            }
            if (sel.Offset != null)
            {
                offsetReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Offset, offsetReg, ctx);
            }

            int limitZeroLabel = -1;
            if (limitReg >= 0)
            {
                limitZeroLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, limitReg, limitZeroLabel);
            }

            if (cursorMap.Count == 0)
            {
                int skipNoFrom = 0;
                bool hasSkipNoFrom = false;
                if (sel.Where != null)
                {
                    int whereReg = ctx.AllocTemp();
                    ExprCompiler.Compile(sel.Where, whereReg, ctx);
                    skipNoFrom = b.MakeLabel();
                    hasSkipNoFrom = true;
                    b.AddOp2(Opcode.IfNot, whereReg, skipNoFrom);
                }

                if (offsetReg >= 0)
                {
                    int dontSkip = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkip);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    if (!hasSkipNoFrom)
                    {
                        skipNoFrom = b.MakeLabel();
                        hasSkipNoFrom = true;
                    }
                    b.AddOp2(Opcode.Goto, 0, skipNoFrom);
                    b.ResolveLabel(dontSkip);
                }

                int noFromResultBase = ctx.AllocTemp(Math.Max(nCols, 1));
                for (int i = 0; i < nCols; i++)
                    ExprCompiler.Compile(resultExprs[i].Expression!, noFromResultBase + i, ctx);
                b.AddOp2(Opcode.ResultRow, noFromResultBase, nCols);
                if (limitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limitZeroLabel);
                if (hasSkipNoFrom)
                    b.ResolveLabel(skipNoFrom);
                if (limitReg >= 0)
                    b.ResolveLabel(limitZeroLabel);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(nCols);
                for (int i = 0; i < nCols; i++)
                {
                    string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                    b.SetColName(i, 0, cn);
                }
                return;
            }

            if (cursorMap.Count == 1 && ctx.Tables.Count == 1 &&
                TryCompileIndexedOrRowidUnion(sel, resultExprs, schema, ctx, b, ref cursorCount, limitReg, offsetReg, limitZeroLabel))
            {
                return;
            }

            IndexInfo? matchingCompositeIndex = null;
            bool canSkipSorter = false;
            bool reverseIndexScan = false;
            List<WhereTerm>? singleTableTerms = null;
            QueryPlan? singleTablePlan = null;
            bool plannedIndexProvidesOrder = false;
            if (hasOrderBy && cursorMap.Count == 1 && ctx.Tables.Count >= 1 &&
                (sel.GroupBy == null || sel.GroupBy.Count == 0))
            {
                var (tAlias, tInfo, tCursor) = ctx.Tables[0];

                List<string> orderByColumns = new();
                List<bool> orderByDesc = new();
                bool allColumnsSimple = true;

                foreach (var obItem in sel.OrderBy!)
                {
                    if (obItem.Expr.Kind == ExprKind.Column && obItem.Expr.Name != null)
                    {
                        orderByColumns.Add(obItem.Expr.Name);
                        orderByDesc.Add(obItem.Desc);
                    }
                    else
                    {
                        allColumnsSimple = false;
                        break;
                    }
                }


                if (allColumnsSimple && orderByColumns.Count == 1 &&
                    IsForwardRowidOrderColumn(orderByColumns[0], tInfo) &&
                    !orderByDesc[0] &&
                    !sel.Distinct &&
                    !hasWindowFuncs)
                {
                    canSkipSorter = true;
                }

                if (allColumnsSimple && orderByColumns.Count > 0 && !canSkipSorter)
                {
                    var tableIndexes = schema.IndexesForTable(tInfo.Name);
                    foreach (var idx in tableIndexes)
                    {
                        if (idx.Columns.Count >= orderByColumns.Count &&
                            idx.Descending.Count >= orderByColumns.Count)
                        {
                            bool matches = true;
                            for (int i = 0; i < orderByColumns.Count; i++)
                            {
                                if (idx.Columns[i] != orderByColumns[i] ||
                                    idx.Descending[i] != orderByDesc[i])
                                {
                                    matches = false;
                                    break;
                                }
                            }

                            if (matches)
                            {
                                matchingCompositeIndex = idx;
                                break;
                            }
                        }
                    }

                    // If no exact match, try reverse direction (ORDER BY col DESC vs ASC index, etc.)
                    if (allColumnsSimple && orderByColumns.Count > 0 && !canSkipSorter && matchingCompositeIndex == null)
                    {
                        var tableIndexesR = schema.IndexesForTable(tInfo.Name);
                        foreach (var idx in tableIndexesR)
                        {
                            if (idx.Columns.Count >= orderByColumns.Count &&
                                idx.Descending.Count >= orderByColumns.Count)
                            {
                                bool reverseMatches = true;
                                for (int i = 0; i < orderByColumns.Count; i++)
                                {
                                    if (idx.Columns[i] != orderByColumns[i] ||
                                        idx.Descending[i] == orderByDesc[i])
                                    {
                                        reverseMatches = false;
                                        break;
                                    }
                                }

                                if (reverseMatches)
                                {
                                    matchingCompositeIndex = idx;
                                    reverseIndexScan = true;
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            if (hasOrderBy &&
                !canSkipSorter &&
                cursorMap.Count > 1 &&
                ctx.Tables.Count >= 1 &&
                (sel.GroupBy == null || sel.GroupBy.Count == 0) &&
                !sel.Distinct &&
                !hasWindowFuncs &&
                sel.OrderBy is { Count: 1 } &&
                !sel.OrderBy[0].Desc &&
                sel.OrderBy[0].Expr.Kind == ExprKind.Column &&
                sel.OrderBy[0].Expr.Name != null)
            {
                var outerOrderExpr = sel.OrderBy[0].Expr;
                string outerOrderName = outerOrderExpr.Name!;
                var (outerOrderCursor, _, outerOrderColumn) = ctx.ResolveColumnFull(outerOrderExpr.TableName, outerOrderName);
                bool outerRowidOrder =
                    outerOrderCursor == cursorMap[0].cursor &&
                    outerOrderColumn != null &&
                    IsIntegerPrimaryKey(outerOrderColumn);

                bool joinsEmitAtMostOneRow = outerRowidOrder;
                for (int i = 1; joinsEmitAtMostOneRow && i < cursorMap.Count && i < sel.From.Count; i++)
                {
                    var fi = sel.From[i];
                    if ((fi.Join & JoinType.Full) != 0)
                    {
                        joinsEmitAtMostOneRow = false;
                        break;
                    }

                    TableInfo? innerTi = null;
                    int innerCur = cursorMap[i].cursor;
                    foreach (var (_, t, c) in ctx.Tables)
                    {
                        if (c == innerCur)
                        {
                            innerTi = t;
                            break;
                        }
                    }

                    var joinCond = BuildJoinCondExpr(fi);
                    joinsEmitAtMostOneRow = TryGetRowidJoinProbe(joinCond, innerCur, innerTi, ctx) != null;
                }

                if (joinsEmitAtMostOneRow)
                    canSkipSorter = true;
            }

            if (hasOrderBy && cursorMap.Count == 1 && ctx.Tables.Count >= 1 &&
                (sel.GroupBy == null || sel.GroupBy.Count == 0))
            {
                var (tAlias, tInfo, _) = ctx.Tables[0];
                singleTableTerms = CollectWhereTerms(sel.Where);
                if (singleTableTerms.Count == 0 && sel.Where != null)
                {
                    var orInTerm = TryExtractOrAsInList(sel.Where);
                    if (orInTerm != null) singleTableTerms.Add(orInTerm.Value);
                }

                singleTablePlan = logicalExecutionAccessPath
                    ?? selectPlan.SingleTableAccessPath
                    ?? SelectQueryPlan(singleTableTerms, tAlias, tInfo, schema, caseSensitiveLike);
                if (canSkipSorter &&
                    singleTablePlan.Type != QueryPlan.PlanType.FullScan &&
                    singleTablePlan.Type != QueryPlan.PlanType.RowidEquality &&
                    singleTablePlan.Type != QueryPlan.PlanType.RowidRange)
                {
                    canSkipSorter = false;
                }

                if (singleTablePlan.Type == QueryPlan.PlanType.IndexEquality ||
                    singleTablePlan.Type == QueryPlan.PlanType.IndexRange ||
                    singleTablePlan.Type == QueryPlan.PlanType.IndexIsNull ||
                    singleTablePlan.Type == QueryPlan.PlanType.IndexMultiPoint)
                {
                    var plannedIndex = schema.FindIndex(singleTablePlan.IndexName!);
                    if (plannedIndex != null)
                    {
                        if (singleTablePlan.Type == QueryPlan.PlanType.IndexMultiPoint)
                        {
                            plannedIndexProvidesOrder = TryOrderLiteralInValuesForIndexOrder(
                                plannedIndex,
                                tInfo,
                                sel.OrderBy,
                                singleTablePlan.InValues,
                                sel.WithTies,
                                sel.Distinct,
                                out _);
                        }
                        else
                        {
                            plannedIndexProvidesOrder = TryUseIndexForSingleColumnOrder(
                                plannedIndex,
                                sel.OrderBy,
                                sel.WithTies,
                                sel.Distinct,
                                out _);
                            if (!plannedIndexProvidesOrder)
                            {
                                plannedIndexProvidesOrder = TryUseIndexForEqualityPrefixOrder(
                                    plannedIndex,
                                    singleTablePlan,
                                    sel.OrderBy,
                                    sel.WithTies,
                                    sel.Distinct,
                                    out _);
                            }
                        }
                    }
                }
            }

      
            if (sel.WithTies && hasOrderBy)
            {
                matchingCompositeIndex = null;
                canSkipSorter = false;
                plannedIndexProvidesOrder = false;
            }

            int sorterCursor = -1;
            int sortBase = -1;
            int indexCursorForOrder = -1;
            if (hasOrderBy && !canSkipSorter && !plannedIndexProvidesOrder)
            {
                if (matchingCompositeIndex == null)
                {
                    sorterCursor = cursorCount++;
                    b.AllocCursor(sorterCursor + 1);
                    sortBase = ctx.AllocTemp(nOrderBy + nCols);

                    var descFlags = new int[nOrderBy];
                    for (int k = 0; k < nOrderBy; k++)
                        descFlags[k] = sel.OrderBy![k].Desc ? 1 : 0;
                    var collFlags = new string?[nOrderBy];
                    for (int k = 0; k < nOrderBy; k++)
                        collFlags[k] = ExprCompiler.GetOrderByCollation(sel.OrderBy![k].Expr, ctx);

                    if (sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 and <= int.MaxValue } && sel.Offset == null && !sel.WithTies)
                    {
                        var sortMeta = new SortMetadata
                        {
                            SorterCursor = sorterCursor,
                            UseExternalSort = true,
                            Limit = (int)sel.Limit.IntVal,
                            SortColumnCount = nOrderBy,
                            SortDescending = descFlags.Length > 0 && descFlags[0] == 1
                        };
                        b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
                        b.Vdbe.SortMetadata[sorterCursor] = sortMeta;
                    }

                    b.AddOp4(Opcode.SorterOpen, sorterCursor, nOrderBy, 0,
                             new P4Union { Ai = descFlags, P = collFlags }, P4Type.IntArray);
                }
                else
                {
                    indexCursorForOrder = cursorCount++;
                    b.AllocCursor(indexCursorForOrder + 1);
                }
            }

            if (cursorMap.Count == 1 && ctx.Tables.Count >= 1)
            {
                var (tAlias, tInfo, tCursor) = ctx.Tables[0];

                bool distinctCanSatisfyOrder = !hasOrderBy || DistinctOrderByMatchesProjection(sel.OrderBy, resultExprs);
                if (sel.Distinct && !isAgg && !hasWindowFuncs && distinctCanSatisfyOrder &&
                    sel.Where == null && (sel.GroupBy == null || sel.GroupBy.Count == 0) &&
                    sel.Having == null && sel.Offset == null)
                {
                    var distinctColNames = new List<string>(nCols);
                    bool allSimpleColRefs = true;
                    foreach (var rc in resultExprs)
                    {
                        if (rc.Expression?.Kind != ExprKind.Column || rc.Expression.Name == null)
                        { allSimpleColRefs = false; break; }
                        distinctColNames.Add(rc.Expression.Name);
                    }

                    if (allSimpleColRefs && distinctColNames.Count > 0)
                    {
                        IndexInfo? distinctIdx = null;
                        foreach (var idx in schema.IndexesForTable(tInfo.Name))
                        {
                            if (idx.Columns.Count < distinctColNames.Count) continue;
                            bool colsMatch = true;
                            for (int k = 0; k < distinctColNames.Count; k++)
                            {
                                if (!string.Equals(idx.Columns[k], distinctColNames[k], StringComparison.OrdinalIgnoreCase))
                                { colsMatch = false; break; }
                                if (hasOrderBy && idx.Descending.Count > k && idx.Descending[k])
                                { colsMatch = false; break; }
                            }
                            if (colsMatch) { distinctIdx = idx; break; }
                        }

                        if (distinctIdx != null)
                        {
                            int distIdxCsr = cursorCount++;
                            b.AllocCursor(distIdxCsr + 1);
                            b.AddOp4Str(Opcode.OpenIndex, distIdxCsr, 0, 0, distinctIdx.Name);

                            int distExitLabel = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, distIdxCsr, distExitLabel);

                            int distLoopTop = b.Vdbe.NOp;
                            int distKeyReg = ctx.AllocTemp(nCols);
                            for (int i = 0; i < nCols; i++)
                                b.AddOp3(Opcode.Column, distIdxCsr, i, distKeyReg + i);
                            b.AddOp2(Opcode.ResultRow, distKeyReg, nCols);
                            if (limitReg >= 0)
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, distExitLabel);
                            b.AddOp4Int(Opcode.SeekGT, distIdxCsr, distExitLabel, distKeyReg, nCols);
                            b.AddOp2(Opcode.Goto, 0, distLoopTop);

                            b.ResolveLabel(distExitLabel);
                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cn);
                            }
                            return;
                        }
                    }
                }

                if (hasOrderBy &&
                    matchingCompositeIndex != null &&
                    sel.Where == null &&
                    !sel.Distinct &&
                    !hasWindowFuncs)
                {
                    int orderedIdxCsr = indexCursorForOrder >= 0 ? indexCursorForOrder : cursorCount++;
                    b.AllocCursor(orderedIdxCsr + 1);
                    b.AddOp4Str(Opcode.OpenIndex, orderedIdxCsr, 0, 0, matchingCompositeIndex.Name);

                    int orderedExitLabel = b.MakeLabel();
                    b.AddOp2(reverseIndexScan ? Opcode.Last : Opcode.Rewind, orderedIdxCsr, orderedExitLabel);

                    int orderedLoopTop = b.Vdbe.NOp;
                    int orderedResultBase = ctx.AllocTemp(Math.Max(nCols, 1));
                    int orderedRowidReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.IdxRowid, orderedIdxCsr, orderedRowidReg);

                    int orderedSkipLabel = -1;
                    if (offsetReg >= 0)
                    {
                        int dontSkipOrdered = b.MakeLabel();
                        orderedSkipLabel = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, offsetReg, dontSkipOrdered);
                        b.AddOp2(Opcode.AddImm, offsetReg, -1);
                        b.AddOp2(Opcode.Goto, 0, orderedSkipLabel);
                        b.ResolveLabel(dontSkipOrdered);
                    }

                    if (!TryEmitCoveredIndexResult(
                        matchingCompositeIndex,
                        tInfo,
                        resultExprs,
                        orderedIdxCsr,
                        orderedRowidReg,
                        orderedResultBase,
                        ctx,
                        b))
                    {
                        int orderedTableSkip = b.MakeLabel();
                        b.AddOp3(Opcode.NotExists, tCursor, orderedTableSkip, orderedRowidReg);
                        for (int i = 0; i < nCols; i++)
                            ExprCompiler.Compile(resultExprs[i].Expression!, orderedResultBase + i, ctx);
                        b.AddOp2(Opcode.ResultRow, orderedResultBase, nCols);
                        if (limitReg >= 0)
                        {
                            int limitHitOrdered = b.MakeLabel();
                            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitOrdered);
                            if (orderedSkipLabel >= 0)
                                b.ResolveLabel(orderedSkipLabel);
                            b.ResolveLabel(orderedTableSkip);
                            b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, orderedIdxCsr, orderedLoopTop);
                            b.ResolveLabel(orderedExitLabel);
                            b.ResolveLabel(limitHitOrdered);
                        }
                        else
                        {
                            if (orderedSkipLabel >= 0)
                                b.ResolveLabel(orderedSkipLabel);
                            b.ResolveLabel(orderedTableSkip);
                            b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, orderedIdxCsr, orderedLoopTop);
                            b.ResolveLabel(orderedExitLabel);
                        }
                    }
                    else
                    {
                        b.AddOp2(Opcode.ResultRow, orderedResultBase, nCols);

                        if (limitReg >= 0)
                        {
                            int limitHitOrdered = b.MakeLabel();
                            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitOrdered);
                            if (orderedSkipLabel >= 0)
                                b.ResolveLabel(orderedSkipLabel);
                            b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, orderedIdxCsr, orderedLoopTop);
                            b.ResolveLabel(orderedExitLabel);
                            b.ResolveLabel(limitHitOrdered);
                        }
                        else
                        {
                            if (orderedSkipLabel >= 0)
                                b.ResolveLabel(orderedSkipLabel);
                            b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, orderedIdxCsr, orderedLoopTop);
                            b.ResolveLabel(orderedExitLabel);
                        }
                    }

                    if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(nCols);
                    for (int i = 0; i < nCols; i++)
                    {
                        string cn4 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                        b.SetColName(i, 0, cn4);
                    }
                    return;
                }

                var terms = singleTableTerms ?? CollectWhereTerms(sel.Where);
                if (!ReferenceEquals(terms, singleTableTerms) && terms.Count == 0 && sel.Where != null)
                {
                    var orInTerm = TryExtractOrAsInList(sel.Where);
                    if (orInTerm != null) terms.Add(orInTerm.Value);
                }
                var qplan = singleTablePlan
                    ?? logicalExecutionAccessPath
                    ?? selectPlan.SingleTableAccessPath
                    ?? SelectQueryPlan(terms, tAlias, tInfo, schema, caseSensitiveLike);
                MarkUntrackedResidualIfNeeded(sel.Where, qplan);

                if (qplan.Type == QueryPlan.PlanType.RowidEquality)
                {

                    int rowidReg3 = ctx.AllocTemp();
                    ExprCompiler.Compile(qplan.EqualityTerm!.Value.ValueExpr, rowidReg3, ctx);
                    int exitLbl2 = b.MakeLabel();
                    b.AddOp3(Opcode.NotExists, tCursor, exitLbl2, rowidReg3);

                    int skipLbl2 = -1;
                    if (qplan.RemainingTerms.Count > 0 && sel.Where != null)
                    {
                        int condReg3 = ctx.AllocTemp();
                        ExprCompiler.Compile(sel.Where, condReg3, ctx);
                        skipLbl2 = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, condReg3, skipLbl2);
                    }
                    if (offsetReg >= 0)
                    {
                        int dontSkipL = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                        b.AddOp2(Opcode.AddImm, offsetReg, -1);
                        if (skipLbl2 < 0) skipLbl2 = b.MakeLabel();
                        b.AddOp2(Opcode.Goto, 0, skipLbl2);
                        b.ResolveLabel(dontSkipL);
                    }
                    int baseReg3 = ctx.AllocTemp(Math.Max(nCols, 1));
                    for (int i = 0; i < nCols; i++)
                        ExprCompiler.Compile(resultExprs[i].Expression!, baseReg3 + i, ctx);
                    b.AddOp2(Opcode.ResultRow, baseReg3, nCols);
                    if (skipLbl2 != -1) b.ResolveLabel(skipLbl2);
                    b.ResolveLabel(exitLbl2);
                    if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(nCols);
                    for (int i = 0; i < nCols; i++)
                    {
                        string cn3 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                        b.SetColName(i, 0, cn3);
                    }
                    return;
                }
                else if (qplan.Type == QueryPlan.PlanType.RowidRange)
                {
                    int rowidRangeExit = b.MakeLabel();
                    int lowerReg3 = -1;
                    if (qplan.LowerBound != null)
                    {
                        lowerReg3 = ctx.AllocTemp();
                        ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, lowerReg3, ctx);
                        b.AddOp4Int(qplan.LowerOp == ">" ? Opcode.SeekGT : Opcode.SeekGE, tCursor, rowidRangeExit, lowerReg3, 1);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Rewind, tCursor, rowidRangeExit);
                    }

                    int upperReg3 = -1;
                    if (qplan.UpperBound != null)
                    {
                        upperReg3 = ctx.AllocTemp();
                        ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, upperReg3, ctx);
                    }

                    int rowidRangeTop = b.Vdbe.NOp;
                    int currentRowidReg3 = ctx.AllocTemp();
                    b.AddOp2(Opcode.Rowid, tCursor, currentRowidReg3);
                    if (upperReg3 >= 0)
                    {
                        var stopOp = qplan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                        b.AddOp3(stopOp, currentRowidReg3, rowidRangeExit, upperReg3);
                    }

                    int skipLbl3 = -1;
                    Dictionary<(int Cursor, int Column), int>? rowidRangeColumnRegs = null;
                    if (qplan.RemainingTerms.Count > 0 && sel.Where != null)
                    {
                        skipLbl3 = b.MakeLabel();
                        rowidRangeColumnRegs = new Dictionary<(int Cursor, int Column), int>(4);
                        SeedRowidColumnCache(rowidRangeColumnRegs, tInfo, tCursor, currentRowidReg3);
                        if (!ExprCompiler.TryEmitJumpIfFalse(sel.Where, skipLbl3, ctx, rowidRangeColumnRegs))
                        {
                            int condReg3 = ctx.AllocTemp();
                            ExprCompiler.CompileWithColumnCache(sel.Where, condReg3, ctx, rowidRangeColumnRegs);
                            b.AddOp2(Opcode.IfNot, condReg3, skipLbl3);
                        }
                    }

                    if (offsetReg >= 0)
                    {
                        int dontSkipL = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                        b.AddOp2(Opcode.AddImm, offsetReg, -1);
                        if (skipLbl3 < 0) skipLbl3 = b.MakeLabel();
                        b.AddOp2(Opcode.Goto, 0, skipLbl3);
                        b.ResolveLabel(dontSkipL);
                    }

                    int baseReg3 = ctx.AllocTemp(Math.Max(nCols, 1));
                    rowidRangeColumnRegs ??= new Dictionary<(int Cursor, int Column), int>(Math.Max(4, nCols));
                    SeedRowidColumnCache(rowidRangeColumnRegs, tInfo, tCursor, currentRowidReg3);
                    for (int i = 0; i < nCols; i++)
                    {
                        if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, baseReg3 + i, ctx, rowidRangeColumnRegs))
                            ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, baseReg3 + i, ctx, rowidRangeColumnRegs);
                    }
                    b.AddOp2(Opcode.ResultRow, baseReg3, nCols);

                    int limitHitRowidRange = -1;
                    if (limitReg >= 0)
                    {
                        limitHitRowidRange = b.MakeLabel();
                        b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitRowidRange);
                    }

                    if (skipLbl3 != -1) b.ResolveLabel(skipLbl3);
                    b.AddOp2(Opcode.Next, tCursor, rowidRangeTop);
                    b.ResolveLabel(rowidRangeExit);
                    if (limitHitRowidRange >= 0) b.ResolveLabel(limitHitRowidRange);
                    if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(nCols);
                    for (int i = 0; i < nCols; i++)
                    {
                        string cn3 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                        b.SetColName(i, 0, cn3);
                    }
                    return;
                }
                else if (qplan.Type == QueryPlan.PlanType.IndexEquality ||
                         qplan.Type == QueryPlan.PlanType.IndexRange ||
                         qplan.Type == QueryPlan.PlanType.IndexIsNull)
                {

                    var idxInfo3 = schema.FindIndex(qplan.IndexName!);
                    if (idxInfo3 != null)
                    {
                        var coveringReplacement = FindCoveringReplacementIndex(
                            schema,
                            tInfo,
                            qplan,
                            resultExprs,
                            sel.Where,
                            sel.OrderBy,
                            sel.WithTies,
                            sel.Distinct,
                            ctx);
                        if (coveringReplacement != null)
                        {
                            idxInfo3 = coveringReplacement;
                            qplan.IndexName = coveringReplacement.Name;
                        }

                        bool reverseRangeScan = false;
                        bool canUseIndexOrder = hasOrderBy;
                        if (canUseIndexOrder)
                        {
                            canUseIndexOrder = TryUseIndexForSingleColumnOrder(
                                idxInfo3,
                                sel.OrderBy,
                                sel.WithTies,
                                sel.Distinct,
                                out reverseRangeScan);
                            if (!canUseIndexOrder)
                            {
                                canUseIndexOrder = TryUseIndexForEqualityPrefixOrder(
                                    idxInfo3,
                                    qplan,
                                    sel.OrderBy,
                                    sel.WithTies,
                                    sel.Distinct,
                                    out reverseRangeScan);
                            }
                        }

                        int idxCsr3 = cursorCount++;
                        b.AllocCursor(idxCsr3 + 1);
                        b.AddOp4Str(Opcode.OpenIndex, idxCsr3, 0, 0, qplan.IndexName!);

                        int prefixKeyCols = qplan.IndexPrefixTerms?.Count ?? 0;
                        int nIdxKeyCols = qplan.Type == QueryPlan.PlanType.IndexEquality && prefixKeyCols > 0
                            ? prefixKeyCols
                            : prefixKeyCols + 1;
                        int keyReg3 = ctx.AllocTemp(nIdxKeyCols);
                        int idxExitL = b.MakeLabel();

                        void CompileIndexPrefix(int destReg)
                        {
                            if (qplan.IndexPrefixTerms == null) return;
                            for (int pk = 0; pk < qplan.IndexPrefixTerms.Count; pk++)
                                ExprCompiler.Compile(qplan.IndexPrefixTerms[pk].ValueExpr, destReg + pk, ctx);
                        }

                        if (qplan.Type == QueryPlan.PlanType.IndexEquality)
                        {
                            if (prefixKeyCols > 0)
                                CompileIndexPrefix(keyReg3);
                            else
                                ExprCompiler.Compile(qplan.EqualityTerm!.Value.ValueExpr, keyReg3, ctx);
                            b.AddOp4Int(reverseRangeScan ? Opcode.SeekLE : Opcode.SeekGE, idxCsr3, idxExitL, keyReg3, nIdxKeyCols);
                        }
                        else if (qplan.Type == QueryPlan.PlanType.IndexIsNull)
                        {
                            b.AddOp2(Opcode.Null, 0, keyReg3);
                            b.AddOp2(Opcode.Rewind, idxCsr3, idxExitL);
                        }
                        else
                        {

                            if (canUseIndexOrder && reverseRangeScan)
                            {
                                if (qplan.UpperBound != null)
                                {
                                    CompileIndexPrefix(keyReg3);
                                    if (prefixKeyCols == 0)
                                        ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, keyReg3, ctx);
                                    else
                                        ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, keyReg3 + prefixKeyCols, ctx);
                                    var seekOp = qplan.UpperOp == "<=" ? Opcode.SeekLE : Opcode.SeekLT;
                                    b.AddOp4Int(seekOp, idxCsr3, idxExitL, keyReg3, nIdxKeyCols);
                                }
                                else
                                {
                                    b.AddOp2(Opcode.Last, idxCsr3, idxExitL);
                                }
                            }
                            else if (qplan.LowerBound != null)
                            {
                                CompileIndexPrefix(keyReg3);
                                if (prefixKeyCols == 0)
                                    ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, keyReg3, ctx);
                                else
                                    ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, keyReg3 + prefixKeyCols, ctx);
                                var seekOp = qplan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                                b.AddOp4Int(seekOp, idxCsr3, idxExitL, keyReg3, nIdxKeyCols);
                            }
                            else if (prefixKeyCols > 0)
                            {
                                CompileIndexPrefix(keyReg3);
                                b.AddOp4Int(Opcode.SeekGE, idxCsr3, idxExitL, keyReg3, prefixKeyCols);
                            }
                            else
                            {

                                b.AddOp2(Opcode.Rewind, idxCsr3, idxExitL);
                            }
                        }

                        var residualWhere = RemovePlannedAccessTerms(sel.Where, qplan);
                        Dictionary<string, int>? coveredPredicateStringLiteralRegs = null;
                        bool canUseCoveredPredicateStringFastPath = false;
                        if (qplan.RemainingTerms.Count > 0 &&
                            (!hasOrderBy || canUseIndexOrder) &&
                            CanUseCoveredIndexResult(idxInfo3, tInfo, resultExprs, ctx) &&
                            CanEvaluatePredicateFromCoveredIndex(idxInfo3, tInfo, residualWhere, ctx))
                        {
                            canUseCoveredPredicateStringFastPath = CanEmitCoveredIndexStringJumpIfFalse(
                                residualWhere!,
                                idxInfo3,
                                tInfo,
                                tCursor,
                                ctx);
                            if (!canUseCoveredPredicateStringFastPath)
                                coveredPredicateStringLiteralRegs = HoistStringLiteralRegs(residualWhere, ctx, b);
                        }

                        int idxLoopTop = b.Vdbe.NOp;

                        int ubKeyReg = -1;
                        if (qplan.Type == QueryPlan.PlanType.IndexEquality ||
                            qplan.Type == QueryPlan.PlanType.IndexIsNull)
                        {

                            b.AddOp4Int(reverseRangeScan ? Opcode.IdxLT : Opcode.IdxGT, idxCsr3, idxExitL, keyReg3, nIdxKeyCols);
                        }
                        else if (qplan.UpperBound != null)
                        {
                            ubKeyReg = ctx.AllocTemp(nIdxKeyCols);
                            CompileIndexPrefix(ubKeyReg);
                            ExprCompiler.Compile(qplan.UpperBound.Value.ValueExpr, ubKeyReg + prefixKeyCols, ctx);
                            var stopOp = qplan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                            b.AddOp4Int(stopOp, idxCsr3, idxExitL, ubKeyReg, nIdxKeyCols);
                        }
                        else if (prefixKeyCols > 0)
                        {
                            int prefixStopKeyReg = ctx.AllocTemp(prefixKeyCols);
                            CompileIndexPrefix(prefixStopKeyReg);
                            b.AddOp4Int(Opcode.IdxGT, idxCsr3, idxExitL, prefixStopKeyReg, prefixKeyCols);
                        }

                        int reverseLowerKeyReg = -1;
                        if (canUseIndexOrder && reverseRangeScan && qplan.Type == QueryPlan.PlanType.IndexRange && qplan.LowerBound != null)
                        {
                            reverseLowerKeyReg = ctx.AllocTemp(nIdxKeyCols);
                            CompileIndexPrefix(reverseLowerKeyReg);
                            if (prefixKeyCols == 0)
                                ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, reverseLowerKeyReg, ctx);
                            else
                                ExprCompiler.Compile(qplan.LowerBound.Value.ValueExpr, reverseLowerKeyReg + prefixKeyCols, ctx);
                            var stopOp = qplan.LowerOp == ">=" ? Opcode.IdxLT : Opcode.IdxLE;
                            b.AddOp4Int(stopOp, idxCsr3, idxExitL, reverseLowerKeyReg, nIdxKeyCols);
                        }

                        int idxRowidReg = -1;
                        int EnsureIdxRowidReg()
                        {
                            if (idxRowidReg < 0)
                            {
                                idxRowidReg = ctx.AllocTemp();
                                b.AddOp2(Opcode.IdxRowid, idxCsr3, idxRowidReg);
                            }
                            return idxRowidReg;
                        }

                        if (qplan.RemainingTerms.Count == 0 &&
                            (!hasOrderBy || canUseIndexOrder) &&
                            CanUseCoveredIndexResult(idxInfo3, tInfo, resultExprs, ctx))
                        {
                            int coveredSkipLabel = -1;
                            if (offsetReg >= 0)
                            {
                                int dontSkipCovered = b.MakeLabel();
                                coveredSkipLabel = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipCovered);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                b.AddOp2(Opcode.Goto, 0, coveredSkipLabel);
                                b.ResolveLabel(dontSkipCovered);
                            }

                            int baseRegCovered = ctx.AllocTemp(Math.Max(nCols, 1));
                            TryEmitCoveredIndexResult(
                                idxInfo3,
                                tInfo,
                                resultExprs,
                                idxCsr3,
                                EnsureIdxRowidReg(),
                                baseRegCovered,
                                ctx,
                                b);
                            b.AddOp2(Opcode.ResultRow, baseRegCovered, nCols);

                            if (limitReg >= 0)
                            {
                                int limitHitCovered = b.MakeLabel();
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitCovered);
                                if (coveredSkipLabel != -1) b.ResolveLabel(coveredSkipLabel);
                                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                                b.ResolveLabel(limitHitCovered);
                            }
                            else
                            {
                                if (coveredSkipLabel != -1) b.ResolveLabel(coveredSkipLabel);
                                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                            }

                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cn4 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cn4);
                            }
                            return;
                        }

                        if (qplan.RemainingTerms.Count > 0 &&
                            (!hasOrderBy || canUseIndexOrder) &&
                            CanUseCoveredIndexResult(idxInfo3, tInfo, resultExprs, ctx) &&
                            CanEvaluatePredicateFromCoveredIndex(idxInfo3, tInfo, residualWhere, ctx))
                        {
                            var prefixColumnRegs = BuildIndexPrefixColumnCache(
                                idxInfo3,
                                tInfo,
                                tCursor,
                                qplan,
                                keyReg3);
                            var coveredPredicateColumnRegs = prefixColumnRegs != null
                                ? new Dictionary<(int Cursor, int Column), int>(prefixColumnRegs)
                                : new Dictionary<(int Cursor, int Column), int>(2);

                            int coveredPredicateSkip = b.MakeLabel();
                            if (!canUseCoveredPredicateStringFastPath ||
                                !TryEmitCoveredIndexStringJumpIfFalse(
                                    residualWhere!,
                                    coveredPredicateSkip,
                                    idxInfo3,
                                    tInfo,
                                    tCursor,
                                    idxCsr3,
                                    ctx))
                            {
                                var requiredCoveredPredicateColumns = CollectReferencedTableColumnsForCache(
                                    tInfo,
                                    tCursor,
                                    ctx,
                                    new Expr?[] { residualWhere });
                                coveredPredicateColumnRegs = EmitCoveredIndexColumnCache(
                                    idxInfo3,
                                    tInfo,
                                    tCursor,
                                    idxCsr3,
                                    CoveredCacheNeedsRowid(tInfo, requiredCoveredPredicateColumns) ? EnsureIdxRowidReg() : -1,
                                    ctx,
                                    b,
                                    requiredCoveredPredicateColumns,
                                    prefixColumnRegs);

                                if (!TryEmitJumpIfFalseWithHoistedStringLiterals(
                                        residualWhere!,
                                        coveredPredicateSkip,
                                        ctx,
                                        coveredPredicateColumnRegs,
                                        coveredPredicateStringLiteralRegs) &&
                                    !ExprCompiler.TryEmitJumpIfFalse(residualWhere!, coveredPredicateSkip, ctx, coveredPredicateColumnRegs))
                                    throw new InvalidOperationException("Covered index predicate could not be compiled.");
                            }

                            if (offsetReg >= 0)
                            {
                                int dontSkipCoveredPredicate = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipCoveredPredicate);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                b.AddOp2(Opcode.Goto, 0, coveredPredicateSkip);
                                b.ResolveLabel(dontSkipCoveredPredicate);
                            }

                            int coveredPredicateBase = ctx.AllocTemp(Math.Max(nCols, 1));
                            var requiredCoveredProjectionColumns = CollectReferencedTableColumnsForCache(
                                tInfo,
                                tCursor,
                                ctx,
                                resultExprs,
                                orderBy: null);
                            var coveredProjectionColumnRegs = EmitCoveredIndexColumnCache(
                                idxInfo3,
                                tInfo,
                                tCursor,
                                idxCsr3,
                                CoveredCacheNeedsRowid(tInfo, requiredCoveredProjectionColumns) ? EnsureIdxRowidReg() : -1,
                                ctx,
                                b,
                                requiredCoveredProjectionColumns,
                                coveredPredicateColumnRegs);
                            for (int i = 0; i < nCols; i++)
                            {
                                if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, coveredPredicateBase + i, ctx, coveredProjectionColumnRegs))
                                    ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, coveredPredicateBase + i, ctx, coveredProjectionColumnRegs);
                            }
                            b.AddOp2(Opcode.ResultRow, coveredPredicateBase, nCols);

                            if (limitReg >= 0)
                            {
                                int limitHitCoveredPredicate = b.MakeLabel();
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitCoveredPredicate);
                                b.ResolveLabel(coveredPredicateSkip);
                                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                                b.ResolveLabel(limitHitCoveredPredicate);
                            }
                            else
                            {
                                b.ResolveLabel(coveredPredicateSkip);
                                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                            }

                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cn4 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cn4);
                            }
                            return;
                        }

                        int idxSkipL = b.MakeLabel();
                        b.AddOp3(Opcode.NotExists, tCursor, idxSkipL, EnsureIdxRowidReg());

                        int skipLbl3 = -1;
                        Dictionary<(int Cursor, int Column), int>? predicateColumnRegs3 = null;
                        if (sel.Where != null)
                        {
                            skipLbl3 = b.MakeLabel();
                            predicateColumnRegs3 = new Dictionary<(int Cursor, int Column), int>(4);
                            if (!ExprCompiler.TryEmitJumpIfFalse(sel.Where, skipLbl3, ctx, predicateColumnRegs3))
                            {
                                predicateColumnRegs3 = null;
                                int condReg4 = ctx.AllocTemp();
                                ExprCompiler.Compile(sel.Where, condReg4, ctx);
                                b.AddOp2(Opcode.IfNot, condReg4, skipLbl3);
                            }
                        }

                        if (!hasOrderBy || canUseIndexOrder)
                        {
                            if (offsetReg >= 0)
                            {
                                int dontSkipL2 = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL2);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                if (skipLbl3 < 0) skipLbl3 = b.MakeLabel();
                                b.AddOp2(Opcode.Goto, 0, skipLbl3);
                                b.ResolveLabel(dontSkipL2);
                            }

                            int baseReg4 = ctx.AllocTemp(Math.Max(nCols, 1));
                            var projectionColumnRegs4 = predicateColumnRegs3 ?? new Dictionary<(int Cursor, int Column), int>(Math.Max(4, nCols));
                            for (int i = 0; i < nCols; i++)
                            {
                                if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, baseReg4 + i, ctx, projectionColumnRegs4))
                                    ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, baseReg4 + i, ctx, projectionColumnRegs4);
                            }
                            b.AddOp2(Opcode.ResultRow, baseReg4, nCols);

                            if (limitReg >= 0)
                            {
                                int limitHitLabel2 = b.MakeLabel();
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel2);
                                if (skipLbl3 != -1) b.ResolveLabel(skipLbl3);
                                b.ResolveLabel(idxSkipL);
                                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                                b.ResolveLabel(limitHitLabel2);
                            }
                            else
                            {
                                if (skipLbl3 != -1) b.ResolveLabel(skipLbl3);
                                b.ResolveLabel(idxSkipL);
                                b.AddOp2(reverseRangeScan ? Opcode.Prev : Opcode.Next, idxCsr3, idxLoopTop);
                                b.ResolveLabel(idxExitL);
                            }

                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cn4 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cn4);
                            }
                            return;
                        }
                        else
                        {

                            for (int k = 0; k < nOrderBy; k++)
                                ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                            for (int k = 0; k < nCols; k++)
                                ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                            b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);

                            if (skipLbl3 != -1) b.ResolveLabel(skipLbl3);
                            b.ResolveLabel(idxSkipL);
                            b.AddOp2(Opcode.Next, idxCsr3, idxLoopTop);
                            b.ResolveLabel(idxExitL);

                            b.AddOp1(Opcode.SorterSort, sorterCursor);
                            int drainEndL4 = b.MakeLabel();
                            int drainBase4 = ctx.AllocTemp(Math.Max(nCols, 1));
                            b.AddOp2(Opcode.Rewind, sorterCursor, drainEndL4);
                            int drainLoopTop4 = b.Vdbe.NOp;

                            if (offsetReg >= 0)
                            {
                                int dontSkipD4 = b.MakeLabel();
                                int skipDrainD4 = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipD4);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                b.AddOp2(Opcode.Goto, 0, skipDrainD4);
                                b.ResolveLabel(dontSkipD4);
                                b.AddOp3(Opcode.SorterData, sorterCursor, drainBase4, nCols);
                                b.AddOp2(Opcode.ResultRow, drainBase4, nCols);
                                if (limitReg >= 0)
                                {
                                    int limHitD4 = b.MakeLabel();
                                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHitD4);
                                    b.ResolveLabel(skipDrainD4);
                                    b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop4);
                                    b.ResolveLabel(drainEndL4);
                                    b.ResolveLabel(limHitD4);
                                }
                                else
                                {
                                    b.ResolveLabel(skipDrainD4);
                                    b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop4);
                                    b.ResolveLabel(drainEndL4);
                                }
                            }
                            else
                            {
                                b.AddOp3(Opcode.SorterData, sorterCursor, drainBase4, nCols);
                                b.AddOp2(Opcode.ResultRow, drainBase4, nCols);
                                if (limitReg >= 0)
                                {
                                    int limHitD4 = b.MakeLabel();
                                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limHitD4);
                                    b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop4);
                                    b.ResolveLabel(drainEndL4);
                                    b.ResolveLabel(limHitD4);
                                }
                                else
                                {
                                    b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTop4);
                                    b.ResolveLabel(drainEndL4);
                                }
                            }
                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cn4 = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cn4);
                            }
                            return;
                        }
                    }
                }
                else if (qplan.Type == QueryPlan.PlanType.IndexMultiPoint)
                {
                    var idxInfoMP = schema.FindIndex(qplan.IndexName!);
                    if (idxInfoMP != null && qplan.InValues != null)
                    {
                        int idxCsrMP = cursorCount++;
                        b.AllocCursor(idxCsrMP + 1);
                        b.AddOp4Str(Opcode.OpenIndex, idxCsrMP, 0, 0, qplan.IndexName!);

                        int nKeyColsMP = 1;
                        int keyRegMP = ctx.AllocTemp(nKeyColsMP);
                        int idxRowidRegMP = ctx.AllocTemp();

                        // Shared label to jump to when LIMIT is exhausted mid-loop
                        int earlyExitMP = limitReg >= 0 ? b.MakeLabel() : -1;
                        bool canUseCoveredMP =
                            qplan.RemainingTerms.Count == 0 &&
                            (!hasOrderBy || TryOrderLiteralInValuesForIndexOrder(
                                idxInfoMP,
                                tInfo,
                                sel.OrderBy,
                                qplan.InValues,
                                sel.WithTies,
                                sel.Distinct,
                                out _)) &&
                            CanUseCoveredIndexResult(idxInfoMP, tInfo, resultExprs, ctx);

                        List<Expr>? orderedInValuesMP = null;
                        bool canStreamOrderedMP = hasOrderBy && TryOrderLiteralInValuesForIndexOrder(
                            idxInfoMP,
                            tInfo,
                            sel.OrderBy,
                            qplan.InValues,
                            sel.WithTies,
                            sel.Distinct,
                            out orderedInValuesMP);
                        var inValuesToScanMP = orderedInValuesMP ?? qplan.InValues;

                        foreach (var valExpr in inValuesToScanMP)
                        {
                            int nextValLabel = b.MakeLabel();

                            ExprCompiler.Compile(valExpr, keyRegMP, ctx);
                            b.AddOp4Int(Opcode.SeekGE, idxCsrMP, nextValLabel, keyRegMP, nKeyColsMP);

                            int loopTopMP = b.Vdbe.NOp;
                            b.AddOp4Int(Opcode.IdxGT, idxCsrMP, nextValLabel, keyRegMP, nKeyColsMP);

                            b.AddOp2(Opcode.IdxRowid, idxCsrMP, idxRowidRegMP);

                            if (canUseCoveredMP)
                            {
                                int skipLblCoveredMP = -1;
                                if (offsetReg >= 0)
                                {
                                    int dontSkipCoveredMP = b.MakeLabel();
                                    skipLblCoveredMP = b.MakeLabel();
                                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkipCoveredMP);
                                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                    b.AddOp2(Opcode.Goto, 0, skipLblCoveredMP);
                                    b.ResolveLabel(dontSkipCoveredMP);
                                }

                                int baseRegCoveredMP = ctx.AllocTemp(Math.Max(nCols, 1));
                                TryEmitCoveredIndexResult(
                                    idxInfoMP,
                                    tInfo,
                                    resultExprs,
                                    idxCsrMP,
                                    idxRowidRegMP,
                                    baseRegCoveredMP,
                                    ctx,
                                    b);
                                b.AddOp2(Opcode.ResultRow, baseRegCoveredMP, nCols);

                                if (limitReg >= 0)
                                    b.AddOp2(Opcode.DecrJumpZero, limitReg, earlyExitMP);

                                if (skipLblCoveredMP != -1) b.ResolveLabel(skipLblCoveredMP);
                                b.AddOp2(Opcode.Next, idxCsrMP, loopTopMP);
                                b.ResolveLabel(nextValLabel);
                                continue;
                            }

                            int idxSkipLMP = b.MakeLabel();
                            b.AddOp3(Opcode.NotExists, tCursor, idxSkipLMP, idxRowidRegMP);

                            int skipLblMP = -1;
                            if (sel.Where != null && qplan.RemainingTerms.Count > 0)
                            {
                                int condRegMP = ctx.AllocTemp();
                                ExprCompiler.Compile(sel.Where, condRegMP, ctx);
                                skipLblMP = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, condRegMP, skipLblMP);
                            }

                            if (offsetReg >= 0)
                            {
                                int dontSkipMP = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipMP);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                if (skipLblMP < 0) skipLblMP = b.MakeLabel();
                                b.AddOp2(Opcode.Goto, 0, skipLblMP);
                                b.ResolveLabel(dontSkipMP);
                            }

                            if (!hasOrderBy || canStreamOrderedMP)
                            {
                                int baseRegMP = ctx.AllocTemp(Math.Max(nCols, 1));
                                for (int i = 0; i < nCols; i++)
                                    ExprCompiler.Compile(resultExprs[i].Expression!, baseRegMP + i, ctx);
                                b.AddOp2(Opcode.ResultRow, baseRegMP, nCols);

                                if (limitReg >= 0)
                                    b.AddOp2(Opcode.DecrJumpZero, limitReg, earlyExitMP);
                            }
                            else
                            {
                                for (int k = 0; k < nOrderBy; k++)
                                    ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                                for (int k = 0; k < nCols; k++)
                                    ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                                b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                            }

                            if (skipLblMP != -1) b.ResolveLabel(skipLblMP);
                            b.ResolveLabel(idxSkipLMP);
                            b.AddOp2(Opcode.Next, idxCsrMP, loopTopMP);
                            b.ResolveLabel(nextValLabel);
                        }

                        if (earlyExitMP >= 0) b.ResolveLabel(earlyExitMP);

                        if (!hasOrderBy || canStreamOrderedMP)
                        {
                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cnMP = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cnMP);
                            }
                            return;
                        }
                        else
                        {
                            b.AddOp1(Opcode.SorterSort, sorterCursor);
                            int drainEndMP = b.MakeLabel();
                            int drainBaseMP = ctx.AllocTemp(Math.Max(nCols, 1));
                            b.AddOp2(Opcode.Rewind, sorterCursor, drainEndMP);
                            int drainLoopTopMP = b.Vdbe.NOp;

                            b.AddOp3(Opcode.SorterData, sorterCursor, drainBaseMP, nCols);
                            b.AddOp2(Opcode.ResultRow, drainBaseMP, nCols);
                            if (limitReg >= 0)
                            {
                                int limHitDMP = b.MakeLabel();
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limHitDMP);
                                b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTopMP);
                                b.ResolveLabel(drainEndMP);
                                b.ResolveLabel(limHitDMP);
                            }
                            else
                            {
                                b.AddOp2(Opcode.SorterNext, sorterCursor, drainLoopTopMP);
                                b.ResolveLabel(drainEndMP);
                            }
                            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                            b.AddOp0(Opcode.Halt);
                            b.SetNumCols(nCols);
                            for (int i = 0; i < nCols; i++)
                            {
                                string cnMP = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                                b.SetColName(i, 0, cnMP);
                            }
                            return;
                        }
                    }
                }
                else if (qplan.Type == QueryPlan.PlanType.IndexLikePrefixRange &&
                         qplan.LikePrefixes != null &&
                         !hasOrderBy &&
                         !sel.Distinct)
                {
                    var idxInfoLike = schema.FindIndex(qplan.IndexName!);
                    if (idxInfoLike != null)
                    {
                        int idxCsrLike = cursorCount++;
                        b.AllocCursor(idxCsrLike + 1);
                        b.AddOp4Str(Opcode.OpenIndex, idxCsrLike, 0, 0, qplan.IndexName!);

                        int keyRegLike = ctx.AllocTemp();
                        int upperRegLike = ctx.AllocTemp();
                        int idxRowidRegLike = ctx.AllocTemp();
                        int earlyExitLike = limitReg >= 0 ? b.MakeLabel() : -1;

                        foreach (var likePrefix in qplan.LikePrefixes)
                        {
                            string? upperPrefix = IncrementString(likePrefix);
                            if (upperPrefix == null)
                                continue;

                            int nextPrefixLabel = b.MakeLabel();
                            b.AddOp4Str(Opcode.String8, 0, keyRegLike, 0, likePrefix);
                            b.AddOp4Str(Opcode.String8, 0, upperRegLike, 0, upperPrefix);
                            b.AddOp4Int(Opcode.SeekGE, idxCsrLike, nextPrefixLabel, keyRegLike, 1);

                            int likeLoopTop = b.Vdbe.NOp;
                            b.AddOp4Int(Opcode.IdxGE, idxCsrLike, nextPrefixLabel, upperRegLike, 1);
                            b.AddOp2(Opcode.IdxRowid, idxCsrLike, idxRowidRegLike);

                            int idxSkipLike = b.MakeLabel();
                            b.AddOp3(Opcode.NotExists, tCursor, idxSkipLike, idxRowidRegLike);

                            int skipLike = -1;
                            if (sel.Where != null && qplan.RemainingTerms.Count > 0)
                            {
                                int condRegLike = ctx.AllocTemp();
                                ExprCompiler.Compile(sel.Where, condRegLike, ctx);
                                skipLike = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, condRegLike, skipLike);
                            }

                            if (offsetReg >= 0)
                            {
                                int dontSkipLike = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipLike);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                if (skipLike < 0) skipLike = b.MakeLabel();
                                b.AddOp2(Opcode.Goto, 0, skipLike);
                                b.ResolveLabel(dontSkipLike);
                            }

                            int baseRegLike = ctx.AllocTemp(Math.Max(nCols, 1));
                            for (int i = 0; i < nCols; i++)
                                ExprCompiler.Compile(resultExprs[i].Expression!, baseRegLike + i, ctx);
                            b.AddOp2(Opcode.ResultRow, baseRegLike, nCols);

                            if (limitReg >= 0)
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, earlyExitLike);

                            if (skipLike != -1) b.ResolveLabel(skipLike);
                            b.ResolveLabel(idxSkipLike);
                            b.AddOp2(Opcode.Next, idxCsrLike, likeLoopTop);
                            b.ResolveLabel(nextPrefixLabel);
                        }

                        if (earlyExitLike >= 0) b.ResolveLabel(earlyExitLike);
                        if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                        b.AddOp0(Opcode.Halt);
                        b.SetNumCols(nCols);
                        for (int i = 0; i < nCols; i++)
                        {
                            string cnLike = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                            b.SetColName(i, 0, cnLike);
                        }
                        return;
                    }
                }
            }

            var joinOnConds = new Expr?[cursorMap.Count];
            var matchedRegs = new int[cursorMap.Count];
            var rowidProbeExpr = new Expr?[cursorMap.Count];
            var indexProbe = new IndexJoinProbe?[cursorMap.Count];
            var deferredIndexProbe = new bool[cursorMap.Count];
            var physicalJoinStrategies = selectPlan.JoinStrategies;
            var idxProbeCursor = new int[cursorMap.Count];
            var idxProbeKeyReg = new int[cursorMap.Count];
            var idxProbeKeyCols = new int[cursorMap.Count];
            var deferredIndexProbeLoopTop = new int[cursorMap.Count];
            var innerIndexInfo = new IndexInfo?[cursorMap.Count];
            var innerTableInfo = new TableInfo?[cursorMap.Count];
            var innerIndexCoversJoinBody = new bool[cursorMap.Count];
            for (int i = 0; i < cursorMap.Count; i++) { matchedRegs[i] = -1; idxProbeCursor[i] = -1; idxProbeKeyReg[i] = -1; idxProbeKeyCols[i] = 1; deferredIndexProbeLoopTop[i] = -1; }
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                var fi = sel.From[i];
                joinOnConds[i] = BuildJoinCondExpr(fi);
                if ((fi.Join & (JoinType.Left | JoinType.Full)) != 0)
                    matchedRegs[i] = ctx.AllocTemp();
            }

            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
                if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;
                TableInfo? innerTi = null;
                int innerCur = cursorMap[i].cursor;
                foreach (var (_, t, c) in ctx.Tables) if (c == innerCur) { innerTi = t; break; }
                innerTableInfo[i] = innerTi;

                var plannedJoinKind = i < physicalJoinStrategies.Count
                    ? physicalJoinStrategies[i]
                    : PhysicalPlanKind.NestedLoopJoin;

                if (plannedJoinKind == PhysicalPlanKind.RowidLookupJoin)
                    rowidProbeExpr[i] = TryGetRowidJoinProbe(joinOnConds[i], innerCur, innerTi, ctx);

                if (rowidProbeExpr[i] == null && plannedJoinKind == PhysicalPlanKind.IndexedJoin)
                {
                    indexProbe[i] = TryGetIndexJoinProbe(joinOnConds[i], innerCur, innerTi, ctx, schema);
                    if (indexProbe[i] != null &&
                        IndexProbeRefsPriorIndexProbe(indexProbe[i]!.Value, i, cursorMap, indexProbe, ctx))
                    {
                        deferredIndexProbe[i] = matchedRegs[i] < 0;
                        if (!deferredIndexProbe[i])
                            indexProbe[i] = null;
                    }
                    if (indexProbe[i] != null && innerTi != null)
                    {
                        innerIndexInfo[i] = schema.FindIndex(indexProbe[i]!.Value.IndexName);
                        innerTableInfo[i] = innerTi;
                    }
                }
            }

            var hashJoinKey = new (Expr InnerKey, Expr OuterKey)?[cursorMap.Count];
            var hashJoinHtId = new int[cursorMap.Count];
            var hashJoinMatchTop = new int[cursorMap.Count];
            var hashJoinMatchReg = new int[cursorMap.Count];
            var hashJoinNoMatchLabel = new int[cursorMap.Count];
            int nextHtId = 0;
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (i >= physicalJoinStrategies.Count || physicalJoinStrategies[i] != PhysicalPlanKind.HashJoin) continue;
                if (rowidProbeExpr[i] != null || indexProbe[i] != null) continue;
                if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
                if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;
                var hk = TryGetHashJoinKey(joinOnConds[i], cursorMap[i].cursor, ctx);
                if (hk != null && !ExprRefsPriorIndexProbe(hk.Value.OuterKey, i, cursorMap, indexProbe, ctx))
                {
                    hashJoinKey[i] = hk;
                    hashJoinHtId[i] = nextHtId++;
                }
            }

            int baseReg = hasOrderBy ? -1 : ctx.AllocTemp(Math.Max(nCols, 1));

            int distinctSetReg = -1;
            int distinctKeyReg = -1;
            if (sel.Distinct && !hasOrderBy)
            {
                distinctSetReg = ctx.AllocTemp();
                distinctKeyReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, distinctSetReg);
            }

            Expr? earlyWhere = null;
            Expr? lateWhere = sel.Where;
            if (sel.Where != null && cursorMap.Count > 1)
                SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out earlyWhere, out lateWhere);

            int skipLabel = b.MakeLabel();
            int outerAdvanceLabel = b.MakeLabel();
            QueryPlan? outerIndexPlan = null;
            int outerIndexCursor = -1;
            int outerIndexKeyReg = -1;
            int outerIndexKeyCols = 0;
            int outerIndexRowidReg = -1;
            int outerInValueCursor = -1;
            int outerInValueAdvanceLabel = -1;
            int outerInValueLoopTop = -1;
            IndexInfo? outerIndexInfo = null;
            TableInfo? outerTableInfo = null;
            bool outerIndexCoversJoinBody = false;
            Dictionary<(int Cursor, int Column), int>? outerCoveredColumnRegs = null;
            QueryPlan? outerRowidPlan = null;
            int outerRowidKeyReg = -1;
            int outerRowidUpperReg = -1;
            for (int i = 0; i < ctx.Tables.Count; i++)
            {
                if (ctx.Tables[i].Cursor == cursorMap[0].cursor)
                {
                    outerTableInfo = ctx.Tables[i].Table;
                    break;
                }
            }
            if (cursorMap.Count > 1 &&
                matchedRegs.All(r => r < 0) &&
                TryPlanOuterIndexScan(earlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterIndexScan))
            {
                outerIndexPlan = plannedOuterIndexScan;
                earlyWhere = RemovePlannedAccessTerms(earlyWhere, outerIndexPlan);
                outerIndexInfo = schema.FindIndex(outerIndexPlan.IndexName!);
                for (int i = 0; i < ctx.Tables.Count; i++)
                {
                    if (ctx.Tables[i].Cursor == cursorMap[0].cursor)
                    {
                        outerTableInfo = ctx.Tables[i].Table;
                        break;
                    }
                }
                if (outerIndexInfo != null && outerTableInfo != null)
                {
                    outerIndexCoversJoinBody = CanUseCoveredOuterIndexJoinScan(
                        outerIndexInfo,
                        outerTableInfo,
                        cursorMap[0].cursor,
                        earlyWhere,
                        lateWhere,
                        joinOnConds,
                        sel.OrderBy,
                        resultExprs,
                        ctx);
                }

                outerIndexCursor = cursorCount++;
                b.AllocCursor(outerIndexCursor + 1);
                b.AddOp4Str(Opcode.OpenIndex, outerIndexCursor, 0, 0, outerIndexPlan.IndexName!);

                int prefixKeyCols = outerIndexPlan.IndexPrefixTerms?.Count ?? 0;
                outerIndexKeyCols = outerIndexPlan.Type == QueryPlan.PlanType.IndexEquality && prefixKeyCols > 0
                    ? prefixKeyCols
                    : prefixKeyCols + 1;
                outerIndexKeyReg = ctx.AllocTemp(Math.Max(outerIndexKeyCols, 1));
                outerIndexRowidReg = ctx.AllocTemp();

                if (outerIndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
                {
                    outerInValueCursor = cursorCount++;
                    b.AllocCursor(outerInValueCursor + 1);
                    b.AddOp2(Opcode.OpenEphemeral, outerInValueCursor, 0);

                    int valueRowidReg = ctx.AllocTemp();
                    int valueRecordReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.Integer, 0, valueRowidReg);
                    foreach (var valueExpr in outerIndexPlan.InValues!)
                    {
                        ExprCompiler.Compile(valueExpr, outerIndexKeyReg, ctx);
                        b.AddOp3(Opcode.MakeRecord, outerIndexKeyReg, 1, valueRecordReg);
                        b.AddOp2(Opcode.AddImm, valueRowidReg, 1);
                        b.AddOp3(Opcode.Insert, outerInValueCursor, valueRecordReg, valueRowidReg);
                    }
                }
            }
            else if (cursorMap.Count > 1 &&
                TryPlanOuterRowidScan(earlyWhere, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterRowidScan))
            {
                outerRowidPlan = plannedOuterRowidScan;
                earlyWhere = RemovePlannedAccessTerms(earlyWhere, outerRowidPlan);
                outerRowidKeyReg = ctx.AllocTemp();
                if (outerRowidPlan.Type == QueryPlan.PlanType.RowidRange && outerRowidPlan.UpperBound != null)
                    outerRowidUpperReg = ctx.AllocTemp();
            }

            for (int i = 1; i < cursorMap.Count; i++)
            {
                if (indexProbe[i] == null || innerIndexInfo[i] == null || innerTableInfo[i] == null)
                    continue;
                if (matchedRegs[i] >= 0)
                    continue;

                innerIndexCoversJoinBody[i] = CanUseCoveredOuterIndexJoinScan(
                    innerIndexInfo[i]!,
                    innerTableInfo[i]!,
                    cursorMap[i].cursor,
                    lateWhere,
                    lateWhere,
                    joinOnConds,
                    sel.OrderBy,
                    resultExprs,
                    ctx);
            }

            var loopTops = new List<int>();
            if (cursorMap.Count > 0)
            {
                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (indexProbe[i] != null)
                    {
                        idxProbeCursor[i] = cursorCount++;
                        b.AllocCursor(idxProbeCursor[i] + 1);
                        b.AddOp4Str(Opcode.OpenIndex, idxProbeCursor[i], 0, 0, indexProbe[i]!.Value.IndexName);
                        idxProbeKeyCols[i] = Math.Max(1, indexProbe[i]!.Value.KeyColumnCount);
                        idxProbeKeyReg[i] = ctx.AllocTemp(idxProbeKeyCols[i]);
                    }
                }

                // Build hash tables for hash join cursors before the outer scan begins.
                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (hashJoinKey[i] == null) continue;
                    if (indexProbe[i] != null || rowidProbeExpr[i] != null) continue;
                    var spec = new HashJoinSpec(cursorMap[i].cursor, 0, 0, hashJoinHtId[i]);
                    b.AddOp4(Opcode.BuildHashTable, 0, 0, 0, new P4Union { P = spec }, P4Type.HashTableSpec);
                    int endBuildL = b.MakeLabel();
                    b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, endBuildL);
                    int buildTop = b.Vdbe.NOp;
                    int innerKeyReg = ctx.AllocTemp();
                    ExprCompiler.Compile(hashJoinKey[i]!.Value.InnerKey, innerKeyReg, ctx);
                    b.AddOp3(Opcode.AddRowToHashTable, hashJoinHtId[i], cursorMap[i].cursor, innerKeyReg);
                    b.AddOp2(Opcode.Next, cursorMap[i].cursor, buildTop);
                    b.ResolveLabel(endBuildL);
                }

                EmitRTreeFilterIfNeeded(cursorMap[0].cursor, rTreeCursors, sel.Where, ctx, b);
                if (outerIndexPlan != null)
                {
                    int prefixKeyCols = outerIndexPlan.IndexPrefixTerms?.Count ?? 0;
                    if (outerIndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
                    {
                        outerInValueAdvanceLabel = b.MakeLabel();
                        b.AddOp2(Opcode.Rewind, outerInValueCursor, cursorMap[0].endLabel);
                        outerInValueLoopTop = b.Vdbe.NOp;
                        b.AddOp3(Opcode.Column, outerInValueCursor, 0, outerIndexKeyReg);
                        b.AddOp4Int(Opcode.SeekGE, outerIndexCursor, outerInValueAdvanceLabel, outerIndexKeyReg, outerIndexKeyCols);
                    }
                    else if (outerIndexPlan.Type == QueryPlan.PlanType.IndexEquality)
                    {
                        if (prefixKeyCols > 0)
                            CompileIndexPrefix(outerIndexPlan, outerIndexKeyReg, ctx);
                        else
                            ExprCompiler.Compile(outerIndexPlan.EqualityTerm!.Value.ValueExpr, outerIndexKeyReg, ctx);
                        b.AddOp4Int(Opcode.SeekGE, outerIndexCursor, cursorMap[0].endLabel, outerIndexKeyReg, outerIndexKeyCols);
                    }
                    else if (outerIndexPlan.Type == QueryPlan.PlanType.IndexIsNull)
                    {
                        b.AddOp2(Opcode.Null, 0, outerIndexKeyReg);
                        b.AddOp2(Opcode.Rewind, outerIndexCursor, cursorMap[0].endLabel);
                    }
                    else if (outerIndexPlan.LowerBound != null)
                    {
                        CompileIndexPrefix(outerIndexPlan, outerIndexKeyReg, ctx);
                        ExprCompiler.Compile(outerIndexPlan.LowerBound.Value.ValueExpr, outerIndexKeyReg + prefixKeyCols, ctx);
                        var seekOp = outerIndexPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                        b.AddOp4Int(seekOp, outerIndexCursor, cursorMap[0].endLabel, outerIndexKeyReg, outerIndexKeyCols);
                    }
                    else if (prefixKeyCols > 0)
                    {
                        CompileIndexPrefix(outerIndexPlan, outerIndexKeyReg, ctx);
                        b.AddOp4Int(Opcode.SeekGE, outerIndexCursor, cursorMap[0].endLabel, outerIndexKeyReg, prefixKeyCols);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Rewind, outerIndexCursor, cursorMap[0].endLabel);
                    }
                }
                else if (outerRowidPlan != null)
                {
                    if (outerRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
                    {
                        ExprCompiler.Compile(outerRowidPlan.EqualityTerm!.Value.ValueExpr, outerRowidKeyReg, ctx);
                        b.AddOp2(Opcode.IsNull, outerRowidKeyReg, cursorMap[0].endLabel);
                        b.AddOp4Int(Opcode.SeekGE, cursorMap[0].cursor, cursorMap[0].endLabel, outerRowidKeyReg, 1);
                    }
                    else
                    {
                        if (outerRowidPlan.LowerBound != null)
                        {
                            ExprCompiler.Compile(outerRowidPlan.LowerBound.Value.ValueExpr, outerRowidKeyReg, ctx);
                            b.AddOp2(Opcode.IsNull, outerRowidKeyReg, cursorMap[0].endLabel);
                            var seekOp = outerRowidPlan.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                            b.AddOp4Int(seekOp, cursorMap[0].cursor, cursorMap[0].endLabel, outerRowidKeyReg, 1);
                        }
                        else
                        {
                            b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                        }

                        if (outerRowidPlan.UpperBound != null)
                        {
                            ExprCompiler.Compile(outerRowidPlan.UpperBound.Value.ValueExpr, outerRowidUpperReg, ctx);
                            b.AddOp2(Opcode.IsNull, outerRowidUpperReg, cursorMap[0].endLabel);
                        }
                    }
                }
                else
                {
                    b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                }
                loopTops.Add(b.Vdbe.NOp);
                if (outerIndexPlan != null)
                {
                    int prefixKeyCols = outerIndexPlan.IndexPrefixTerms?.Count ?? 0;
                    if (outerIndexPlan.Type == QueryPlan.PlanType.IndexEquality ||
                        outerIndexPlan.Type == QueryPlan.PlanType.IndexIsNull ||
                        outerIndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint)
                    {
                        int exitLabel = outerIndexPlan.Type == QueryPlan.PlanType.IndexMultiPoint
                            ? outerInValueAdvanceLabel
                            : cursorMap[0].endLabel;
                        b.AddOp4Int(Opcode.IdxGT, outerIndexCursor, exitLabel, outerIndexKeyReg, outerIndexKeyCols);
                    }
                    else if (outerIndexPlan.UpperBound != null)
                    {
                        int upperKeyReg = ctx.AllocTemp(outerIndexKeyCols);
                        CompileIndexPrefix(outerIndexPlan, upperKeyReg, ctx);
                        ExprCompiler.Compile(outerIndexPlan.UpperBound.Value.ValueExpr, upperKeyReg + prefixKeyCols, ctx);
                        var stopOp = outerIndexPlan.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                        b.AddOp4Int(stopOp, outerIndexCursor, cursorMap[0].endLabel, upperKeyReg, outerIndexKeyCols);
                    }
                    else if (prefixKeyCols > 0)
                    {
                        int prefixStopKeyReg = ctx.AllocTemp(prefixKeyCols);
                        CompileIndexPrefix(outerIndexPlan, prefixStopKeyReg, ctx);
                        b.AddOp4Int(Opcode.IdxGT, outerIndexCursor, cursorMap[0].endLabel, prefixStopKeyReg, prefixKeyCols);
                    }

                    b.AddOp2(Opcode.IdxRowid, outerIndexCursor, outerIndexRowidReg);
                    if (outerIndexCoversJoinBody && outerIndexInfo != null && outerTableInfo != null)
                    {
                        outerCoveredColumnRegs = EmitCoveredIndexColumnCache(
                            outerIndexInfo,
                            outerTableInfo,
                            cursorMap[0].cursor,
                            outerIndexCursor,
                            outerIndexRowidReg,
                            ctx,
                            b);
                    }
                    else
                    {
                        b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, outerAdvanceLabel, outerIndexRowidReg);
                    }
                }
                else if (outerRowidPlan != null)
                {
                    int currentOuterRowidReg = ctx.AllocTemp();
                    b.AddOp2(Opcode.Rowid, cursorMap[0].cursor, currentOuterRowidReg);
                    outerCoveredColumnRegs ??= new Dictionary<(int Cursor, int Column), int>(1);
                    SeedRowidColumnCache(outerCoveredColumnRegs, outerTableInfo, cursorMap[0].cursor, currentOuterRowidReg);
                    if (outerRowidPlan.Type == QueryPlan.PlanType.RowidEquality)
                    {
                        b.AddOp3(Opcode.Gt, currentOuterRowidReg, cursorMap[0].endLabel, outerRowidKeyReg);
                    }
                    else if (outerRowidPlan.UpperBound != null)
                    {
                        var stopOp = outerRowidPlan.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                        b.AddOp3(stopOp, currentOuterRowidReg, cursorMap[0].endLabel, outerRowidUpperReg);
                    }
                }
                if (earlyWhere != null)
                {
                    if (!ExprCompiler.TryEmitJumpIfFalse(earlyWhere, outerAdvanceLabel, ctx, outerCoveredColumnRegs))
                    {
                        int earlyCondReg = ctx.AllocTemp();
                        if (outerCoveredColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(earlyWhere, earlyCondReg, ctx, outerCoveredColumnRegs);
                        else
                            ExprCompiler.Compile(earlyWhere, earlyCondReg, ctx);
                        b.AddOp2(Opcode.IfNot, earlyCondReg, outerAdvanceLabel);
                    }
                }
                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (matchedRegs[i] >= 0)
                        b.AddOp2(Opcode.Integer, 0, matchedRegs[i]);
                    if (tvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvfJ))
                    {
                        for (int ai = 0; ai < tvfJ.args.Count; ai++)
                            ExprCompiler.Compile(tvfJ.args[ai], tvfJ.argReg + ai, ctx);
                        if (tvfJ.args.Count == 0)
                            b.AddOp2(Opcode.Null, 0, tvfJ.argReg);
                        b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvfJ.argReg, tvfJ.args.Count, tvfJ.funcName);
                    }
                    EmitRTreeFilterIfNeeded(cursorMap[i].cursor, rTreeCursors, sel.Where, ctx, b);
                    if (rowidProbeExpr[i] != null)
                    {
                        loopTops.Add(-1);
                    }
                    else if (indexProbe[i] != null)
                    {
                        if (deferredIndexProbe[i])
                        {
                            loopTops.Add(-3);
                        }
                        else
                        {
                            CompileIndexProbeKey(indexProbe[i]!.Value, idxProbeKeyReg[i], ctx, outerCoveredColumnRegs);
                            if (matchedRegs[i] >= 0)
                                for (int keyCol = 0; keyCol < idxProbeKeyCols[i]; keyCol++)
                                    b.AddOp2(Opcode.IsNull, idxProbeKeyReg[i] + keyCol, cursorMap[i].endLabel);
                            b.AddOp4Int(Opcode.SeekGE, idxProbeCursor[i], cursorMap[i].endLabel, idxProbeKeyReg[i], idxProbeKeyCols[i]);
                            loopTops.Add(b.Vdbe.NOp);
                        }
                    }
                    else if (hashJoinKey[i] != null)
                    {
                        // Hash join probe: look up first matching inner rowid for current outer key.
                        hashJoinMatchReg[i] = ctx.AllocTemp();
                        int probeKeyReg = ctx.AllocTemp();
                        if (outerCoveredColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(hashJoinKey[i]!.Value.OuterKey, probeKeyReg, ctx, outerCoveredColumnRegs);
                        else
                            ExprCompiler.Compile(hashJoinKey[i]!.Value.OuterKey, probeKeyReg, ctx);
                        b.AddOp3(Opcode.ProbeHashTable, hashJoinHtId[i], probeKeyReg, hashJoinMatchReg[i]);
                        if (matchedRegs[i] >= 0)
                        {
                            // LEFT JOIN: no hash match → emit null row instead of skipping outer row
                            hashJoinNoMatchLabel[i] = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, hashJoinMatchReg[i], hashJoinNoMatchLabel[i]);
                        }
                        else
                        {
                            b.AddOp2(Opcode.IfNot, hashJoinMatchReg[i], cursorMap[i].endLabel);
                        }
                        loopTops.Add(-2);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                        loopTops.Add(b.Vdbe.NOp);
                    }
                }
            }

            Dictionary<(int Cursor, int Column), int>? predicateColumnRegs = outerCoveredColumnRegs;

            for (int i = 1; i < cursorMap.Count; i++)
            {
                if (joinOnConds[i] == null)
                {
                    if (matchedRegs[i] >= 0)
                        b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                    continue;
                }
                if (rowidProbeExpr[i] != null)
                {
                    int rowidR = ctx.AllocTemp();
                    if (outerCoveredColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(rowidProbeExpr[i]!, rowidR, ctx, outerCoveredColumnRegs);
                    else
                        ExprCompiler.Compile(rowidProbeExpr[i]!, rowidR, ctx);
                    int rowidMissLabel = matchedRegs[i] >= 0 ? cursorMap[i].endLabel : skipLabel;
                    b.AddOp2(Opcode.MustBeInt, rowidR, rowidMissLabel);
                    int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, rowidMissLabel, rowidR);
                    b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfo[i]);
                    if (matchedRegs[i] >= 0)
                        b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                    continue;
                }
                if (indexProbe[i] != null)
                {
                    if (deferredIndexProbe[i])
                    {
                        CompileIndexProbeKey(indexProbe[i]!.Value, idxProbeKeyReg[i], ctx, predicateColumnRegs);
                        for (int keyCol = 0; keyCol < idxProbeKeyCols[i]; keyCol++)
                            b.AddOp2(Opcode.IsNull, idxProbeKeyReg[i] + keyCol, cursorMap[i].endLabel);
                        b.AddOp4Int(Opcode.SeekGE, idxProbeCursor[i], cursorMap[i].endLabel, idxProbeKeyReg[i], idxProbeKeyCols[i]);
                        deferredIndexProbeLoopTop[i] = b.Vdbe.NOp;
                    }
                    b.AddOp4Int(Opcode.IdxGT, idxProbeCursor[i], cursorMap[i].endLabel, idxProbeKeyReg[i], idxProbeKeyCols[i]);
                    if (innerIndexCoversJoinBody[i] && innerIndexInfo[i] != null && innerTableInfo[i] != null)
                    {
                        var requiredInnerColumns = CollectReferencedTableColumnsForCache(
                            innerTableInfo[i]!,
                            cursorMap[i].cursor,
                            ctx,
                            IndexProbeCacheExpressions(resultExprs, sel.OrderBy, lateWhere, indexProbe[i]!.Value.Residual, null, joinOnConds, i));
                        int rowidR2 = -1;
                        if (CoveredCacheNeedsRowid(innerTableInfo[i]!, requiredInnerColumns))
                        {
                            rowidR2 = ctx.AllocTemp();
                            b.AddOp2(Opcode.IdxRowid, idxProbeCursor[i], rowidR2);
                        }
                        var innerCoveredRegs = EmitCoveredIndexColumnCache(
                            innerIndexInfo[i]!,
                            innerTableInfo[i]!,
                            cursorMap[i].cursor,
                            idxProbeCursor[i],
                            rowidR2,
                            ctx,
                            b,
                            requiredInnerColumns);
                        if (predicateColumnRegs == null)
                            predicateColumnRegs = innerCoveredRegs;
                        else
                            foreach (var kv in innerCoveredRegs)
                                predicateColumnRegs[kv.Key] = kv.Value;
                    }
                    else
                    {
                        int rowidR2 = ctx.AllocTemp();
                        b.AddOp2(Opcode.IdxRowid, idxProbeCursor[i], rowidR2);
                        int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidR2);
                        b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfo[i], innerIndexInfo[i]);
                        if (innerIndexInfo[i] != null && innerTableInfo[i] != null)
                        {
                            var requiredInnerColumns = CollectReferencedTableColumnsForCache(
                                innerTableInfo[i]!,
                                cursorMap[i].cursor,
                                ctx,
                                IndexProbeCacheExpressions(resultExprs, sel.OrderBy, lateWhere, indexProbe[i]!.Value.Residual, null, joinOnConds, i));
                            var partialInnerRegs = EmitCoveredIndexColumnCache(
                                innerIndexInfo[i]!,
                                innerTableInfo[i]!,
                                cursorMap[i].cursor,
                                idxProbeCursor[i],
                                rowidR2,
                                ctx,
                                b,
                                requiredInnerColumns);
                            if (partialInnerRegs.Count > 0)
                            {
                                if (predicateColumnRegs == null)
                                    predicateColumnRegs = partialInnerRegs;
                                else
                                    foreach (var kv in partialInnerRegs)
                                        predicateColumnRegs[kv.Key] = kv.Value;
                            }
                        }
                    }
                    if (indexProbe[i]!.Value.Residual != null)
                    {
                        int condRr = ctx.AllocTemp();
                        if (predicateColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(indexProbe[i]!.Value.Residual!, condRr, ctx, predicateColumnRegs);
                        else
                            ExprCompiler.Compile(indexProbe[i]!.Value.Residual!, condRr, ctx);
                        b.AddOp2(Opcode.IfNot, condRr, skipLabel);
                    }
                    if (matchedRegs[i] >= 0)
                        b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                    continue;
                }
                if (hashJoinKey[i] != null)
                {
                    hashJoinMatchTop[i] = b.Vdbe.NOp;
                    int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, hashJoinMatchReg[i]);
                    b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfo[i]);
                    if (joinOnConds[i] != null)
                    {
                        int condRH = ctx.AllocTemp();
                        if (predicateColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(joinOnConds[i]!, condRH, ctx, predicateColumnRegs);
                        else
                            ExprCompiler.Compile(joinOnConds[i]!, condRH, ctx);
                        b.AddOp2(Opcode.IfNot, condRH, skipLabel);
                    }
                    if (matchedRegs[i] >= 0)
                        b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
                    continue;
                }
                int condR = ctx.AllocTemp();
                if (predicateColumnRegs != null)
                    ExprCompiler.CompileWithColumnCache(joinOnConds[i]!, condR, ctx, predicateColumnRegs);
                else
                    ExprCompiler.Compile(joinOnConds[i]!, condR, ctx);
                b.AddOp2(Opcode.IfNot, condR, skipLabel);
                if (matchedRegs[i] >= 0)
                    b.AddOp2(Opcode.Integer, 1, matchedRegs[i]);
            }

            if (lateWhere != null)
            {
                predicateColumnRegs = predicateColumnRegs != null
                    ? new Dictionary<(int Cursor, int Column), int>(predicateColumnRegs)
                    : new Dictionary<(int Cursor, int Column), int>(4);
                if (!ExprCompiler.TryEmitJumpIfFalse(lateWhere, skipLabel, ctx, predicateColumnRegs))
                {
                    int condReg = ctx.AllocTemp();
                    if (predicateColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(lateWhere, condReg, ctx, predicateColumnRegs);
                    else
                        ExprCompiler.Compile(lateWhere, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, skipLabel);
                }
            }

            if (hasOrderBy && !canSkipSorter)
            {
                if (matchingCompositeIndex != null)
                {

                }
                else
                {
                    bool emittedSorterCheck = false;
                    var sorterColumnRegs = predicateColumnRegs ?? new Dictionary<(int Cursor, int Column), int>(Math.Max(4, nOrderBy * 2));
                    if (sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 and <= int.MaxValue } &&
                        sel.Offset == null &&
                        !sel.WithTies &&
                        TryGetOrderByColumnProduct(sel, ctx, out int productCursor, out int productLeftCol, out int productRightCol))
                    {
                        b.AddOp4(Opcode.SorterCheckColumnProduct, sorterCursor, skipLabel, productCursor,
                            new P4Union { Ai = new[] { productLeftCol, productRightCol, sortBase } },
                            P4Type.IntArray);
                        emittedSorterCheck = true;
                    }
                    else
                    {
                        for (int k = 0; k < nOrderBy; k++)
                            ExprCompiler.CompileWithColumnCache(sel.OrderBy![k].Expr, sortBase + k, ctx, sorterColumnRegs);
                    }

                    if (!emittedSorterCheck &&
                        sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 and <= int.MaxValue } &&
                        sel.Offset == null &&
                        !sel.WithTies)
                    {
                        b.AddOp3(Opcode.SorterCheck, sorterCursor, skipLabel, sortBase);
                    }

                    for (int k = 0; k < nCols; k++)
                    {
                        if (!ExprCompiler.TryCopyCachedColumn(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx, sorterColumnRegs))
                            ExprCompiler.CompileWithColumnCache(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx, sorterColumnRegs);
                    }

                    b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                }
            }
            else if (canSkipSorter)
            {
                int directBaseReg = ctx.AllocTemp(Math.Max(nCols, 1));
                if (offsetReg >= 0)
                {
                    int dontSkipL = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, skipLabel);
                    b.ResolveLabel(dontSkipL);
                }

                var directProjectionColumnRegs = predicateColumnRegs ?? new Dictionary<(int Cursor, int Column), int>(Math.Max(4, nCols));
                int directCachedBaseReg = -1;
                bool directProjectionIsCached = !sel.Distinct &&
                    TryGetContiguousCachedProjectionBase(resultExprs, ctx, directProjectionColumnRegs, out directCachedBaseReg);
                int directCachedFirstReg = -1;
                int directCachedSecondReg = -1;
                bool directProjectionIsTwoCached = !sel.Distinct &&
                    !directProjectionIsCached &&
                    TryGetTwoCachedProjectionRegs(resultExprs, ctx, directProjectionColumnRegs, out directCachedFirstReg, out directCachedSecondReg);
                bool directProjectionIsCachedThenCompiled = false;
                int directCachedThirdReg = -1;
                bool directProjectionIsThreeRegs = false;
                if (!sel.Distinct &&
                    !directProjectionIsCached &&
                    !directProjectionIsTwoCached &&
                    resultExprs.Count == 2 &&
                    TryGetCachedProjectionReg(resultExprs[0].Expression, ctx, directProjectionColumnRegs, out directCachedFirstReg))
                {
                    directCachedSecondReg = directBaseReg + 1;
                    ExprCompiler.CompileWithColumnCache(resultExprs[1].Expression!, directCachedSecondReg, ctx, directProjectionColumnRegs);
                    directProjectionIsCachedThenCompiled = true;
                }
                if (!sel.Distinct &&
                    !directProjectionIsCached &&
                    !directProjectionIsTwoCached &&
                    !directProjectionIsCachedThenCompiled &&
                    resultExprs.Count == 3 &&
                    TryGetCachedProjectionReg(resultExprs[0].Expression, ctx, directProjectionColumnRegs, out directCachedFirstReg) &&
                    TryGetCachedProjectionReg(resultExprs[1].Expression, ctx, directProjectionColumnRegs, out directCachedSecondReg))
                {
                    directProjectionIsThreeRegs = true;
                    if (!TryGetCachedProjectionReg(resultExprs[2].Expression, ctx, directProjectionColumnRegs, out directCachedThirdReg))
                    {
                        directCachedThirdReg = directBaseReg + 2;
                        ExprCompiler.CompileWithColumnCache(resultExprs[2].Expression!, directCachedThirdReg, ctx, directProjectionColumnRegs);
                    }
                }
                if (!directProjectionIsCached && !directProjectionIsTwoCached && !directProjectionIsCachedThenCompiled && !directProjectionIsThreeRegs)
                {
                    for (int i = 0; i < nCols; i++)
                    {
                        if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, directBaseReg + i, ctx, directProjectionColumnRegs))
                            ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, directBaseReg + i, ctx, directProjectionColumnRegs);
                    }
                }

                if (sel.Distinct)
                {
                    b.AddOp3(Opcode.MakeRecord, directBaseReg, nCols, distinctKeyReg);
                    b.AddOp3(Opcode.EphHas, distinctSetReg, skipLabel, distinctKeyReg);
                    b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
                }
                if (directProjectionIsTwoCached)
                    b.AddOp2(Opcode.ResultRow2, directCachedFirstReg, directCachedSecondReg);
                else if (directProjectionIsCachedThenCompiled)
                    b.AddOp2(Opcode.ResultRow2, directCachedFirstReg, directCachedSecondReg);
                else if (directProjectionIsThreeRegs)
                    b.AddOp3(Opcode.ResultRow3, directCachedFirstReg, directCachedSecondReg, directCachedThirdReg);
                else
                    b.AddOp2(Opcode.ResultRow, directProjectionIsCached ? directCachedBaseReg : directBaseReg, nCols);

                int limitHitLabel = -1;
                if (limitReg >= 0)
                {
                    limitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                }

                b.ResolveLabel(skipLabel);

                for (int i = cursorMap.Count - 1; i >= 0; i--)
                {
                    var (cursor, endLabel) = cursorMap[i];
                    if (i > 0 && loopTops[i] == -2)
                    {
                        b.AddOp2(Opcode.NextHashMatch, hashJoinHtId[i], hashJoinMatchReg[i]);
                        b.AddOp2(Opcode.If, hashJoinMatchReg[i], hashJoinMatchTop[i]);
                        if (matchedRegs[i] >= 0)
                        {
                            // LEFT JOIN hash join: emit null row if outer row had no matching inner rows
                            int afterNullLH = b.MakeLabel();
                            b.AddOp2(Opcode.If, matchedRegs[i], afterNullLH);
                            b.ResolveLabel(hashJoinNoMatchLabel[i]);
                            b.AddOp2(Opcode.NullRow, cursor, 0);
                            if (sel.Where != null)
                            {
                                int nullCondR = ctx.AllocTemp();
                                ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                                b.AddOp2(Opcode.IfNot, nullCondR, afterNullLH);
                            }
                            if (offsetReg >= 0)
                            {
                                int dontSkipNull = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                b.AddOp2(Opcode.Goto, 0, afterNullLH);
                                b.ResolveLabel(dontSkipNull);
                            }
                            for (int k = 0; k < nCols; k++)
                                ExprCompiler.Compile(resultExprs[k].Expression!, directBaseReg + k, ctx);
                            b.AddOp2(Opcode.ResultRow, directBaseReg, nCols);
                            if (limitReg >= 0)
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                            b.ResolveLabel(afterNullLH);
                        }
                        b.ResolveLabel(endLabel);
                        continue;
                    }
                    if (i > 0 && loopTops[i] == -1)
                    {
                        b.ResolveLabel(endLabel);
                        if (matchedRegs[i] >= 0)
                        {
                            int afterNullL = b.MakeLabel();
                            b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                            b.AddOp2(Opcode.NullRow, cursor, 0);
                            if (sel.Where != null)
                            {
                                int nullCondR = ctx.AllocTemp();
                                ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                                b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                            }
                            if (offsetReg >= 0)
                            {
                                int dontSkipNull = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                b.AddOp2(Opcode.Goto, 0, afterNullL);
                                b.ResolveLabel(dontSkipNull);
                            }
                            for (int k = 0; k < nCols; k++)
                                ExprCompiler.Compile(resultExprs[k].Expression!, directBaseReg + k, ctx);
                            b.AddOp2(Opcode.ResultRow, directBaseReg, nCols);
                            if (limitReg >= 0)
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                            b.ResolveLabel(afterNullL);
                        }
                        continue;
                    }
                    if (i > 0 && loopTops[i] == -3)
                    {
                        b.AddOp2(Opcode.Next, idxProbeCursor[i], deferredIndexProbeLoopTop[i]);
                        b.ResolveLabel(endLabel);
                        continue;
                    }
                    if (i == 0)
                        b.ResolveLabel(outerAdvanceLabel);
                    int nextCursor1 = i == 0 && outerIndexCursor >= 0
                        ? outerIndexCursor
                        : (i > 0 && indexProbe[i] != null) ? idxProbeCursor[i] : cursor;
                    b.AddOp2(Opcode.Next, nextCursor1, loopTops[i]);
                    if (i == 0 && outerInValueCursor >= 0)
                    {
                        b.ResolveLabel(outerInValueAdvanceLabel);
                        b.AddOp2(Opcode.Next, outerInValueCursor, outerInValueLoopTop);
                    }
                    b.ResolveLabel(endLabel);

                    if (i > 0 && matchedRegs[i] >= 0 && loopTops[i] != -2)
                    {
                        int afterNullL = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                        b.AddOp2(Opcode.NullRow, cursor, 0);
                        if (sel.Where != null)
                        {
                            int nullCondR = ctx.AllocTemp();
                            ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                            b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                        }
                        if (offsetReg >= 0)
                        {
                            int dontSkipNull = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
                            b.AddOp2(Opcode.AddImm, offsetReg, -1);
                            b.AddOp2(Opcode.Goto, 0, afterNullL);
                            b.ResolveLabel(dontSkipNull);
                        }
                        for (int k = 0; k < nCols; k++)
                            ExprCompiler.Compile(resultExprs[k].Expression!, directBaseReg + k, ctx);
                        b.AddOp2(Opcode.ResultRow, directBaseReg, nCols);
                        if (limitReg >= 0)
                            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                        b.ResolveLabel(afterNullL);
                    }
                }

                if (limitReg >= 0) b.ResolveLabel(limitHitLabel);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(nCols);
                for (int i = 0; i < nCols; i++)
                {
                    string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                    b.SetColName(i, 0, cn);
                }
                return;
            }
            else
            {

                if (offsetReg >= 0)
                {
                    int dontSkipL = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL);
                    b.AddOp2(Opcode.AddImm, offsetReg, -1);
                    b.AddOp2(Opcode.Goto, 0, skipLabel);
                    b.ResolveLabel(dontSkipL);
                }

                var projectionColumnRegs = predicateColumnRegs ?? new Dictionary<(int Cursor, int Column), int>(Math.Max(4, nCols));
                int cachedBaseReg = -1;
                bool projectionIsCached = !sel.Distinct &&
                    TryGetContiguousCachedProjectionBase(resultExprs, ctx, projectionColumnRegs, out cachedBaseReg);
                int cachedFirstReg = -1;
                int cachedSecondReg = -1;
                bool projectionIsTwoCached = !sel.Distinct &&
                    !projectionIsCached &&
                    TryGetTwoCachedProjectionRegs(resultExprs, ctx, projectionColumnRegs, out cachedFirstReg, out cachedSecondReg);
                int cachedThirdReg = -1;
                bool projectionIsThreeRegs = false;
                if (!sel.Distinct &&
                    !projectionIsCached &&
                    !projectionIsTwoCached &&
                    resultExprs.Count == 3 &&
                    TryGetCachedProjectionReg(resultExprs[0].Expression, ctx, projectionColumnRegs, out cachedFirstReg) &&
                    TryGetCachedProjectionReg(resultExprs[1].Expression, ctx, projectionColumnRegs, out cachedSecondReg))
                {
                    projectionIsThreeRegs = true;
                    if (!TryGetCachedProjectionReg(resultExprs[2].Expression, ctx, projectionColumnRegs, out cachedThirdReg))
                    {
                        cachedThirdReg = baseReg + 2;
                        ExprCompiler.CompileWithColumnCache(resultExprs[2].Expression!, cachedThirdReg, ctx, projectionColumnRegs);
                    }
                }
                if (!projectionIsCached && !projectionIsTwoCached && !projectionIsThreeRegs)
                {
                    for (int i = 0; i < nCols; i++)
                    {
                        if (!ExprCompiler.TryCopyCachedColumn(resultExprs[i].Expression!, baseReg + i, ctx, projectionColumnRegs))
                            ExprCompiler.CompileWithColumnCache(resultExprs[i].Expression!, baseReg + i, ctx, projectionColumnRegs);
                    }
                }

                if (sel.Distinct)
                {
                    b.AddOp3(Opcode.MakeRecord, baseReg, nCols, distinctKeyReg);
                    b.AddOp3(Opcode.EphHas, distinctSetReg, skipLabel, distinctKeyReg);
                    b.AddOp3(Opcode.EphAdd, distinctSetReg, 0, distinctKeyReg);
                }
                if (projectionIsTwoCached)
                    b.AddOp2(Opcode.ResultRow2, cachedFirstReg, cachedSecondReg);
                else if (projectionIsThreeRegs)
                    b.AddOp3(Opcode.ResultRow3, cachedFirstReg, cachedSecondReg, cachedThirdReg);
                else
                    b.AddOp2(Opcode.ResultRow, projectionIsCached ? cachedBaseReg : baseReg, nCols);

                int limitHitLabel = -1;
                if (limitReg >= 0)
                {
                    limitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                }

                b.ResolveLabel(skipLabel);

                for (int i = cursorMap.Count - 1; i >= 0; i--)
                {
                    var (cursor, endLabel) = cursorMap[i];
                    if (i > 0 && loopTops[i] == -2)
                    {
                        b.AddOp2(Opcode.NextHashMatch, hashJoinHtId[i], hashJoinMatchReg[i]);
                        b.AddOp2(Opcode.If, hashJoinMatchReg[i], hashJoinMatchTop[i]);
                        if (matchedRegs[i] >= 0)
                        {
                            // LEFT JOIN hash join: emit null row if outer row had no matching inner rows
                            int afterNullLH = b.MakeLabel();
                            b.AddOp2(Opcode.If, matchedRegs[i], afterNullLH);
                            b.ResolveLabel(hashJoinNoMatchLabel[i]);
                            b.AddOp2(Opcode.NullRow, cursor, 0);
                            if (sel.Where != null)
                            {
                                int nullCondR = ctx.AllocTemp();
                                ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                                b.AddOp2(Opcode.IfNot, nullCondR, afterNullLH);
                            }
                            if (offsetReg >= 0)
                            {
                                int dontSkipNull = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                b.AddOp2(Opcode.Goto, 0, afterNullLH);
                                b.ResolveLabel(dontSkipNull);
                            }
                            for (int k = 0; k < nCols; k++)
                                ExprCompiler.Compile(resultExprs[k].Expression!, baseReg + k, ctx);
                            b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                            if (limitReg >= 0)
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                            b.ResolveLabel(afterNullLH);
                        }
                        b.ResolveLabel(endLabel);
                        continue;
                    }
                    if (i > 0 && loopTops[i] == -1)
                    {
                        b.ResolveLabel(endLabel);
                        if (matchedRegs[i] >= 0)
                        {
                            int afterNullL = b.MakeLabel();
                            b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                            b.AddOp2(Opcode.NullRow, cursor, 0);
                            if (sel.Where != null)
                            {
                                int nullCondR = ctx.AllocTemp();
                                ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                                b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                            }
                            if (offsetReg >= 0)
                            {
                                int dontSkipNull = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
                                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                                b.AddOp2(Opcode.Goto, 0, afterNullL);
                                b.ResolveLabel(dontSkipNull);
                            }
                            for (int k = 0; k < nCols; k++)
                                ExprCompiler.Compile(resultExprs[k].Expression!, baseReg + k, ctx);
                            b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                            if (limitReg >= 0)
                                b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                            b.ResolveLabel(afterNullL);
                        }
                        continue;
                    }
                    if (i > 0 && loopTops[i] == -3)
                    {
                        b.AddOp2(Opcode.Next, idxProbeCursor[i], deferredIndexProbeLoopTop[i]);
                        b.ResolveLabel(endLabel);
                        continue;
                    }
                    if (i == 0)
                        b.ResolveLabel(outerAdvanceLabel);
                    int nextCursor1 = i == 0 && outerIndexCursor >= 0
                        ? outerIndexCursor
                        : (i > 0 && indexProbe[i] != null) ? idxProbeCursor[i] : cursor;
                    b.AddOp2(Opcode.Next, nextCursor1, loopTops[i]);
                    if (i == 0 && outerInValueCursor >= 0)
                    {
                        b.ResolveLabel(outerInValueAdvanceLabel);
                        b.AddOp2(Opcode.Next, outerInValueCursor, outerInValueLoopTop);
                    }
                    b.ResolveLabel(endLabel);

                    if (i > 0 && matchedRegs[i] >= 0 && loopTops[i] != -2)
                    {
                        int afterNullL = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                        b.AddOp2(Opcode.NullRow, cursor, 0);
                        if (sel.Where != null)
                        {
                            int nullCondR = ctx.AllocTemp();
                            ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                            b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                        }
                        if (offsetReg >= 0)
                        {
                            int dontSkipNull = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, offsetReg, dontSkipNull);
                            b.AddOp2(Opcode.AddImm, offsetReg, -1);
                            b.AddOp2(Opcode.Goto, 0, afterNullL);
                            b.ResolveLabel(dontSkipNull);
                        }
                        for (int k = 0; k < nCols; k++)
                            ExprCompiler.Compile(resultExprs[k].Expression!, baseReg + k, ctx);
                        b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                        if (limitReg >= 0)
                            b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);
                        b.ResolveLabel(afterNullL);
                    }
                }

                for (int i = 1; i < cursorMap.Count; i++)
                {
                    var fi2 = sel.From[i];
                    if ((fi2.Join & JoinType.Full) == 0) continue;

                    int leftCursor = cursorMap[i - 1].cursor;
                    int rightCursor = cursorMap[i].cursor;

                    int fojEnd = b.MakeLabel();
                    int fojNext = b.MakeLabel();
                    int fojTopLbl = b.MakeLabel();
                    int fojAEnd = b.MakeLabel();
                    int fojATop = b.MakeLabel();
                    int fojFound = ctx.AllocTemp();
                    int fojSkip = b.MakeLabel();

                    b.AddOp2(Opcode.Rewind, rightCursor, fojEnd);
                    b.ResolveLabel(fojTopLbl);

                    b.AddOp2(Opcode.Integer, 0, fojFound);
                    b.AddOp2(Opcode.Rewind, leftCursor, fojAEnd);
                    b.ResolveLabel(fojATop);
                    if (joinOnConds[i] != null)
                    {
                        int onR = ctx.AllocTemp();
                        ExprCompiler.Compile(joinOnConds[i]!, onR, ctx);
                        int skipAMatch = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, onR, skipAMatch);
                        b.AddOp2(Opcode.Integer, 1, fojFound);
                        b.AddOp2(Opcode.Goto, 0, fojAEnd);
                        b.ResolveLabel(skipAMatch);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Integer, 1, fojFound);
                        b.AddOp2(Opcode.Goto, 0, fojAEnd);
                    }
                    b.AddOp2(Opcode.Next, leftCursor, fojATop);
                    b.ResolveLabel(fojAEnd);

                    b.AddOp2(Opcode.If, fojFound, fojSkip);

                    b.AddOp2(Opcode.NullRow, leftCursor, 0);
                    for (int k = 0; k < nCols; k++)
                        ExprCompiler.Compile(resultExprs[k].Expression!, baseReg + k, ctx);
                    b.AddOp2(Opcode.ResultRow, baseReg, nCols);
                    if (limitReg >= 0)
                        b.AddOp2(Opcode.DecrJumpZero, limitReg, limitHitLabel);

                    b.ResolveLabel(fojSkip);
                    b.AddOp2(Opcode.Next, rightCursor, fojTopLbl);
                    b.ResolveLabel(fojEnd);
                }

                if (limitReg >= 0) b.ResolveLabel(limitHitLabel);
                if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
                b.AddOp0(Opcode.Halt);
                b.SetNumCols(nCols);
                for (int i = 0; i < nCols; i++)
                {
                    string cn = resultExprs[i].Alias
                        ?? ExprToName(resultExprs[i].Expression)
                        ?? $"col{i}";
                    b.SetColName(i, 0, cn);
                }
                return;
            }

            b.ResolveLabel(skipLabel);
            for (int i = cursorMap.Count - 1; i >= 0; i--)
            {
                var (cursor, endLabel) = cursorMap[i];
                if (i > 0 && loopTops[i] == -2)
                {
                    b.AddOp2(Opcode.NextHashMatch, hashJoinHtId[i], hashJoinMatchReg[i]);
                    b.AddOp2(Opcode.If, hashJoinMatchReg[i], hashJoinMatchTop[i]);
                    if (matchedRegs[i] >= 0)
                    {
                        // LEFT JOIN hash join: emit null row if outer row had no matching inner rows
                        int afterNullLH = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegs[i], afterNullLH);
                        b.ResolveLabel(hashJoinNoMatchLabel[i]);
                        b.AddOp2(Opcode.NullRow, cursor, 0);
                        if (sel.Where != null)
                        {
                            int nullCondR = ctx.AllocTemp();
                            ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                            b.AddOp2(Opcode.IfNot, nullCondR, afterNullLH);
                        }
                        for (int k = 0; k < nOrderBy; k++)
                            ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                        for (int k = 0; k < nCols; k++)
                            ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                        b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                        b.ResolveLabel(afterNullLH);
                    }
                    b.ResolveLabel(endLabel);
                    continue;
                }
                if (i > 0 && loopTops[i] == -1)
                {
                    b.ResolveLabel(endLabel);
                    if (matchedRegs[i] >= 0)
                    {
                        int afterNullL = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                        b.AddOp2(Opcode.NullRow, cursor, 0);
                        if (sel.Where != null)
                        {
                            int nullCondR = ctx.AllocTemp();
                            ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                            b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                        }
                        for (int k = 0; k < nOrderBy; k++)
                            ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                        for (int k = 0; k < nCols; k++)
                            ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                        b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                        b.ResolveLabel(afterNullL);
                    }
                    continue;
                }
                if (i == 0)
                    b.ResolveLabel(outerAdvanceLabel);
                int nextCursor2 = i == 0 && outerIndexCursor >= 0
                    ? outerIndexCursor
                    : (i > 0 && indexProbe[i] != null) ? idxProbeCursor[i] : cursor;
                b.AddOp2(Opcode.Next, nextCursor2, loopTops[i]);
                if (i == 0 && outerInValueCursor >= 0)
                {
                    b.ResolveLabel(outerInValueAdvanceLabel);
                    b.AddOp2(Opcode.Next, outerInValueCursor, outerInValueLoopTop);
                }
                b.ResolveLabel(endLabel);

                if (i > 0 && matchedRegs[i] >= 0 && loopTops[i] != -2)
                {
                    int afterNullL = b.MakeLabel();
                    b.AddOp2(Opcode.If, matchedRegs[i], afterNullL);
                    b.AddOp2(Opcode.NullRow, cursor, 0);
                    if (sel.Where != null)
                    {
                        int nullCondR = ctx.AllocTemp();
                        ExprCompiler.Compile(sel.Where, nullCondR, ctx);
                        b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                    }
                    for (int k = 0; k < nOrderBy; k++)
                        ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                    for (int k = 0; k < nCols; k++)
                        ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                    b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                    b.ResolveLabel(afterNullL);
                }
            }


            for (int i = 1; i < cursorMap.Count; i++)
            {
                var fi2 = sel.From[i];
                if ((fi2.Join & JoinType.Full) == 0) continue;

                int leftCursor2 = cursorMap[i - 1].cursor;
                int rightCursor2 = cursorMap[i].cursor;

                int fojEnd2 = b.MakeLabel();
                int fojTopLbl2 = b.MakeLabel();
                int fojAEnd2 = b.MakeLabel();
                int fojATop2 = b.MakeLabel();
                int fojFound2 = ctx.AllocTemp();
                int fojSkip2 = b.MakeLabel();

                b.AddOp2(Opcode.Rewind, rightCursor2, fojEnd2);
                b.ResolveLabel(fojTopLbl2);

                b.AddOp2(Opcode.Integer, 0, fojFound2);
                b.AddOp2(Opcode.Rewind, leftCursor2, fojAEnd2);
                b.ResolveLabel(fojATop2);
                if (joinOnConds[i] != null)
                {
                    int onR2 = ctx.AllocTemp();
                    ExprCompiler.Compile(joinOnConds[i]!, onR2, ctx);
                    int skipMatch2 = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, onR2, skipMatch2);
                    b.AddOp2(Opcode.Integer, 1, fojFound2);
                    b.AddOp2(Opcode.Goto, 0, fojAEnd2);
                    b.ResolveLabel(skipMatch2);
                }
                else
                {
                    b.AddOp2(Opcode.Integer, 1, fojFound2);
                    b.AddOp2(Opcode.Goto, 0, fojAEnd2);
                }
                b.AddOp2(Opcode.Next, leftCursor2, fojATop2);
                b.ResolveLabel(fojAEnd2);

                b.AddOp2(Opcode.If, fojFound2, fojSkip2);
                b.AddOp2(Opcode.NullRow, leftCursor2, 0);
                for (int k = 0; k < nOrderBy; k++)
                    ExprCompiler.Compile(sel.OrderBy![k].Expr, sortBase + k, ctx);
                for (int k = 0; k < nCols; k++)
                    ExprCompiler.Compile(resultExprs[k].Expression!, sortBase + nOrderBy + k, ctx);
                b.AddOp3(Opcode.SorterInsert, sorterCursor, sortBase, nOrderBy + nCols);
                b.ResolveLabel(fojSkip2);
                b.AddOp2(Opcode.Next, rightCursor2, fojTopLbl2);
                b.ResolveLabel(fojEnd2);
            }

            int sortEndLabel = b.MakeLabel();

            if (matchingCompositeIndex != null)
            {
                b.AddOp4Str(Opcode.OpenIndex, indexCursorForOrder, 0, 0, matchingCompositeIndex.Name);
                b.AddOp2(reverseIndexScan ? Opcode.Last : Opcode.Rewind, indexCursorForOrder, sortEndLabel);
            }
            else
            {
                b.AddOp1(Opcode.SorterSort, sorterCursor);
                b.AddOp2(Opcode.Rewind, sorterCursor, sortEndLabel);
            }

            int resultBase = ctx.AllocTemp(Math.Max(nCols, 1));
            int obDistSetReg = -1;
            int obDistKeyReg = -1;
            if (sel.Distinct)
            {
                obDistSetReg = ctx.AllocTemp();
                obDistKeyReg = ctx.AllocTemp();
                b.AddOp2(Opcode.Null, 0, obDistSetReg);
            }

            int sortLoopTop = b.Vdbe.NOp;

            int sortSkipLabel = -1;
            if (offsetReg >= 0)
            {
                int dontSkipL2 = b.MakeLabel();
                sortSkipLabel = b.MakeLabel();
                b.AddOp2(Opcode.IfNot, offsetReg, dontSkipL2);
                b.AddOp2(Opcode.AddImm, offsetReg, -1);
                b.AddOp2(Opcode.Goto, 0, sortSkipLabel);
                b.ResolveLabel(dontSkipL2);
            }

            if (matchingCompositeIndex != null)
            {
                int rowidReg = ctx.AllocTemp();
                b.AddOp2(Opcode.IdxRowid, indexCursorForOrder, rowidReg);

                int idxSkipL = -1;
                if (!TryEmitCoveredIndexResult(
                    matchingCompositeIndex,
                    ctx.Tables[0].Table,
                    resultExprs,
                    indexCursorForOrder,
                    rowidReg,
                    resultBase,
                    ctx,
                    b))
                {
                    idxSkipL = b.MakeLabel();
                    b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, idxSkipL, rowidReg);

                    for (int i = 0; i < nCols; i++)
                        ExprCompiler.Compile(resultExprs[i].Expression!, resultBase + i, ctx);
                }

                int sortDistSkipLabel = -1;
                if (sel.Distinct)
                {
                    sortDistSkipLabel = b.MakeLabel();
                    b.AddOp3(Opcode.MakeRecord, resultBase, nCols, obDistKeyReg);
                    b.AddOp3(Opcode.EphHas, obDistSetReg, sortDistSkipLabel, obDistKeyReg);
                    b.AddOp3(Opcode.EphAdd, obDistSetReg, 0, obDistKeyReg);
                }
                b.AddOp2(Opcode.ResultRow, resultBase, nCols);

                int sortLimitHitLabel = -1;
                if (limitReg >= 0)
                {
                    sortLimitHitLabel = b.MakeLabel();
                    b.AddOp2(Opcode.DecrJumpZero, limitReg, sortLimitHitLabel);
                }

                if (sel.Distinct) b.ResolveLabel(sortDistSkipLabel);
                if (offsetReg >= 0) b.ResolveLabel(sortSkipLabel);

                if (idxSkipL >= 0) b.ResolveLabel(idxSkipL);
                b.AddOp2(reverseIndexScan ? Opcode.Prev : Opcode.Next, indexCursorForOrder, sortLoopTop);
                b.ResolveLabel(sortEndLabel);
                if (limitReg >= 0) b.ResolveLabel(sortLimitHitLabel);
            }
            else
            {

                b.AddOp3(Opcode.SorterData, sorterCursor, resultBase, nCols);

                int sortDistSkipLabel = -1;
                if (sel.Distinct)
                {
                    sortDistSkipLabel = b.MakeLabel();
                    b.AddOp3(Opcode.MakeRecord, resultBase, nCols, obDistKeyReg);
                    b.AddOp3(Opcode.EphHas, obDistSetReg, sortDistSkipLabel, obDistKeyReg);
                    b.AddOp3(Opcode.EphAdd, obDistSetReg, 0, obDistKeyReg);
                }
                b.AddOp2(Opcode.ResultRow, resultBase, nCols);

                bool doWithTies = sel.WithTies && limitReg >= 0 && nOrderBy > 0;
                int sortLimitHitLabel = -1;
                int tiesSetupLabel = -1;
                if (limitReg >= 0)
                {
                    if (doWithTies)
                    {
                        tiesSetupLabel = b.MakeLabel();
                        b.AddOp2(Opcode.DecrJumpZero, limitReg, tiesSetupLabel);
                    }
                    else
                    {
                        sortLimitHitLabel = b.MakeLabel();
                        b.AddOp2(Opcode.DecrJumpZero, limitReg, sortLimitHitLabel);
                    }
                }

                if (sel.Distinct) b.ResolveLabel(sortDistSkipLabel);
                if (offsetReg >= 0) b.ResolveLabel(sortSkipLabel);

                b.AddOp2(Opcode.SorterNext, sorterCursor, sortLoopTop);
                b.ResolveLabel(sortEndLabel);

                if (doWithTies)
                {
                    int finalEndLabel = b.MakeLabel();
                    b.AddOp2(Opcode.Goto, 0, finalEndLabel);

                    // tiesSetupLabel: limit just hit — cursor is still on last emitted row
                    b.ResolveLabel(tiesSetupLabel);
                    int savedKeyBase = ctx.AllocTemp(nOrderBy);
                    b.AddOp3(Opcode.SorterKeys, sorterCursor, savedKeyBase, nOrderBy);

                    // Advance to first candidate; if exhausted, we're done
                    int tiesFirstLabel = b.MakeLabel();
                    b.AddOp2(Opcode.SorterNext, sorterCursor, tiesFirstLabel); // more rows → jump to loop
                    b.AddOp2(Opcode.Goto, 0, finalEndLabel);                   // no more rows → done

                    // Ties comparison loop: compare each row's ORDER BY keys to saved keys
                    b.ResolveLabel(tiesFirstLabel);
                    int tiesLoopTop = b.Vdbe.NOp; // concrete back-edge address
                    int checkKeyBase = ctx.AllocTemp(nOrderBy);
                    b.AddOp3(Opcode.SorterKeys, sorterCursor, checkKeyBase, nOrderBy);
                    for (int k = 0; k < nOrderBy; k++)
                        b.AddOp3(Opcode.NeNull, savedKeyBase + k, finalEndLabel, checkKeyBase + k);
                    b.AddOp3(Opcode.SorterData, sorterCursor, resultBase, nCols);
                    b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                    b.AddOp2(Opcode.SorterNext, sorterCursor, tiesLoopTop); // more rows → continue loop

                    b.ResolveLabel(finalEndLabel);
                }
                else if (limitReg >= 0)
                {
                    b.ResolveLabel(sortLimitHitLabel);
                }
            }
            if (limitReg >= 0) b.ResolveLabel(limitZeroLabel);
        }
        else
        {

            int resultBase = ctx.AllocTemp(nCols);
            for (int i = 0; i < nCols; i++)
                b.AddOp2(Opcode.Null, 0, resultBase + i);

            int aggLimitReg = -1;
            int aggOffsetReg = -1;
            if (sel.Limit != null)
            {
                aggLimitReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Limit, aggLimitReg, ctx);
            }
            if (sel.Offset != null)
            {
                aggOffsetReg = ctx.AllocTemp();
                ExprCompiler.Compile(sel.Offset, aggOffsetReg, ctx);
            }


            bool requestedAggOrderBy = sel.OrderBy != null && sel.OrderBy.Count > 0;
            bool orderByMatchesGroupBy = !sel.WithTies && AggregateOrderByMatchesGroupBy(sel.GroupBy, sel.OrderBy);
            bool hasAggOrderBy = requestedAggOrderBy;
            int nAggOrderBy = requestedAggOrderBy ? sel.OrderBy!.Count : 0;
            int aggOutSorterCur = -1;
            int aggOutSortBase = -1;

            bool hasGroupBy = sel.GroupBy != null && sel.GroupBy.Count > 0;
            int nGroupBy = hasGroupBy ? sel.GroupBy!.Count : 0;

            var aggInfoList = new List<(int ci, string fn, int na, bool star, int slot)>(nCols);
            var nonAggInfoList = new List<(int ci, int slot)>(nCols);
            int totalAggSlots = 0, totalNonAggSlots = 0;
            for (int i = 0; i < nCols; i++)
            {
                var ex = resultExprs[i].Expression;
                if (IsAggCall(ex))
                {
                    string fn = ex!.Name ?? "count";
                    bool star = fn.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                  && ex.Args?.Count == 1 && ex.Args[0].Kind == ExprKind.Star;
                    int na = star ? 0 : (ex.Args?.Count ?? 0);
                    aggInfoList.Add((i, fn, na, star, totalAggSlots));
                    totalAggSlots += na;
                }
                else
                {
                    nonAggInfoList.Add((i, totalNonAggSlots));
                    totalNonAggSlots++;
                }
            }
            var hiddenWrappedAggs = new List<(string fn, int nArgs, bool star, int argDataSlot, int hidReg, Expr aggExpr)>();
            var hiddenWrappedAggKeyMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var wrappedAggColSet = new HashSet<int>();
            int hiddenWrappedArgSlots = 0;

            var aggExprKeySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (ci, _, _, _, _) in aggInfoList)
                aggExprKeySet.Add(StatementSerializer.ExprToSql(resultExprs[ci].Expression));

            var nestedAggExprs = new List<Expr>();
            foreach (var (ciW, _) in nonAggInfoList)
            {
                nestedAggExprs.Clear();
                CollectAggCalls(resultExprs[ciW].Expression, nestedAggExprs);
                if (nestedAggExprs.Count == 0) continue;
                wrappedAggColSet.Add(ciW);
                foreach (var na in nestedAggExprs)
                {
                    string naKey = StatementSerializer.ExprToSql(na);
                    if (hiddenWrappedAggKeyMap.ContainsKey(naKey)) continue;
                    if (aggExprKeySet.Contains(naKey))
                    {
                        hiddenWrappedAggKeyMap[naKey] = -1;
                        continue;
                    }
                    string naFn = na.Name ?? "count";
                    bool naStar = naFn.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                  && na.Args?.Count == 1 && na.Args[0].Kind == ExprKind.Star;
                    int naArgs = naStar ? 0 : (na.Args?.Count ?? 0);
                    hiddenWrappedAggKeyMap[naKey] = hiddenWrappedAggs.Count;
                    hiddenWrappedAggs.Add((naFn, naArgs, naStar, hiddenWrappedArgSlots, 0, na));
                    hiddenWrappedArgSlots += naArgs;
                }
            }

            var groupKeyExprSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            if (hasGroupBy)
            {
                for (int k = 0; k < nGroupBy; k++)
                    groupKeyExprSlots[StatementSerializer.ExprToSql(sel.GroupBy![k])] = k;
            }

            var groupedStoredNonAggInfoList = new List<(int ci, int slot)>(nonAggInfoList.Count);
            var groupedNonAggGroupKeyMap = new Dictionary<int, int>();
            int totalStoredNonAggSlots = 0;
            foreach (var (ci, _) in nonAggInfoList)
            {
                var expr = resultExprs[ci].Expression;
                if (!wrappedAggColSet.Contains(ci)
                    && expr != null
                    && groupKeyExprSlots.TryGetValue(StatementSerializer.ExprToSql(expr), out int groupKeySlot))
                {
                    groupedNonAggGroupKeyMap[ci] = groupKeySlot;
                    continue;
                }

                groupedStoredNonAggInfoList.Add((ci, totalStoredNonAggSlots));
                totalStoredNonAggSlots++;
            }

            var groupKeyResultColumns = new int[nGroupBy];
            Array.Fill(groupKeyResultColumns, -1);
            foreach (var (ci, groupKeySlot) in groupedNonAggGroupKeyMap)
                if ((uint)groupKeySlot < (uint)groupKeyResultColumns.Length && groupKeyResultColumns[groupKeySlot] < 0)
                    groupKeyResultColumns[groupKeySlot] = ci;

            bool allGroupKeysProjected = true;
            for (int k = 0; k < groupKeyResultColumns.Length; k++)
                if (groupKeyResultColumns[k] < 0)
                {
                    allGroupKeysProjected = false;
                    break;
                }

            bool hasHiddenHavingAggs = false;
            if (sel.Having != null)
            {
                var havingAggExprsProbe = new List<Expr>();
                CollectAggCalls(sel.Having, havingAggExprsProbe);
                foreach (var aggExpr in havingAggExprsProbe)
                {
                    if (!aggExprKeySet.Contains(StatementSerializer.ExprToSql(aggExpr)))
                    {
                        hasHiddenHavingAggs = true;
                        break;
                    }
                }
            }

            var filterSlotMap = new Dictionary<int, int>();
            int totalFilterSlots = 0;
            foreach (var (ci, _, _, _, _) in aggInfoList)
                if (resultExprs[ci].Expression?.Filter != null)
                    filterSlotMap[ci] = totalFilterSlots++;

            int totalDataCols = totalAggSlots + totalStoredNonAggSlots + hiddenWrappedArgSlots + totalFilterSlots;
            int totalSorterCols = nGroupBy + totalDataCols;

            var joinOnCondsA = new Expr?[cursorMap.Count];
            var matchedRegsA = new int[cursorMap.Count];
            for (int i = 0; i < cursorMap.Count; i++) matchedRegsA[i] = -1;
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                var fi = sel.From[i];
                joinOnCondsA[i] = BuildJoinCondExpr(fi);
                if ((fi.Join & (JoinType.Left | JoinType.Full)) != 0)
                    matchedRegsA[i] = ctx.AllocTemp();
            }

            var rowidProbeExprA = new Expr?[cursorMap.Count];
            var indexProbeA = new IndexJoinProbe?[cursorMap.Count];
            var physicalJoinStrategiesA = selectPlan.JoinStrategies;
            var indexProbeRowidOnlyA = new bool[cursorMap.Count];
            var idxProbeCursorA = new int[cursorMap.Count];
            var idxProbeKeyRegA = new int[cursorMap.Count];
            var idxProbeKeyColsA = new int[cursorMap.Count];
            var innerIndexInfoA = new IndexInfo?[cursorMap.Count];
            var innerTableInfoA = new TableInfo?[cursorMap.Count];
            var innerIndexCoversJoinBodyA = new bool[cursorMap.Count];
            for (int i = 0; i < cursorMap.Count; i++) { idxProbeCursorA[i] = -1; idxProbeKeyRegA[i] = -1; idxProbeKeyColsA[i] = 1; }
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
                if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;
                TableInfo? innerTiA = null;
                int innerCurA = cursorMap[i].cursor;
                foreach (var (_, t, c) in ctx.Tables) if (c == innerCurA) { innerTiA = t; break; }
                innerTableInfoA[i] = innerTiA;

                var plannedJoinKindA = i < physicalJoinStrategiesA.Count
                    ? physicalJoinStrategiesA[i]
                    : PhysicalPlanKind.NestedLoopJoin;

                if (matchedRegsA[i] < 0 && plannedJoinKindA == PhysicalPlanKind.RowidLookupJoin)
                    rowidProbeExprA[i] = TryGetRowidJoinProbe(joinOnCondsA[i], innerCurA, innerTiA, ctx);

                if (rowidProbeExprA[i] == null && plannedJoinKindA == PhysicalPlanKind.IndexedJoin)
                {
                    indexProbeA[i] = TryGetIndexJoinProbe(joinOnCondsA[i], innerCurA, innerTiA, ctx, schema);
                    if (indexProbeA[i] != null &&
                        IndexProbeRefsPriorIndexProbe(indexProbeA[i]!.Value, i, cursorMap, indexProbeA, ctx))
                    {
                        indexProbeA[i] = null;
                    }
                    if (indexProbeA[i] != null && innerTiA != null)
                    {
                        innerIndexInfoA[i] = schema.FindIndex(indexProbeA[i]!.Value.IndexName);
                        innerTableInfoA[i] = innerTiA;
                    }
                }
            }

            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (indexProbeA[i] == null || indexProbeA[i]!.Value.Residual != null)
                    continue;
                if (InnerCursorRefsRequireOnlyRowid(sel, resultExprs, aggInfoList, nonAggInfoList,
                        cursorMap[i].cursor, ctx))
                    indexProbeRowidOnlyA[i] = true;
            }

            var hashJoinKeyA = new (Expr InnerKey, Expr OuterKey)?[cursorMap.Count];
            var hashJoinHtIdA = new int[cursorMap.Count];
            var hashJoinMatchTopA = new int[cursorMap.Count];
            var hashJoinMatchRegA = new int[cursorMap.Count];
            var hashJoinNoMatchLabelA = new int[cursorMap.Count];
            int nextHtIdA = 100;
            for (int i = 1; i < cursorMap.Count && i < sel.From.Count; i++)
            {
                if (i >= physicalJoinStrategiesA.Count || physicalJoinStrategiesA[i] != PhysicalPlanKind.HashJoin) continue;
                if (rowidProbeExprA[i] != null || indexProbeA[i] != null) continue;
                if (tvfJoinInfo.ContainsKey(cursorMap[i].cursor)) continue;
                if (rTreeCursors.ContainsKey(cursorMap[i].cursor)) continue;
                var hk = TryGetHashJoinKey(joinOnCondsA[i], cursorMap[i].cursor, ctx);
                if (hk != null && !ExprRefsPriorIndexProbe(hk.Value.OuterKey, i, cursorMap, indexProbeA, ctx))
                {
                    hashJoinKeyA[i] = hk;
                    hashJoinHtIdA[i] = nextHtIdA++;
                }
            }

            IndexInfo? streamingGroupByIndex = null;
            QueryPlan? streamingGroupByIndexPlan = null;
            int streamingGroupByKeyOffset = 0;
            bool isStreamingGroupBy = false;
            bool isEqualityPrefixStreamingGroupBy = false;
            bool isRowidStreamingGroupBy = false;
            if (hasGroupBy && (!requestedAggOrderBy || orderByMatchesGroupBy) && cursorMap.Count == 1 && sel.Where == null
                && hiddenWrappedAggs.Count == 0 && wrappedAggColSet.Count == 0
                && filterSlotMap.Count == 0 && nGroupBy > 0)
            {
                bool allGroupBySimple = sel.GroupBy!.All(g => g.Kind == ExprKind.Column && g.Name != null);
                if (allGroupBySimple)
                {
                    var gbCols = sel.GroupBy!.Select(g => g.Name!).ToList();
                    var (_, tInfo0, _) = ctx.Tables[0];
                    foreach (var idx in schema.IndexesForTable(tInfo0.Name))
                    {
                        if (idx.Columns.Count >= gbCols.Count && idx.Descending.Count >= gbCols.Count)
                        {
                            bool matches = true;
                            for (int i = 0; i < gbCols.Count; i++)
                            {
                                if (!string.Equals(idx.Columns[i], gbCols[i], StringComparison.OrdinalIgnoreCase))
                                { matches = false; break; }
                            }
                            if (matches) { streamingGroupByIndex = idx; isStreamingGroupBy = true; streamingGroupByKeyOffset = 0; break; }
                        }
                    }
                }
            }

            if (!isStreamingGroupBy &&
                hasGroupBy &&
                (!requestedAggOrderBy || orderByMatchesGroupBy) &&
                cursorMap.Count == 1 &&
                sel.Where != null &&
                hiddenWrappedAggs.Count == 0 &&
                wrappedAggColSet.Count == 0 &&
                filterSlotMap.Count == 0 &&
                nGroupBy > 0)
            {
                bool allGroupBySimple = sel.GroupBy!.All(g => g.Kind == ExprKind.Column && g.Name != null);
                if (allGroupBySimple)
                {
                    var tableEntry = ctx.Tables.Find(t => t.Cursor == cursorMap[0].cursor);
                    if (!string.IsNullOrEmpty(tableEntry.Alias) && tableEntry.Table != null)
                    {
                        var terms = CollectWhereTerms(sel.Where);
                        var qplan = SelectQueryPlan(terms, tableEntry.Alias, tableEntry.Table, schema);
                        if (qplan.Type == QueryPlan.PlanType.IndexEquality &&
                            qplan.IndexPrefixTerms is { Count: > 0 } &&
                            qplan.RemainingTerms.Count == 0)
                        {
                            var idx = schema.FindIndex(qplan.IndexName!);
                            int prefixCount = qplan.IndexPrefixTerms.Count;
                            if (idx != null && idx.Columns.Count >= prefixCount + nGroupBy)
                            {
                                bool matches = true;
                                for (int i = 0; i < nGroupBy; i++)
                                {
                                    if (!string.Equals(
                                            idx.Columns[prefixCount + i],
                                            sel.GroupBy![i].Name,
                                            StringComparison.OrdinalIgnoreCase))
                                    {
                                        matches = false;
                                        break;
                                    }
                                }

                                if (matches)
                                {
                                    streamingGroupByIndex = idx;
                                    streamingGroupByIndexPlan = qplan;
                                    streamingGroupByKeyOffset = prefixCount;
                                    isStreamingGroupBy = true;
                                    isEqualityPrefixStreamingGroupBy = true;
                                }
                            }
                        }
                    }
                }
            }

            if (!isStreamingGroupBy &&
                hasGroupBy &&
                (!requestedAggOrderBy || orderByMatchesGroupBy) &&
                cursorMap.Count == 1 &&
                hiddenWrappedAggs.Count == 0 &&
                wrappedAggColSet.Count == 0 &&
                filterSlotMap.Count == 0 &&
                !sel.Distinct &&
                nGroupBy == 1 &&
                sel.GroupBy![0].Kind == ExprKind.Column)
            {
                string? groupColumnName = sel.GroupBy[0].Name;
                if (groupColumnName != null)
                {
                    var tableEntry = ctx.Tables.Find(t => t.Cursor == cursorMap[0].cursor);
                    var pkColumn = tableEntry.Table?.FindColumn(groupColumnName);
                    if (pkColumn != null && IsIntegerPrimaryKey(pkColumn))
                    {
                        isStreamingGroupBy = true;
                        isRowidStreamingGroupBy = true;
                    }
                }
            }

            bool isOuterKeyStreamingGroupBy = false;
            if (hasGroupBy && cursorMap.Count == 2
                && hiddenWrappedAggs.Count == 0 && wrappedAggColSet.Count == 0
                && filterSlotMap.Count == 0 && nGroupBy > 0)
            {
                var outerTblEntry = ctx.Tables.Find(t => t.Cursor == cursorMap[0].cursor);
                if (outerTblEntry.Table != null)
                {
                    bool allGbOuter = true;
                    bool hasOuterPk = false;
                    for (int k = 0; k < nGroupBy && allGbOuter; k++)
                    {
                        var gbExpr = sel.GroupBy![k];
                        if (gbExpr.Kind != ExprKind.Column || gbExpr.Name == null)
                        { allGbOuter = false; break; }
                        var tblQual = gbExpr.TableName;
                        string outerRefName = outerTblEntry.Alias ?? outerTblEntry.Table.Name;
                        if (tblQual != null
                            && !string.Equals(tblQual, outerRefName, StringComparison.OrdinalIgnoreCase))
                        { allGbOuter = false; break; }
                        if (tblQual == null)
                        {
                            for (int ti2 = 1; ti2 < ctx.Tables.Count && allGbOuter; ti2++)
                                if (ctx.Tables[ti2].Table?.Columns.Any(c =>
                                        string.Equals(c.Name, gbExpr.Name,
                                            StringComparison.OrdinalIgnoreCase)) == true)
                                    allGbOuter = false;
                        }
                        var outerCol = outerTblEntry.Table.Columns.FirstOrDefault(c =>
                            string.Equals(c.Name, gbExpr.Name, StringComparison.OrdinalIgnoreCase));
                        if (outerCol != null && IsIntegerPrimaryKey(outerCol)) hasOuterPk = true;
                    }
                    isOuterKeyStreamingGroupBy = allGbOuter && hasOuterPk;
                }
            }

            bool isCoveringGroupBy = isStreamingGroupBy;
            if (isCoveringGroupBy)
            {
                foreach (var (_, _, na, star, _) in aggInfoList)
                    if (!(star || na == 0)) { isCoveringGroupBy = false; break; }
                if (isCoveringGroupBy)
                {
                    foreach (var (ci2c, _) in nonAggInfoList)
                    {
                        var e2c = resultExprs[ci2c].Expression;
                        if (e2c?.Kind != ExprKind.Column) { isCoveringGroupBy = false; break; }
                        bool found = false;
                        for (int k = 0; k < nGroupBy; k++)
                            if (string.Equals(sel.GroupBy![k].Name, e2c.Name, StringComparison.OrdinalIgnoreCase))
                            { found = true; break; }
                        if (!found) { isCoveringGroupBy = false; break; }
                    }
                }
            }
            if (isStreamingGroupBy && !isCoveringGroupBy)
            {
                if (!isRowidStreamingGroupBy && !isEqualityPrefixStreamingGroupBy)
                {
                    isStreamingGroupBy = false;
                    streamingGroupByIndex = null;
                }
            }

            bool canUseHashGroupByFastPath =
                hasGroupBy &&
                cursorMap.Count == 1 &&
                !isStreamingGroupBy &&
                hiddenWrappedAggs.Count == 0 &&
                wrappedAggColSet.Count == 0 &&
                filterSlotMap.Count == 0 &&
                !sel.Distinct &&
                groupedStoredNonAggInfoList.Count == 0 &&
                allGroupKeysProjected &&
                !hasHiddenHavingAggs;

            bool canUseHashGroupByJoinFastPath =
                hasGroupBy &&
                cursorMap.Count > 1 &&
                !isStreamingGroupBy &&
                !isOuterKeyStreamingGroupBy &&
                hiddenWrappedAggs.Count == 0 &&
                wrappedAggColSet.Count == 0 &&
                filterSlotMap.Count == 0 &&
                !sel.Distinct &&
                groupedStoredNonAggInfoList.Count == 0 &&
                allGroupKeysProjected &&
                !hasHiddenHavingAggs &&
                !sel.From.Any(fi => (fi.Join & JoinType.Full) != 0);

            if (isStreamingGroupBy && orderByMatchesGroupBy)
            {
                hasAggOrderBy = false;
                nAggOrderBy = 0;
            }

            if (hasAggOrderBy)
            {
                aggOutSorterCur = cursorCount++;
                b.AllocCursor(aggOutSorterCur + 1);
                var descFlagsOut = new int[nAggOrderBy];
                for (int k = 0; k < nAggOrderBy; k++)
                    descFlagsOut[k] = sel.OrderBy![k].Desc ? 1 : 0;

                b.AddOp4(Opcode.SorterOpen, aggOutSorterCur, nAggOrderBy, 0,
                         new P4Union { Ai = descFlagsOut }, P4Type.IntArray);
                if (sel.Limit is { Kind: ExprKind.Lit_Int, IntVal: > 0 } && sel.Offset == null && !sel.WithTies)
                {
                    var sortMeta = new SortMetadata
                    {
                        SorterCursor = aggOutSorterCur,
                        UseExternalSort = true,
                        Limit = (int)sel.Limit.IntVal,
                        SortColumnCount = nAggOrderBy,
                        SortDescending = descFlagsOut.Length > 0 && descFlagsOut[0] == 1
                    };
                    b.Vdbe.SortMetadata ??= new Dictionary<int, SortMetadata>();
                    b.Vdbe.SortMetadata[aggOutSorterCur] = sortMeta;
                }
                aggOutSortBase = ctx.AllocTemp(nAggOrderBy + nCols);
            }

            if (isStreamingGroupBy)
            {
                int gbScanCsr;
                if (isRowidStreamingGroupBy)
                {
                    gbScanCsr = cursorMap[0].cursor;
                }
                else
                {
                    gbScanCsr = cursorCount++;
                    b.AllocCursor(gbScanCsr + 1);
                    b.AddOp4Str(Opcode.OpenIndex, gbScanCsr, 0, 0, streamingGroupByIndex!.Name);
                }

                foreach (var (ci, fn, _, star, _) in aggInfoList)
                {
                    if (star && string.Equals(fn, "count", StringComparison.OrdinalIgnoreCase))
                        b.AddOp2(Opcode.Integer, 0, resultBase + ci);
                    else
                        b.AddOp2(Opcode.Null, 0, resultBase + ci);
                }

                int prevGbBase    = ctx.AllocTemp(nGroupBy);
                int curGbBase     = ctx.AllocTemp(nGroupBy);
                int firstRowFlagS = ctx.AllocTemp();
                for (int k = 0; k < nGroupBy; k++) b.AddOp2(Opcode.Null, 0, prevGbBase + k);
                b.AddOp2(Opcode.Integer, 1, firstRowFlagS);

                var havingMapS = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var havingExprMapS = new Dictionary<Expr, int>();
                foreach (var (ciH, _, _, _, _) in aggInfoList)
                {
                    AddHavingResultMapping(havingMapS, havingExprMapS, resultExprs[ciH].Expression, resultBase + ciH);
                    string? ha = resultExprs[ciH].Alias;
                    if (!string.IsNullOrEmpty(ha)) havingMapS[ha] = resultBase + ciH;
                }
                for (int k = 0; k < nGroupBy; k++)
                {
                    AddHavingResultMapping(havingMapS, havingExprMapS, sel.GroupBy![k], prevGbBase + k);
                    if (sel.GroupBy![k].Name != null) havingMapS[sel.GroupBy![k].Name!] = prevGbBase + k;
                }

                int gbEndLabel = b.MakeLabel();
                int gbScanEndLabel = b.MakeLabel();
                int? streamingPrefixStop = null;
                int streamingPrefixCols = 0;
                if (!isRowidStreamingGroupBy && streamingGroupByIndexPlan?.IndexPrefixTerms is { Count: > 0 } prefixTerms)
                {
                    streamingPrefixCols = prefixTerms.Count;
                    int prefixReg = ctx.AllocTemp(streamingPrefixCols);
                    for (int i = 0; i < prefixTerms.Count; i++)
                        ExprCompiler.Compile(prefixTerms[i].ValueExpr, prefixReg + i, ctx);
                    b.AddOp4Int(Opcode.SeekGE, gbScanCsr, gbScanEndLabel, prefixReg, streamingPrefixCols);
                    streamingPrefixStop = prefixReg;
                }
                else
                {
                    b.AddOp2(Opcode.Rewind, gbScanCsr, gbScanEndLabel);
                }

                int gbLoopTop = b.Vdbe.NOp;
                if (streamingPrefixStop.HasValue)
                    b.AddOp4Int(Opcode.IdxGT, gbScanCsr, gbScanEndLabel, streamingPrefixStop.Value, streamingPrefixCols);

                int gbSkipRowLabel = b.MakeLabel();
                bool streamingIndexCoversWhere = streamingGroupByIndexPlan != null &&
                    streamingGroupByIndexPlan.RemainingTerms.Count == 0;
                if (sel.Where != null && !streamingIndexCoversWhere)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(sel.Where, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, gbSkipRowLabel);
                }

                if (isCoveringGroupBy)
                {
                    for (int k = 0; k < nGroupBy; k++)
                        b.AddOp3(Opcode.Column, gbScanCsr, streamingGroupByKeyOffset + k, curGbBase + k);
                }
                else
                {
                    if (!isRowidStreamingGroupBy)
                    {
                        int gbRowidTmp = ctx.AllocTemp();
                        b.AddOp2(Opcode.IdxRowid, gbScanCsr, gbRowidTmp);
                        b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, gbEndLabel, gbRowidTmp);
                    }
                    for (int k = 0; k < nGroupBy; k++)
                        ExprCompiler.Compile(sel.GroupBy![k], curGbBase + k, ctx);
                }

                int gbAccLabel = b.MakeLabel();
                b.AddOp2(Opcode.If, firstRowFlagS, gbAccLabel);

                int gbChangedLabel = b.MakeLabel();
                for (int k = 0; k < nGroupBy; k++)
                    b.AddOp3(Opcode.Ne, curGbBase + k, gbChangedLabel, prevGbBase + k);
                b.AddOp2(Opcode.Goto, 0, gbAccLabel);

                b.ResolveLabel(gbChangedLabel);
                foreach (var (ci3, fn3, _, star3Final, _) in aggInfoList)
                {
                    if (!(star3Final && string.Equals(fn3, "count", StringComparison.OrdinalIgnoreCase)))
                        b.AddOp4Str(Opcode.AggFinal, resultBase + ci3, resultBase + ci3, 0, fn3);
                }
                EmitHavingAndResult(sel, resultBase, nCols, gbEndLabel, ctx, b, havingMapS,
                    -1, 0, -1, null, aggLimitReg, aggOffsetReg, havingExprMapS);
                foreach (var (ci3, fn3, _, star3, _) in aggInfoList)
                {
                    if (star3 && string.Equals(fn3, "count", StringComparison.OrdinalIgnoreCase))
                        b.AddOp2(Opcode.Integer, 0, resultBase + ci3);
                    else
                        b.AddOp2(Opcode.Null, 0, resultBase + ci3);
                }

                b.ResolveLabel(gbAccLabel);
                b.AddOp2(Opcode.Integer, 0, firstRowFlagS);
                for (int k = 0; k < nGroupBy; k++)
                    b.AddOp2(Opcode.SCopy, curGbBase + k, prevGbBase + k);
                if (isCoveringGroupBy)
                {
                    foreach (var (ci2, _) in nonAggInfoList)
                    {
                        var e2 = resultExprs[ci2].Expression;
                        int gbSlot = 0;
                        for (int k = 0; k < nGroupBy; k++)
                            if (string.Equals(sel.GroupBy![k].Name, e2?.Name, StringComparison.OrdinalIgnoreCase))
                            { gbSlot = k; break; }
                        b.AddOp2(Opcode.SCopy, curGbBase + gbSlot, resultBase + ci2);
                    }
                }
                else
                {
                    foreach (var (ci2, _) in nonAggInfoList)
                        ExprCompiler.Compile(resultExprs[ci2].Expression!, resultBase + ci2, ctx);
                }
                foreach (var (ci4, fn4, na4, star4, _) in aggInfoList)
                {
                    if (star4 && string.Equals(fn4, "count", StringComparison.OrdinalIgnoreCase))
                    {
                        b.AddOp2(Opcode.AddImm, resultBase + ci4, 1);
                        continue;
                    }

                    int actualNA = star4 ? 0 : na4;
                    if (actualNA > 0)
                    {
                        int argReg = ctx.AllocTemp(actualNA);
                        for (int j = 0; j < actualNA; j++)
                            ExprCompiler.Compile(resultExprs[ci4].Expression!.Args![j], argReg + j, ctx);
                        b.AddOp4Str(Opcode.AggStep, actualNA, argReg, resultBase + ci4, fn4);
                    }
                    else
                        b.AddOp4Str(Opcode.AggStep, 0, 0, resultBase + ci4, fn4);
                }
                b.ResolveLabel(gbSkipRowLabel);
                b.AddOp2(Opcode.Next, gbScanCsr, gbLoopTop);

                b.ResolveLabel(gbScanEndLabel);
                int afterFinalSL = b.MakeLabel();
                b.AddOp2(Opcode.If, firstRowFlagS, afterFinalSL);
                foreach (var (ci6, fn6, _, star6Final, _) in aggInfoList)
                {
                    if (!(star6Final && string.Equals(fn6, "count", StringComparison.OrdinalIgnoreCase)))
                        b.AddOp4Str(Opcode.AggFinal, resultBase + ci6, resultBase + ci6, 0, fn6);
                }
                EmitHavingAndResult(sel, resultBase, nCols, afterFinalSL, ctx, b, havingMapS,
                    -1, 0, -1, null, aggLimitReg, aggOffsetReg, havingExprMapS);
                b.ResolveLabel(afterFinalSL);
                b.ResolveLabel(gbEndLabel);
            }
            else if (canUseHashGroupByFastPath)
            {
                int groupAggStateId = cursorCount++;
                var groupAggSpec = BuildGroupAggSpec(groupAggStateId, nGroupBy, resultExprs,
                    aggInfoList, groupKeyResultColumns);

                b.AddOp4(Opcode.GroupAggOpen, groupAggStateId, 0, 0,
                    new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);

                int groupKeyBase = ctx.AllocTemp(nGroupBy);
                int groupArgBase = groupAggSpec.ArgSlotCount > 0 ? ctx.AllocTemp(groupAggSpec.ArgSlotCount) : 0;

                b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                int hashLoopTop = b.Vdbe.NOp;

                int hashSkipLabel = b.MakeLabel();
                if (sel.Where != null)
                {
                    int condReg = ctx.AllocTemp();
                    ExprCompiler.Compile(sel.Where, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, hashSkipLabel);
                }

                EmitGroupAggStep(sel, b, ctx, resultExprs, nGroupBy,
                    groupKeyBase, groupArgBase, groupAggStateId, groupAggSpec);
                b.ResolveLabel(hashSkipLabel);

                b.AddOp2(Opcode.Next, cursorMap[0].cursor, hashLoopTop);
                b.ResolveLabel(cursorMap[0].endLabel);

                var hashHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var hashHavingExprMap = new Dictionary<Expr, int>();
                foreach (var (ciH, _, _, _, _) in aggInfoList)
                {
                    AddHavingResultMapping(hashHavingMap, hashHavingExprMap, resultExprs[ciH].Expression, resultBase + ciH);
                    string? aggAlias = resultExprs[ciH].Alias;
                    if (!string.IsNullOrEmpty(aggAlias))
                        hashHavingMap[aggAlias] = resultBase + ciH;
                }
                for (int k = 0; k < nGroupBy; k++)
                {
                    int resultCol = groupKeyResultColumns[k];
                    if (resultCol < 0) continue;
                    AddHavingResultMapping(hashHavingMap, hashHavingExprMap, sel.GroupBy![k], resultBase + resultCol);
                    if (!string.IsNullOrEmpty(resultExprs[resultCol].Alias))
                        hashHavingMap[resultExprs[resultCol].Alias!] = resultBase + resultCol;
                    if (sel.GroupBy![k].Kind == ExprKind.Column && !string.IsNullOrEmpty(sel.GroupBy![k].Name))
                        hashHavingMap[sel.GroupBy![k].Name!] = resultBase + resultCol;
                }

                int hashEndLabel = b.MakeLabel();
                b.AddOp2(Opcode.GroupAggRewind, groupAggStateId, hashEndLabel);
                int hashReadTop = b.Vdbe.NOp;
                for (int i = 0; i < nCols; i++)
                    b.AddOp2(Opcode.Null, 0, resultBase + i);
                b.AddOp4(Opcode.GroupAggLoad, groupAggStateId, resultBase, 0,
                    new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
                EmitHavingAndResult(sel, resultBase, nCols, hashEndLabel, ctx, b, hashHavingMap,
                    aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy, aggLimitReg, aggOffsetReg, hashHavingExprMap);
                b.AddOp2(Opcode.GroupAggNext, groupAggStateId, hashReadTop);
                b.ResolveLabel(hashEndLabel);
            }
            else if (hasGroupBy)
            {
                bool useJoinHashAgg = canUseHashGroupByJoinFastPath;
                int groupAggStateId = -1;
                GroupAggSpec? groupAggSpec = null;
                int groupKeyBase = -1;
                int groupArgBase = -1;
                if (useJoinHashAgg)
                {
                    groupAggStateId = cursorCount++;
                    groupAggSpec = BuildGroupAggSpec(groupAggStateId, nGroupBy, resultExprs,
                        aggInfoList, groupKeyResultColumns);
                    groupKeyBase = ctx.AllocTemp(nGroupBy);
                    groupArgBase = groupAggSpec.ArgSlotCount > 0 ? ctx.AllocTemp(groupAggSpec.ArgSlotCount) : 0;
                }

                int groupSorterCur = -1;
                int grpSortBase = -1;
                if (!isOuterKeyStreamingGroupBy && !useJoinHashAgg)
                {
                    groupSorterCur = cursorCount++;
                    b.AllocCursor(groupSorterCur + 1);
                    b.AddOp4(Opcode.SorterOpen, groupSorterCur, nGroupBy, 0,
                             new P4Union { Ai = new int[nGroupBy] }, P4Type.IntArray);
                    grpSortBase = ctx.AllocTemp(Math.Max(totalSorterCols, 1));
                }

                var grpLoopTops = new List<int>();
                Expr? earlyWhereA = null;
                Expr? lateWhereA = sel.Where;
                if (sel.Where != null && cursorMap.Count > 1)
                    SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out earlyWhereA, out lateWhereA);

                QueryPlan? outerIndexPlanA = null;
                int outerIndexCursorA = -1;
                int outerIndexKeyRegA = -1;
                int outerIndexKeyColsA = 0;
                int outerIndexRowidRegA = -1;
                int outerInValueCursorA = -1;
                int outerInValueAdvanceLabelA = -1;
                int outerInValueLoopTopA = -1;
                IndexInfo? outerIndexInfoA = null;
                TableInfo? outerTableInfoA = null;
                bool outerIndexCoversJoinBodyA = false;
                Dictionary<(int Cursor, int Column), int>? outerCoveredColumnRegsA = null;
                QueryPlan? outerRowidPlanA = null;
                int outerRowidKeyRegA = -1;
                int outerRowidUpperRegA = -1;
                for (int i = 0; i < ctx.Tables.Count; i++)
                {
                    if (ctx.Tables[i].Cursor == cursorMap[0].cursor)
                    {
                        outerTableInfoA = ctx.Tables[i].Table;
                        break;
                    }
                }
                if (cursorMap.Count > 1 &&
                    matchedRegsA.All(r => r < 0) &&
                    TryPlanOuterIndexScan(earlyWhereA, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterIndexScanA))
                {
                    outerIndexPlanA = plannedOuterIndexScanA;
                    earlyWhereA = RemovePlannedAccessTerms(earlyWhereA, outerIndexPlanA);
                    outerIndexInfoA = schema.FindIndex(outerIndexPlanA.IndexName!);
                    for (int i = 0; i < ctx.Tables.Count; i++)
                    {
                        if (ctx.Tables[i].Cursor == cursorMap[0].cursor)
                        {
                            outerTableInfoA = ctx.Tables[i].Table;
                            break;
                        }
                    }
                    if (outerIndexInfoA != null &&
                        outerTableInfoA != null)
                    {
                        outerIndexCoversJoinBodyA = CanUseCoveredAggregateJoinScan(
                            outerIndexInfoA,
                            outerTableInfoA,
                            cursorMap[0].cursor,
                            earlyWhereA,
                            lateWhereA,
                            joinOnCondsA,
                            sel.OrderBy,
                            resultExprs,
                            sel,
                            ctx);
                    }

                    outerIndexCursorA = cursorCount++;
                    b.AllocCursor(outerIndexCursorA + 1);
                    b.AddOp4Str(Opcode.OpenIndex, outerIndexCursorA, 0, 0, outerIndexPlanA.IndexName!);

                    int prefixKeyColsA = outerIndexPlanA.IndexPrefixTerms?.Count ?? 0;
                    outerIndexKeyColsA = outerIndexPlanA.Type == QueryPlan.PlanType.IndexEquality && prefixKeyColsA > 0
                        ? prefixKeyColsA
                        : prefixKeyColsA + 1;
                    outerIndexKeyRegA = ctx.AllocTemp(Math.Max(outerIndexKeyColsA, 1));
                    outerIndexRowidRegA = ctx.AllocTemp();

                    if (outerIndexPlanA.Type == QueryPlan.PlanType.IndexMultiPoint)
                    {
                        outerInValueCursorA = cursorCount++;
                        b.AllocCursor(outerInValueCursorA + 1);
                        b.AddOp2(Opcode.OpenEphemeral, outerInValueCursorA, 0);

                        int valueRowidRegA = ctx.AllocTemp();
                        int valueRecordRegA = ctx.AllocTemp();
                        b.AddOp2(Opcode.Integer, 0, valueRowidRegA);
                        foreach (var valueExpr in outerIndexPlanA.InValues!)
                        {
                            ExprCompiler.Compile(valueExpr, outerIndexKeyRegA, ctx);
                            b.AddOp3(Opcode.MakeRecord, outerIndexKeyRegA, 1, valueRecordRegA);
                            b.AddOp2(Opcode.AddImm, valueRowidRegA, 1);
                            b.AddOp3(Opcode.Insert, outerInValueCursorA, valueRecordRegA, valueRowidRegA);
                        }
                    }
                }
                else if (cursorMap.Count > 1 &&
                    matchedRegsA.All(r => r < 0) &&
                    TryPlanOuterRowidScan(earlyWhereA, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterRowidScanA))
                {
                    outerRowidPlanA = plannedOuterRowidScanA;
                    earlyWhereA = RemovePlannedAccessTerms(earlyWhereA, outerRowidPlanA);
                    lateWhereA = RemovePlannedAccessTerms(lateWhereA, outerRowidPlanA);
                    outerRowidKeyRegA = ctx.AllocTemp();
                    if (outerRowidPlanA.Type == QueryPlan.PlanType.RowidRange && outerRowidPlanA.UpperBound != null)
                        outerRowidUpperRegA = ctx.AllocTemp();
                }

                if (cursorMap.Count == 2 &&
                    outerRowidPlanA != null &&
                    matchedRegsA.All(r => r < 0) &&
                    rowidProbeExprA[1] != null &&
                    indexProbeA[1] == null &&
                    !hasAggOrderBy &&
                    sel.OrderBy == null &&
                    TryGetFastRowidJoinGroupLabelCountSumColumns(
                        resultExprs,
                        sel.GroupBy,
                        rowidProbeExprA[1],
                        cursorMap[0].cursor,
                        outerTableInfoA,
                        cursorMap[1].cursor,
                        innerTableInfoA[1],
                        lateWhereA,
                        sel.Having,
                        aggInfoList,
                        nonAggInfoList.Count,
                        ctx,
                        out int fastGroupJoinColumn,
                        out int fastGroupSumColumn,
                        out int fastGroupLabelColumn))
                {
                    int lowerReg = -1;
                    int lowerStrict = 0;
                    int upperReg = -1;
                    int upperMode = 0;

                    if (outerRowidPlanA.Type == QueryPlan.PlanType.RowidEquality)
                    {
                        ExprCompiler.Compile(outerRowidPlanA.EqualityTerm!.Value.ValueExpr, outerRowidKeyRegA, ctx);
                        lowerReg = outerRowidKeyRegA;
                        upperReg = outerRowidKeyRegA;
                        upperMode = 2;
                    }
                    else
                    {
                        if (outerRowidPlanA.LowerBound != null)
                        {
                            ExprCompiler.Compile(outerRowidPlanA.LowerBound.Value.ValueExpr, outerRowidKeyRegA, ctx);
                            lowerReg = outerRowidKeyRegA;
                            lowerStrict = outerRowidPlanA.LowerOp == ">" ? 1 : 0;
                        }

                        if (outerRowidPlanA.UpperBound != null)
                        {
                            ExprCompiler.Compile(outerRowidPlanA.UpperBound.Value.ValueExpr, outerRowidUpperRegA, ctx);
                            upperReg = outerRowidUpperRegA;
                            upperMode = outerRowidPlanA.UpperOp == "<=" ? 2 : 1;
                        }
                    }

                    int fastGroupStateId = cursorCount++;
                    int useSmallInnerRowidSet = ShouldUseRowidPayloadCache(innerTableInfoA[1]) ? 1 : 0;
                    b.AddOp4(Opcode.RowidJoinGroupLabelCountSum, cursorMap[0].cursor, cursorMap[1].cursor, fastGroupStateId,
                        new P4Union
                        {
                            Ai = new[]
                            {
                                -1,
                                fastGroupLabelColumn,
                                fastGroupJoinColumn,
                                fastGroupSumColumn,
                                lowerReg,
                                lowerStrict,
                                upperReg,
                                upperMode,
                                useSmallInnerRowidSet
                            }
                        },
                        P4Type.IntArray);

                    int fastEndLabel = b.MakeLabel();
                    b.AddOp2(Opcode.RowidJoinGroupRewind, fastGroupStateId, fastEndLabel);
                    int fastLoopTop = b.Vdbe.NOp;
                    b.AddOp2(Opcode.RowidJoinGroupLoad, fastGroupStateId, resultBase);
                    b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                    b.AddOp2(Opcode.RowidJoinGroupNext, fastGroupStateId, fastLoopTop);
                    b.ResolveLabel(fastEndLabel);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(nCols);
                    for (int i = 0; i < nCols; i++)
                    {
                        string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                        b.SetColName(i, 0, cn);
                    }
                    return;
                }

                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (indexProbeA[i] == null || innerIndexInfoA[i] == null || innerTableInfoA[i] == null)
                        continue;
                    if (matchedRegsA[i] >= 0)
                        continue;

                    innerIndexCoversJoinBodyA[i] = CanUseCoveredAggregateJoinScan(
                        innerIndexInfoA[i]!,
                        innerTableInfoA[i]!,
                        cursorMap[i].cursor,
                        lateWhereA,
                        lateWhereA,
                        joinOnCondsA,
                        sel.OrderBy,
                        resultExprs,
                        sel,
                        ctx);
                }

                int grpSkipLabel = b.MakeLabel();
                if (useJoinHashAgg)
                {
                    b.AddOp4(Opcode.GroupAggOpen, groupAggStateId, 0, 0,
                        new P4Union { P = groupAggSpec }, P4Type.GroupAggSpec);
                }

                if (cursorMap.Count > 0)
                {
                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (indexProbeA[i] != null)
                        {
                            idxProbeCursorA[i] = cursorCount++;
                            b.AllocCursor(idxProbeCursorA[i] + 1);
                            b.AddOp4Str(Opcode.OpenIndex, idxProbeCursorA[i], 0, 0, indexProbeA[i]!.Value.IndexName);
                            idxProbeKeyColsA[i] = Math.Max(1, indexProbeA[i]!.Value.KeyColumnCount);
                            idxProbeKeyRegA[i] = ctx.AllocTemp(idxProbeKeyColsA[i]);
                        }
                    }

                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (hashJoinKeyA[i] == null) continue;
                        if (indexProbeA[i] != null || rowidProbeExprA[i] != null) continue;
                        var specA = new HashJoinSpec(cursorMap[i].cursor, 0, 0, hashJoinHtIdA[i]);
                        b.AddOp4(Opcode.BuildHashTable, 0, 0, 0, new P4Union { P = specA }, P4Type.HashTableSpec);
                        int endBuildLA = b.MakeLabel();
                        b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, endBuildLA);
                        int buildTopA = b.Vdbe.NOp;
                        int innerKeyRegA = ctx.AllocTemp();
                        ExprCompiler.Compile(hashJoinKeyA[i]!.Value.InnerKey, innerKeyRegA, ctx);
                        b.AddOp3(Opcode.AddRowToHashTable, hashJoinHtIdA[i], cursorMap[i].cursor, innerKeyRegA);
                        b.AddOp2(Opcode.Next, cursorMap[i].cursor, buildTopA);
                        b.ResolveLabel(endBuildLA);
                    }

                    if (outerIndexPlanA != null)
                    {
                        int prefixKeyColsA = outerIndexPlanA.IndexPrefixTerms?.Count ?? 0;
                        if (outerIndexPlanA.Type == QueryPlan.PlanType.IndexMultiPoint)
                        {
                            outerInValueAdvanceLabelA = b.MakeLabel();
                            b.AddOp2(Opcode.Rewind, outerInValueCursorA, cursorMap[0].endLabel);
                            outerInValueLoopTopA = b.Vdbe.NOp;
                            b.AddOp3(Opcode.Column, outerInValueCursorA, 0, outerIndexKeyRegA);
                            b.AddOp4Int(Opcode.SeekGE, outerIndexCursorA, outerInValueAdvanceLabelA, outerIndexKeyRegA, outerIndexKeyColsA);
                        }
                        else if (outerIndexPlanA.Type == QueryPlan.PlanType.IndexEquality)
                        {
                            if (prefixKeyColsA > 0)
                                CompileIndexPrefix(outerIndexPlanA, outerIndexKeyRegA, ctx);
                            else
                                ExprCompiler.Compile(outerIndexPlanA.EqualityTerm!.Value.ValueExpr, outerIndexKeyRegA, ctx);
                            b.AddOp4Int(Opcode.SeekGE, outerIndexCursorA, cursorMap[0].endLabel, outerIndexKeyRegA, outerIndexKeyColsA);
                        }
                        else if (outerIndexPlanA.Type == QueryPlan.PlanType.IndexIsNull)
                        {
                            b.AddOp2(Opcode.Null, 0, outerIndexKeyRegA);
                            b.AddOp2(Opcode.Rewind, outerIndexCursorA, cursorMap[0].endLabel);
                        }
                        else if (outerIndexPlanA.LowerBound != null)
                        {
                            CompileIndexPrefix(outerIndexPlanA, outerIndexKeyRegA, ctx);
                            ExprCompiler.Compile(outerIndexPlanA.LowerBound.Value.ValueExpr, outerIndexKeyRegA + prefixKeyColsA, ctx);
                            var seekOpA = outerIndexPlanA.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                            b.AddOp4Int(seekOpA, outerIndexCursorA, cursorMap[0].endLabel, outerIndexKeyRegA, outerIndexKeyColsA);
                        }
                        else if (prefixKeyColsA > 0)
                        {
                            CompileIndexPrefix(outerIndexPlanA, outerIndexKeyRegA, ctx);
                            b.AddOp4Int(Opcode.SeekGE, outerIndexCursorA, cursorMap[0].endLabel, outerIndexKeyRegA, prefixKeyColsA);
                        }
                        else
                        {
                            b.AddOp2(Opcode.Rewind, outerIndexCursorA, cursorMap[0].endLabel);
                        }
                    }
                    else if (outerRowidPlanA != null)
                    {
                        if (outerRowidPlanA.Type == QueryPlan.PlanType.RowidEquality)
                        {
                            ExprCompiler.Compile(outerRowidPlanA.EqualityTerm!.Value.ValueExpr, outerRowidKeyRegA, ctx);
                            b.AddOp2(Opcode.IsNull, outerRowidKeyRegA, cursorMap[0].endLabel);
                            b.AddOp4Int(Opcode.SeekGE, cursorMap[0].cursor, cursorMap[0].endLabel, outerRowidKeyRegA, 1);
                        }
                        else
                        {
                            if (outerRowidPlanA.LowerBound != null)
                            {
                                ExprCompiler.Compile(outerRowidPlanA.LowerBound.Value.ValueExpr, outerRowidKeyRegA, ctx);
                                b.AddOp2(Opcode.IsNull, outerRowidKeyRegA, cursorMap[0].endLabel);
                                var seekOpA = outerRowidPlanA.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                                b.AddOp4Int(seekOpA, cursorMap[0].cursor, cursorMap[0].endLabel, outerRowidKeyRegA, 1);
                            }
                            else
                            {
                                b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                            }

                            if (outerRowidPlanA.UpperBound != null)
                            {
                                ExprCompiler.Compile(outerRowidPlanA.UpperBound.Value.ValueExpr, outerRowidUpperRegA, ctx);
                                b.AddOp2(Opcode.IsNull, outerRowidUpperRegA, cursorMap[0].endLabel);
                            }
                        }
                    }
                    else
                    {
                        b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                    }
                    grpLoopTops.Add(b.Vdbe.NOp);
                    if (outerIndexPlanA != null)
                    {
                        int prefixKeyColsA = outerIndexPlanA.IndexPrefixTerms?.Count ?? 0;
                        if (outerIndexPlanA.Type == QueryPlan.PlanType.IndexEquality ||
                            outerIndexPlanA.Type == QueryPlan.PlanType.IndexIsNull ||
                            outerIndexPlanA.Type == QueryPlan.PlanType.IndexMultiPoint)
                        {
                            int exitLabelA = outerIndexPlanA.Type == QueryPlan.PlanType.IndexMultiPoint
                                ? outerInValueAdvanceLabelA
                                : cursorMap[0].endLabel;
                            b.AddOp4Int(Opcode.IdxGT, outerIndexCursorA, exitLabelA, outerIndexKeyRegA, outerIndexKeyColsA);
                        }
                        else if (outerIndexPlanA.UpperBound != null)
                        {
                            int upperKeyRegA = ctx.AllocTemp(outerIndexKeyColsA);
                            CompileIndexPrefix(outerIndexPlanA, upperKeyRegA, ctx);
                            ExprCompiler.Compile(outerIndexPlanA.UpperBound.Value.ValueExpr, upperKeyRegA + prefixKeyColsA, ctx);
                            var stopOpA = outerIndexPlanA.UpperOp == "<=" ? Opcode.IdxGT : Opcode.IdxGE;
                            b.AddOp4Int(stopOpA, outerIndexCursorA, cursorMap[0].endLabel, upperKeyRegA, outerIndexKeyColsA);
                        }
                        else if (prefixKeyColsA > 0)
                        {
                            int prefixStopKeyRegA = ctx.AllocTemp(prefixKeyColsA);
                            CompileIndexPrefix(outerIndexPlanA, prefixStopKeyRegA, ctx);
                            b.AddOp4Int(Opcode.IdxGT, outerIndexCursorA, cursorMap[0].endLabel, prefixStopKeyRegA, prefixKeyColsA);
                        }

                        b.AddOp2(Opcode.IdxRowid, outerIndexCursorA, outerIndexRowidRegA);
                        if (outerIndexCoversJoinBodyA && outerIndexInfoA != null && outerTableInfoA != null)
                        {
                            outerCoveredColumnRegsA = EmitCoveredIndexColumnCache(
                                outerIndexInfoA,
                                outerTableInfoA,
                                cursorMap[0].cursor,
                                outerIndexCursorA,
                                outerIndexRowidRegA,
                                ctx,
                                b);
                        }
                        else
                        {
                            b.AddOp3(Opcode.NotExists, cursorMap[0].cursor, grpSkipLabel, outerIndexRowidRegA);
                        }
                    }
                    else if (outerRowidPlanA != null)
                    {
                        int currentOuterRowidRegA = ctx.AllocTemp();
                        b.AddOp2(Opcode.Rowid, cursorMap[0].cursor, currentOuterRowidRegA);
                        outerCoveredColumnRegsA ??= new Dictionary<(int Cursor, int Column), int>(1);
                        SeedRowidColumnCache(outerCoveredColumnRegsA, outerTableInfoA, cursorMap[0].cursor, currentOuterRowidRegA);
                        if (outerRowidPlanA.Type == QueryPlan.PlanType.RowidEquality)
                        {
                            b.AddOp3(Opcode.Gt, currentOuterRowidRegA, cursorMap[0].endLabel, outerRowidKeyRegA);
                        }
                        else if (outerRowidPlanA.UpperBound != null)
                        {
                            var stopOpA = outerRowidPlanA.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                            b.AddOp3(stopOpA, currentOuterRowidRegA, cursorMap[0].endLabel, outerRowidUpperRegA);
                        }
                    }
                    if (isOuterKeyStreamingGroupBy)
                        foreach (var (ci0, _, _, _, _) in aggInfoList)
                            b.AddOp2(Opcode.Null, 0, resultBase + ci0);
                    if (earlyWhereA != null)
                    {
                        int earlyCondR = ctx.AllocTemp();
                        if (outerCoveredColumnRegsA != null)
                            ExprCompiler.CompileWithColumnCache(earlyWhereA, earlyCondR, ctx, outerCoveredColumnRegsA);
                        else
                            ExprCompiler.Compile(earlyWhereA, earlyCondR, ctx);
                        b.AddOp2(Opcode.IfNot, earlyCondR, grpSkipLabel);
                    }
                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 0, matchedRegsA[i]);
                        if (tvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvfJG))
                        {
                            for (int ai = 0; ai < tvfJG.args.Count; ai++)
                                ExprCompiler.Compile(tvfJG.args[ai], tvfJG.argReg + ai, ctx);
                            if (tvfJG.args.Count == 0) b.AddOp2(Opcode.Null, 0, tvfJG.argReg);
                            b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvfJG.argReg, tvfJG.args.Count, tvfJG.funcName);
                        }
                        if (rowidProbeExprA[i] != null)
                        {
                            grpLoopTops.Add(-1);
                        }
                        else if (indexProbeA[i] != null)
                        {
                            CompileIndexProbeKey(indexProbeA[i]!.Value, idxProbeKeyRegA[i], ctx, outerCoveredColumnRegsA);
                            if (matchedRegsA[i] >= 0)
                                for (int keyCol = 0; keyCol < idxProbeKeyColsA[i]; keyCol++)
                                    b.AddOp2(Opcode.IsNull, idxProbeKeyRegA[i] + keyCol, cursorMap[i].endLabel);
                            b.AddOp4Int(Opcode.SeekGE, idxProbeCursorA[i], cursorMap[i].endLabel, idxProbeKeyRegA[i], idxProbeKeyColsA[i]);
                            grpLoopTops.Add(b.Vdbe.NOp);
                        }
                        else if (hashJoinKeyA[i] != null)
                        {
                            hashJoinMatchRegA[i] = ctx.AllocTemp();
                            int probeKeyRegA = ctx.AllocTemp();
                            if (outerCoveredColumnRegsA != null)
                                ExprCompiler.CompileWithColumnCache(hashJoinKeyA[i]!.Value.OuterKey, probeKeyRegA, ctx, outerCoveredColumnRegsA);
                            else
                                ExprCompiler.Compile(hashJoinKeyA[i]!.Value.OuterKey, probeKeyRegA, ctx);
                            b.AddOp3(Opcode.ProbeHashTable, hashJoinHtIdA[i], probeKeyRegA, hashJoinMatchRegA[i]);
                            if (matchedRegsA[i] >= 0)
                            {
                                hashJoinNoMatchLabelA[i] = b.MakeLabel();
                                b.AddOp2(Opcode.IfNot, hashJoinMatchRegA[i], hashJoinNoMatchLabelA[i]);
                            }
                            else
                            {
                                b.AddOp2(Opcode.IfNot, hashJoinMatchRegA[i], cursorMap[i].endLabel);
                            }
                            grpLoopTops.Add(-2);
                        }
                        else
                        {
                            b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                            grpLoopTops.Add(b.Vdbe.NOp);
                        }
                    }
                }

                Dictionary<(int Cursor, int Column), int>? aggregateJoinColumnRegs = outerCoveredColumnRegsA;

                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (joinOnCondsA[i] == null)
                    {
                        if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    if (rowidProbeExprA[i] != null)
                    {
                        int rowidR = ctx.AllocTemp();
                        if (outerCoveredColumnRegsA != null)
                            ExprCompiler.CompileWithColumnCache(rowidProbeExprA[i]!, rowidR, ctx, outerCoveredColumnRegsA);
                        else
                            ExprCompiler.Compile(rowidProbeExprA[i]!, rowidR, ctx);
                        b.AddOp2(Opcode.MustBeInt, rowidR, grpSkipLabel);
                        int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, grpSkipLabel, rowidR);
                        if (InnerCursorUnusedAfterPlanning(lateWhereA, sel.GroupBy, sel.Having, sel.OrderBy,
                                resultExprs, aggInfoList, nonAggInfoList, cursorMap[i].cursor, ctx))
                            b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
                        else
                            b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfoA[i]);
                        continue;
                    }
                    if (indexProbeA[i] != null)
                    {
                        b.AddOp4Int(Opcode.IdxGT, idxProbeCursorA[i], cursorMap[i].endLabel, idxProbeKeyRegA[i], idxProbeKeyColsA[i]);
                        if (innerIndexCoversJoinBodyA[i] && innerIndexInfoA[i] != null && innerTableInfoA[i] != null)
                        {
                            var requiredInnerColumnsA = CollectReferencedTableColumnsForCache(
                                innerTableInfoA[i]!,
                                cursorMap[i].cursor,
                                ctx,
                                IndexProbeCacheExpressions(resultExprs, sel.OrderBy, lateWhereA, indexProbeA[i]!.Value.Residual, sel.Having, joinOnCondsA, i, sel.GroupBy));
                            int rowidR3 = -1;
                            if (CoveredCacheNeedsRowid(innerTableInfoA[i]!, requiredInnerColumnsA))
                            {
                                rowidR3 = ctx.AllocTemp();
                                b.AddOp2(Opcode.IdxRowid, idxProbeCursorA[i], rowidR3);
                            }
                            var innerCoveredRegsA = EmitCoveredIndexColumnCache(
                                innerIndexInfoA[i]!,
                                innerTableInfoA[i]!,
                                cursorMap[i].cursor,
                                idxProbeCursorA[i],
                                rowidR3,
                                ctx,
                                b,
                                requiredInnerColumnsA);
                            if (aggregateJoinColumnRegs == null)
                                aggregateJoinColumnRegs = innerCoveredRegsA;
                            else
                                foreach (var kv in innerCoveredRegsA)
                                    aggregateJoinColumnRegs[kv.Key] = kv.Value;
                        }
                        else if (!indexProbeRowidOnlyA[i])
                        {
                            int rowidR3 = ctx.AllocTemp();
                            b.AddOp2(Opcode.IdxRowid, idxProbeCursorA[i], rowidR3);
                            int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, grpSkipLabel, rowidR3);
                            b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfoA[i], innerIndexInfoA[i]);
                            if (innerIndexInfoA[i] != null && innerTableInfoA[i] != null)
                            {
                                var requiredInnerColumnsA = CollectReferencedTableColumnsForCache(
                                    innerTableInfoA[i]!,
                                    cursorMap[i].cursor,
                                    ctx,
                                    IndexProbeCacheExpressions(resultExprs, sel.OrderBy, lateWhereA, indexProbeA[i]!.Value.Residual, sel.Having, joinOnCondsA, i, sel.GroupBy));
                                var partialInnerRegsA = EmitCoveredIndexColumnCache(
                                    innerIndexInfoA[i]!,
                                    innerTableInfoA[i]!,
                                    cursorMap[i].cursor,
                                    idxProbeCursorA[i],
                                    rowidR3,
                                    ctx,
                                    b,
                                    requiredInnerColumnsA);
                                if (partialInnerRegsA.Count > 0)
                                {
                                    if (aggregateJoinColumnRegs == null)
                                        aggregateJoinColumnRegs = partialInnerRegsA;
                                    else
                                        foreach (var kv in partialInnerRegsA)
                                            aggregateJoinColumnRegs[kv.Key] = kv.Value;
                                }
                            }
                        }
                        if (indexProbeA[i]!.Value.Residual != null)
                        {
                            int cRr = ctx.AllocTemp();
                            if (aggregateJoinColumnRegs != null)
                                ExprCompiler.CompileWithColumnCache(indexProbeA[i]!.Value.Residual!, cRr, ctx, aggregateJoinColumnRegs);
                            else
                                ExprCompiler.Compile(indexProbeA[i]!.Value.Residual!, cRr, ctx);
                            b.AddOp2(Opcode.IfNot, cRr, grpSkipLabel);
                        }
                        if (matchedRegsA[i] >= 0)
                            b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    if (hashJoinKeyA[i] != null)
                    {
                        hashJoinMatchTopA[i] = b.Vdbe.NOp;
                        int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, grpSkipLabel, hashJoinMatchRegA[i]);
                        b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfoA[i]);
                        if (joinOnCondsA[i] != null)
                        {
                            int condRHA = ctx.AllocTemp();
                            if (aggregateJoinColumnRegs != null)
                                ExprCompiler.CompileWithColumnCache(joinOnCondsA[i]!, condRHA, ctx, aggregateJoinColumnRegs);
                            else
                                ExprCompiler.Compile(joinOnCondsA[i]!, condRHA, ctx);
                            b.AddOp2(Opcode.IfNot, condRHA, grpSkipLabel);
                        }
                        if (matchedRegsA[i] >= 0)
                            b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    int cR = ctx.AllocTemp();
                    if (aggregateJoinColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(joinOnCondsA[i]!, cR, ctx, aggregateJoinColumnRegs);
                    else
                        ExprCompiler.Compile(joinOnCondsA[i]!, cR, ctx);
                    b.AddOp2(Opcode.IfNot, cR, grpSkipLabel);
                    if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                }

                if (lateWhereA != null)
                {
                    int cR = ctx.AllocTemp();
                    if (aggregateJoinColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(lateWhereA, cR, ctx, aggregateJoinColumnRegs);
                    else
                        ExprCompiler.Compile(lateWhereA, cR, ctx);
                    b.AddOp2(Opcode.IfNot, cR, grpSkipLabel);
                }

                if (isOuterKeyStreamingGroupBy)
                {
                    foreach (var (ci, fn, na, star, _) in aggInfoList)
                    {
                        int actualNA = star ? 0 : na;
                        if (actualNA > 0)
                        {
                            int argR = ctx.AllocTemp(actualNA);
                            for (int j = 0; j < actualNA; j++)
                            {
                                var argExpr = resultExprs[ci].Expression!.Args![j];
                                if (indexProbeRowidOnlyA[1] && TryCompileIndexProbeRowidArg(argExpr, cursorMap[1].cursor,
                                        idxProbeCursorA[1], argR + j, ctx, b))
                                    continue;
                                if (aggregateJoinColumnRegs != null)
                                    ExprCompiler.CompileWithColumnCache(argExpr, argR + j, ctx, aggregateJoinColumnRegs);
                                else
                                    ExprCompiler.Compile(argExpr, argR + j, ctx);
                            }
                            b.AddOp4Str(Opcode.AggStep, actualNA, argR, resultBase + ci, fn);
                        }
                        else
                            b.AddOp4Str(Opcode.AggStep, 0, 0, resultBase + ci, fn);
                    }
                }
                else if (useJoinHashAgg)
                {
                    EmitGroupAggStep(sel, b, ctx, resultExprs, nGroupBy,
                        groupKeyBase, groupArgBase, groupAggStateId, groupAggSpec!, aggregateJoinColumnRegs);
                }
                else
                {
                    for (int k = 0; k < nGroupBy; k++)
                    {
                        if (aggregateJoinColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(sel.GroupBy![k], grpSortBase + k, ctx, aggregateJoinColumnRegs);
                        else
                            ExprCompiler.Compile(sel.GroupBy![k], grpSortBase + k, ctx);
                    }
                    foreach (var (ci, fn, na, star, slot) in aggInfoList)
                    {
                        int actualNA = star ? 0 : na;
                        for (int j = 0; j < actualNA; j++)
                        {
                            if (aggregateJoinColumnRegs != null)
                                ExprCompiler.CompileWithColumnCache(resultExprs[ci].Expression!.Args![j],
                                    grpSortBase + nGroupBy + slot + j, ctx, aggregateJoinColumnRegs);
                            else
                                ExprCompiler.Compile(resultExprs[ci].Expression!.Args![j],
                                    grpSortBase + nGroupBy + slot + j, ctx);
                        }
                    }
                    foreach (var (ci2, slot2) in groupedStoredNonAggInfoList)
                    {
                        if (aggregateJoinColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(resultExprs[ci2].Expression!,
                                grpSortBase + nGroupBy + totalAggSlots + slot2, ctx, aggregateJoinColumnRegs);
                        else
                            ExprCompiler.Compile(resultExprs[ci2].Expression!,
                                grpSortBase + nGroupBy + totalAggSlots + slot2, ctx);
                    }

                    foreach (var (wfnPh1, wNAPh1, wStarPh1, wArgSlotPh1, _, wAggExprPh1) in hiddenWrappedAggs)
                    {
                        if (!wStarPh1 && wAggExprPh1.Args != null)
                            for (int j = 0; j < wNAPh1 && j < wAggExprPh1.Args.Count; j++)
                            {
                                if (aggregateJoinColumnRegs != null)
                                    ExprCompiler.CompileWithColumnCache(wAggExprPh1.Args[j],
                                        grpSortBase + nGroupBy + totalAggSlots + totalStoredNonAggSlots + wArgSlotPh1 + j, ctx, aggregateJoinColumnRegs);
                                else
                                    ExprCompiler.Compile(wAggExprPh1.Args[j],
                                        grpSortBase + nGroupBy + totalAggSlots + totalStoredNonAggSlots + wArgSlotPh1 + j, ctx);
                            }
                    }

                    int filterBaseOffset = nGroupBy + totalAggSlots + totalStoredNonAggSlots + hiddenWrappedArgSlots;
                    foreach (var (ciF, fSlotF) in filterSlotMap)
                    {
                        if (aggregateJoinColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(resultExprs[ciF].Expression!.Filter!,
                                grpSortBase + filterBaseOffset + fSlotF, ctx, aggregateJoinColumnRegs);
                        else
                            ExprCompiler.Compile(resultExprs[ciF].Expression!.Filter!,
                                grpSortBase + filterBaseOffset + fSlotF, ctx);
                    }

                    b.AddOp3(Opcode.SorterInsert, groupSorterCur, grpSortBase, totalSorterCols);
                }
                b.ResolveLabel(grpSkipLabel);

                for (int i = cursorMap.Count - 1; i >= 0; i--)
                {
                    var (cur, endLbl) = cursorMap[i];
                    if (i > 0 && grpLoopTops[i] == -2)
                    {
                        b.AddOp2(Opcode.NextHashMatch, hashJoinHtIdA[i], hashJoinMatchRegA[i]);
                        b.AddOp2(Opcode.If, hashJoinMatchRegA[i], hashJoinMatchTopA[i]);
                        if (matchedRegsA[i] >= 0)
                        {
                            if (!isOuterKeyStreamingGroupBy)
                            {
                                int afterNullLHA = b.MakeLabel();
                                b.AddOp2(Opcode.If, matchedRegsA[i], afterNullLHA);
                                b.ResolveLabel(hashJoinNoMatchLabelA[i]);
                                b.AddOp2(Opcode.NullRow, cur, 0);
                                if (lateWhereA != null)
                                {
                                    int nullCondR = ctx.AllocTemp();
                                    ExprCompiler.Compile(lateWhereA, nullCondR, ctx);
                                    b.AddOp2(Opcode.IfNot, nullCondR, afterNullLHA);
                                }
                                if (useJoinHashAgg)
                                {
                                    EmitGroupAggStep(sel, b, ctx, resultExprs, nGroupBy,
                                        groupKeyBase, groupArgBase, groupAggStateId, groupAggSpec!);
                                }
                                else
                                {
                                    for (int k = 0; k < nGroupBy; k++)
                                        ExprCompiler.Compile(sel.GroupBy![k], grpSortBase + k, ctx);
                                    foreach (var (ci, fn, na, star, slot) in aggInfoList)
                                    {
                                        int actualNA = star ? 0 : na;
                                        for (int j = 0; j < actualNA; j++)
                                            ExprCompiler.Compile(resultExprs[ci].Expression!.Args![j],
                                                                 grpSortBase + nGroupBy + slot + j, ctx);
                                    }
                                    foreach (var (ci2, slot2) in groupedStoredNonAggInfoList)
                                        ExprCompiler.Compile(resultExprs[ci2].Expression!,
                                                             grpSortBase + nGroupBy + totalAggSlots + slot2, ctx);
                                    foreach (var (wfnPh1, wNAPh1, wStarPh1, wArgSlotPh1, _, wAggExprPh1) in hiddenWrappedAggs)
                                    {
                                        if (!wStarPh1 && wAggExprPh1.Args != null)
                                            for (int j = 0; j < wNAPh1 && j < wAggExprPh1.Args.Count; j++)
                                                ExprCompiler.Compile(wAggExprPh1.Args[j],
                                                    grpSortBase + nGroupBy + totalAggSlots + totalStoredNonAggSlots + wArgSlotPh1 + j, ctx);
                                    }
                                    int filterBaseOffsetHA = nGroupBy + totalAggSlots + totalStoredNonAggSlots + hiddenWrappedArgSlots;
                                    foreach (var (ciF, fSlotF) in filterSlotMap)
                                        ExprCompiler.Compile(resultExprs[ciF].Expression!.Filter!,
                                            grpSortBase + filterBaseOffsetHA + fSlotF, ctx);
                                    b.AddOp3(Opcode.SorterInsert, groupSorterCur, grpSortBase, totalSorterCols);
                                }
                                b.ResolveLabel(afterNullLHA);
                            }
                            else
                                b.ResolveLabel(hashJoinNoMatchLabelA[i]); // OKS: no action; accumulators stay null
                        }
                        b.ResolveLabel(endLbl);
                        continue;
                    }
                    if (i > 0 && grpLoopTops[i] == -1)
                    {
                        b.ResolveLabel(endLbl);
                        continue;
                    }
                    int nextCursorG = i == 0 && outerIndexPlanA != null
                        ? outerIndexCursorA
                        : (i > 0 && indexProbeA[i] != null) ? idxProbeCursorA[i] : cur;
                    if (isOuterKeyStreamingGroupBy && i == 0)
                    {
                        var oksHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                        var oksHavingExprMap = new Dictionary<Expr, int>();
                        foreach (var (ciH, _, _, _, _) in aggInfoList)
                        {
                            AddHavingResultMapping(oksHavingMap, oksHavingExprMap, resultExprs[ciH].Expression, resultBase + ciH);
                            string? hAlias = resultExprs[ciH].Alias;
                            if (!string.IsNullOrEmpty(hAlias)) oksHavingMap[hAlias] = resultBase + ciH;
                        }

                        if (matchedRegsA[1] >= 0)
                        {
                            int afterNullOKS = b.MakeLabel();
                            b.AddOp2(Opcode.If, matchedRegsA[1], afterNullOKS);
                            foreach (var (ci, fn, na, star, _) in aggInfoList)
                                if (star || na == 0)
                                    b.AddOp4Str(Opcode.AggStep, 0, 0, resultBase + ci, fn);
                            b.ResolveLabel(afterNullOKS);
                        }

                        foreach (var (ci, fn, _, _, _) in aggInfoList)
                            b.AddOp4Str(Opcode.AggFinal, resultBase + ci, resultBase + ci, 0, fn);
                        foreach (var (ci2, _) in nonAggInfoList)
                        {
                            if (aggregateJoinColumnRegs != null)
                                ExprCompiler.CompileWithColumnCache(resultExprs[ci2].Expression!, resultBase + ci2, ctx, aggregateJoinColumnRegs);
                            else
                                ExprCompiler.Compile(resultExprs[ci2].Expression!, resultBase + ci2, ctx);
                        }
                        EmitHavingAndResult(sel, resultBase, nCols, endLbl, ctx, b, oksHavingMap,
                            aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy, aggLimitReg, aggOffsetReg, oksHavingExprMap);
                    }
                    b.AddOp2(Opcode.Next, nextCursorG, grpLoopTops[i]);
                    if (i == 0 && outerInValueCursorA >= 0)
                    {
                        b.ResolveLabel(outerInValueAdvanceLabelA);
                        b.AddOp2(Opcode.Next, outerInValueCursorA, outerInValueLoopTopA);
                    }
                    b.ResolveLabel(endLbl);

                    if (i > 0 && matchedRegsA[i] >= 0 && !isOuterKeyStreamingGroupBy)
                    {
                        int afterNullL = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegsA[i], afterNullL);
                        b.AddOp2(Opcode.NullRow, cur, 0);
                        if (lateWhereA != null)
                        {
                            int nullCondR = ctx.AllocTemp();
                            ExprCompiler.Compile(lateWhereA, nullCondR, ctx);
                            b.AddOp2(Opcode.IfNot, nullCondR, afterNullL);
                        }
                        if (useJoinHashAgg)
                        {
                            EmitGroupAggStep(sel, b, ctx, resultExprs, nGroupBy,
                                groupKeyBase, groupArgBase, groupAggStateId, groupAggSpec!);
                        }
                        else
                        {
                            for (int k = 0; k < nGroupBy; k++)
                                ExprCompiler.Compile(sel.GroupBy![k], grpSortBase + k, ctx);
                            foreach (var (ci, fn, na, star, slot) in aggInfoList)
                            {
                                int actualNA = star ? 0 : na;
                                for (int j = 0; j < actualNA; j++)
                                    ExprCompiler.Compile(resultExprs[ci].Expression!.Args![j],
                                                         grpSortBase + nGroupBy + slot + j, ctx);
                            }
                            foreach (var (ci2, slot2) in groupedStoredNonAggInfoList)
                                ExprCompiler.Compile(resultExprs[ci2].Expression!,
                                                     grpSortBase + nGroupBy + totalAggSlots + slot2, ctx);
                            foreach (var (wfnPh1, wNAPh1, wStarPh1, wArgSlotPh1, _, wAggExprPh1) in hiddenWrappedAggs)
                            {
                                if (!wStarPh1 && wAggExprPh1.Args != null)
                                    for (int j = 0; j < wNAPh1 && j < wAggExprPh1.Args.Count; j++)
                                        ExprCompiler.Compile(wAggExprPh1.Args[j],
                                            grpSortBase + nGroupBy + totalAggSlots + totalStoredNonAggSlots + wArgSlotPh1 + j, ctx);
                            }
                            int filterBaseOffsetN = nGroupBy + totalAggSlots + totalStoredNonAggSlots + hiddenWrappedArgSlots;
                            foreach (var (ciF, fSlotF) in filterSlotMap)
                                ExprCompiler.Compile(resultExprs[ciF].Expression!.Filter!,
                                    grpSortBase + filterBaseOffsetN + fSlotF, ctx);
                            b.AddOp3(Opcode.SorterInsert, groupSorterCur, grpSortBase, totalSorterCols);
                        }
                        b.ResolveLabel(afterNullL);
                    }
                }

                if (useJoinHashAgg)
                {
                    var hashHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var hashHavingExprMap = new Dictionary<Expr, int>();
                    foreach (var (ciH, _, _, _, _) in aggInfoList)
                    {
                        AddHavingResultMapping(hashHavingMap, hashHavingExprMap, resultExprs[ciH].Expression, resultBase + ciH);
                        string? aggAlias = resultExprs[ciH].Alias;
                        if (!string.IsNullOrEmpty(aggAlias))
                            hashHavingMap[aggAlias] = resultBase + ciH;
                    }
                    for (int k = 0; k < nGroupBy; k++)
                    {
                        int resultCol = groupKeyResultColumns[k];
                        if (resultCol < 0) continue;
                        AddHavingResultMapping(hashHavingMap, hashHavingExprMap, sel.GroupBy![k], resultBase + resultCol);
                        if (!string.IsNullOrEmpty(resultExprs[resultCol].Alias))
                            hashHavingMap[resultExprs[resultCol].Alias!] = resultBase + resultCol;
                        if (sel.GroupBy![k].Kind == ExprKind.Column && !string.IsNullOrEmpty(sel.GroupBy![k].Name))
                            hashHavingMap[sel.GroupBy![k].Name!] = resultBase + resultCol;
                    }

                    EmitGroupAggResults(sel, resultBase, nCols, groupAggStateId, ctx, b, groupAggSpec!,
                        hashHavingMap, aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy,
                        aggLimitReg, aggOffsetReg, hashHavingExprMap);
                }

                if (!isOuterKeyStreamingGroupBy && !useJoinHashAgg)
                {
                b.AddOp1(Opcode.SorterSort, groupSorterCur);
                int grpEndLabel = b.MakeLabel();
                b.AddOp2(Opcode.Rewind, groupSorterCur, grpEndLabel);

                int prevKeyBase = ctx.AllocTemp(nGroupBy);
                int curKeyBase = ctx.AllocTemp(nGroupBy);
                int firstRowFlagReg = ctx.AllocTemp();
                int dataRegBase = ctx.AllocTemp(Math.Max(totalDataCols, 1));
                for (int k = 0; k < nGroupBy; k++) b.AddOp2(Opcode.Null, 0, prevKeyBase + k);
                b.AddOp2(Opcode.Integer, 1, firstRowFlagReg);


                for (int h = 0; h < hiddenWrappedAggs.Count; h++)
                {
                    int hr = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, hr);
                    var (fn, nA, star, argSlot, _, aggExpr) = hiddenWrappedAggs[h];
                    hiddenWrappedAggs[h] = (fn, nA, star, argSlot, hr, aggExpr);
                }

                var havingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                var havingExprMap = new Dictionary<Expr, int>();
                foreach (var (ciH, _, _, _, _) in aggInfoList)
                {
                    AddHavingResultMapping(havingMap, havingExprMap, resultExprs[ciH].Expression, resultBase + ciH);

                    string? alias2 = resultExprs[ciH].Alias;
                    if (!string.IsNullOrEmpty(alias2))
                        havingMap[alias2] = resultBase + ciH;
                }
                for (int k = 0; k < nGroupBy; k++)
                {
                    AddHavingResultMapping(havingMap, havingExprMap, sel.GroupBy![k], prevKeyBase + k);
                }


                foreach (var (fn, nA, star, argSlot, hidReg, aggExpr) in hiddenWrappedAggs)
                {
                    AddHavingResultMapping(havingMap, havingExprMap, aggExpr, hidReg);
                }

                foreach (var (naKey, idx) in hiddenWrappedAggKeyMap)
                {
                    if (idx != -1) continue;
                    foreach (var (ci, _, _, _, _) in aggInfoList)
                    {
                        if (string.Equals(StatementSerializer.ExprToSql(resultExprs[ci].Expression), naKey, StringComparison.OrdinalIgnoreCase))
                        {
                            havingMap[naKey] = resultBase + ci;
                            break;
                        }
                    }
                }

                foreach (var (ci2, _) in nonAggInfoList)
                {
                    if (!wrappedAggColSet.Contains(ci2)) continue;
                    string? wAlias = resultExprs[ci2].Alias;
                    if (!string.IsNullOrEmpty(wAlias))
                        havingMap[wAlias] = resultBase + ci2;
                }

                var hiddenHavingAggs = new List<(string fn, int hidReg)>();
                if (sel.Having != null)
                {
                    var havingAggExprs = new List<Expr>();
                    CollectAggCalls(sel.Having, havingAggExprs);
                    var inSelectKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var (ci, _, _, _, _) in aggInfoList)
                        inSelectKeys.Add(StatementSerializer.ExprToSql(resultExprs[ci].Expression));
                    foreach (var aggExpr in havingAggExprs)
                    {
                        string hKey = StatementSerializer.ExprToSql(aggExpr);
                        if (!inSelectKeys.Contains(hKey))
                        {
                            string hFn = aggExpr.Name ?? "count";
                            bool hStar = hFn.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                           && aggExpr.Args?.Count == 1
                                           && aggExpr.Args[0].Kind == ExprKind.Star;
                            if (hStar)
                            {
                                int hidReg = ctx.AllocTemp();
                                b.AddOp2(Opcode.Null, 0, hidReg);
                                havingMap[hKey] = hidReg;
                                havingExprMap[aggExpr] = hidReg;
                                hiddenHavingAggs.Add((hFn, hidReg));
                            }
                        }
                    }
                }

                int grpReadTop = b.Vdbe.NOp;
                b.AddOp3(Opcode.SorterKeys, groupSorterCur, curKeyBase, nGroupBy);

                int grpAccLabel = b.MakeLabel();

                b.AddOp2(Opcode.If, firstRowFlagReg, grpAccLabel);

                int grpChangedLabel = b.MakeLabel();
                for (int k = 0; k < nGroupBy; k++)
                    b.AddOp3(Opcode.Ne, curKeyBase + k, grpChangedLabel, prevKeyBase + k);
                b.AddOp2(Opcode.Goto, 0, grpAccLabel);

                b.ResolveLabel(grpChangedLabel);
                foreach (var (ci3, fn3, _, _, _) in aggInfoList)
                    b.AddOp4Str(Opcode.AggFinal, resultBase + ci3, resultBase + ci3, 0, fn3);
                foreach (var (hfn3, hReg3) in hiddenHavingAggs)
                    b.AddOp4Str(Opcode.AggFinal, hReg3, hReg3, 0, hfn3);

                foreach (var (wfn, _, _, _, wHidReg, wAggExpr) in hiddenWrappedAggs)
                    b.AddOp4Str(Opcode.AggFinal, wHidReg, wHidReg, 0, wfn);
                if (wrappedAggColSet.Count > 0)
                {
                    var savedMap = ctx.HavingResultMap;
                    var savedExprMap = ctx.HavingResultExprMap;
                    ctx.HavingResultMap = havingMap;
                    ctx.HavingResultExprMap = havingExprMap;
                    foreach (var (ci2w, _) in nonAggInfoList)
                        if (wrappedAggColSet.Contains(ci2w))
                            ExprCompiler.Compile(resultExprs[ci2w].Expression!, resultBase + ci2w, ctx);
                    ctx.HavingResultMap = savedMap;
                    ctx.HavingResultExprMap = savedExprMap;
                }
                EmitHavingAndResult(sel, resultBase, nCols, grpEndLabel, ctx, b, havingMap,
                    aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy, aggLimitReg, aggOffsetReg, havingExprMap);

                for (int i = 0; i < nCols; i++) b.AddOp2(Opcode.Null, 0, resultBase + i);

                b.ResolveLabel(grpAccLabel);
                b.AddOp2(Opcode.Integer, 0, firstRowFlagReg);
                for (int k = 0; k < nGroupBy; k++)
                    b.AddOp2(Opcode.SCopy, curKeyBase + k, prevKeyBase + k);
                if (totalDataCols > 0)
                    b.AddOp3(Opcode.SorterData, groupSorterCur, dataRegBase, totalDataCols);
                foreach (var (ci4, fn4, na4, star4, slot4) in aggInfoList)
                {
                    int actualNA = star4 ? 0 : na4;
                    int? fSkip = null;
                    if (filterSlotMap.TryGetValue(ci4, out int fSlot4))
                    {

                        int fBoolReg = dataRegBase + totalAggSlots + totalStoredNonAggSlots + hiddenWrappedArgSlots + fSlot4;
                        fSkip = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, fBoolReg, fSkip.Value);
                    }
                    b.AddOp4Str(Opcode.AggStep, actualNA,
                                 actualNA > 0 ? dataRegBase + slot4 : 0,
                                 resultBase + ci4, fn4);
                    if (fSkip.HasValue) b.ResolveLabel(fSkip.Value);
                }
                foreach (var (ci5, slot5) in groupedStoredNonAggInfoList)
                    b.AddOp2(Opcode.SCopy,
                              dataRegBase + totalAggSlots + slot5, resultBase + ci5);
                foreach (var (ci5g, groupKeySlot) in groupedNonAggGroupKeyMap)
                    b.AddOp2(Opcode.SCopy, curKeyBase + groupKeySlot, resultBase + ci5g);

                foreach (var (hfnA, hRegA) in hiddenHavingAggs)
                    b.AddOp4Str(Opcode.AggStep, 0, 0, hRegA, hfnA);

                foreach (var (wfnS, wNA, wStar, wArgSlot, wHidRegS, _) in hiddenWrappedAggs)
                {
                    int dataArgBase = wStar ? 0 : (dataRegBase + totalAggSlots + totalStoredNonAggSlots + wArgSlot);
                    b.AddOp4Str(Opcode.AggStep, wNA, dataArgBase, wHidRegS, wfnS);
                }

                b.AddOp2(Opcode.SorterNext, groupSorterCur, grpReadTop);

                foreach (var (ci6, fn6, _, _, _) in aggInfoList)
                    b.AddOp4Str(Opcode.AggFinal, resultBase + ci6, resultBase + ci6, 0, fn6);
                foreach (var (hfn6, hReg6) in hiddenHavingAggs)
                    b.AddOp4Str(Opcode.AggFinal, hReg6, hReg6, 0, hfn6);

                foreach (var (wfn6, _, _, _, wHidReg6, _) in hiddenWrappedAggs)
                    b.AddOp4Str(Opcode.AggFinal, wHidReg6, wHidReg6, 0, wfn6);
                if (wrappedAggColSet.Count > 0)
                {
                    var savedMap6 = ctx.HavingResultMap;
                    var savedExprMap6 = ctx.HavingResultExprMap;
                    ctx.HavingResultMap = havingMap;
                    ctx.HavingResultExprMap = havingExprMap;
                    foreach (var (ci2w6, _) in nonAggInfoList)
                        if (wrappedAggColSet.Contains(ci2w6))
                            ExprCompiler.Compile(resultExprs[ci2w6].Expression!, resultBase + ci2w6, ctx);
                    ctx.HavingResultMap = savedMap6;
                    ctx.HavingResultExprMap = savedExprMap6;
                }
                EmitHavingAndResult(sel, resultBase, nCols, grpEndLabel, ctx, b, havingMap,
                    aggOutSorterCur, nAggOrderBy, aggOutSortBase, sel.OrderBy, aggLimitReg, aggOffsetReg, havingExprMap);
                b.ResolveLabel(grpEndLabel);
                } // end if (!isOuterKeyStreamingGroupBy) — sort phase
            }
            else
            {

                var noGrpHidRegs = new int[hiddenWrappedAggs.Count];
                for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
                {
                    noGrpHidRegs[wh] = ctx.AllocTemp();
                    b.AddOp2(Opcode.Null, 0, noGrpHidRegs[wh]);
                }

                Expr? earlyWhereA = null;
                Expr? splitLateWhereA = sel.Where;
                Expr? lateWhereA = sel.Where;
                if (sel.Where != null && cursorMap.Count > 1)
                    SplitWhereForCursor(sel.Where, cursorMap[0].cursor, ctx, out earlyWhereA, out splitLateWhereA);

                QueryPlan? outerRowidPlanA = null;
                int outerRowidKeyRegA = -1;
                int outerRowidUpperRegA = -1;
                TableInfo? outerTableInfoNoGrpA = null;
                Dictionary<(int Cursor, int Column), int>? noGrpJoinColumnRegs = null;
                for (int i = 0; i < ctx.Tables.Count; i++)
                {
                    if (ctx.Tables[i].Cursor == cursorMap[0].cursor)
                    {
                        outerTableInfoNoGrpA = ctx.Tables[i].Table;
                        break;
                    }
                }
                if (cursorMap.Count > 1 &&
                    matchedRegsA.All(r => r < 0) &&
                    TryPlanOuterRowidScan(earlyWhereA, ctx, schema, caseSensitiveLike, cursorMap[0].cursor, out var plannedOuterRowidScanA))
                {
                    outerRowidPlanA = plannedOuterRowidScanA;
                    earlyWhereA = RemovePlannedAccessTerms(earlyWhereA, outerRowidPlanA);
                    lateWhereA = RemovePlannedAccessTerms(splitLateWhereA, outerRowidPlanA);
                    outerRowidKeyRegA = ctx.AllocTemp();
                    if (outerRowidPlanA.Type == QueryPlan.PlanType.RowidRange && outerRowidPlanA.UpperBound != null)
                        outerRowidUpperRegA = ctx.AllocTemp();
                }

                if (cursorMap.Count == 2 &&
                    outerRowidPlanA != null &&
                    matchedRegsA.All(r => r < 0) &&
                    rowidProbeExprA[1] != null &&
                    indexProbeA[1] == null &&
                    !hasAggOrderBy &&
                    hiddenWrappedAggs.Count == 0 &&
                    TryGetFastRowidJoinSumColumns(
                        resultExprs,
                        rowidProbeExprA[1],
                        cursorMap[0].cursor,
                        outerTableInfoNoGrpA,
                        cursorMap[1].cursor,
                        lateWhereA,
                        sel.Having,
                        aggInfoList,
                        nonAggInfoList.Count,
                        ctx,
                        out int fastJoinColumn,
                        out int fastSumColumn) &&
                    InnerCursorUnusedAfterPlanning(lateWhereA, sel.GroupBy, sel.Having, sel.OrderBy,
                        resultExprs, aggInfoList, nonAggInfoList, cursorMap[1].cursor, ctx))
                {
                    int lowerReg = -1;
                    int lowerStrict = 0;
                    int upperReg = -1;
                    int upperMode = 0;

                    if (outerRowidPlanA.Type == QueryPlan.PlanType.RowidEquality)
                    {
                        ExprCompiler.Compile(outerRowidPlanA.EqualityTerm!.Value.ValueExpr, outerRowidKeyRegA, ctx);
                        lowerReg = outerRowidKeyRegA;
                        upperReg = outerRowidKeyRegA;
                        upperMode = 2;
                    }
                    else
                    {
                        if (outerRowidPlanA.LowerBound != null)
                        {
                            ExprCompiler.Compile(outerRowidPlanA.LowerBound.Value.ValueExpr, outerRowidKeyRegA, ctx);
                            lowerReg = outerRowidKeyRegA;
                            lowerStrict = outerRowidPlanA.LowerOp == ">" ? 1 : 0;
                        }

                        if (outerRowidPlanA.UpperBound != null)
                        {
                            ExprCompiler.Compile(outerRowidPlanA.UpperBound.Value.ValueExpr, outerRowidUpperRegA, ctx);
                            upperReg = outerRowidUpperRegA;
                            upperMode = outerRowidPlanA.UpperOp == "<=" ? 2 : 1;
                        }
                    }

                    int useSmallInnerRowidSet = ShouldUseRowidPayloadCache(innerTableInfoA[1]) ? 1 : 0;
                    b.AddOp4(Opcode.RowidJoinSum, cursorMap[0].cursor, cursorMap[1].cursor, resultBase,
                        new P4Union { Ai = new[] { fastJoinColumn, fastSumColumn, lowerReg, lowerStrict, upperReg, upperMode, useSmallInnerRowidSet } },
                        P4Type.IntArray);
                    b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                    b.AddOp0(Opcode.Halt);
                    b.SetNumCols(nCols);
                    for (int i = 0; i < nCols; i++)
                    {
                        string cn = resultExprs[i].Alias ?? ExprToName(resultExprs[i].Expression) ?? $"col{i}";
                        b.SetColName(i, 0, cn);
                    }
                    return;
                }

                var loopTops = new List<int>();
                if (cursorMap.Count > 0)
                {
                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (indexProbeA[i] != null)
                        {
                            idxProbeCursorA[i] = cursorCount++;
                            b.AllocCursor(idxProbeCursorA[i] + 1);
                            b.AddOp4Str(Opcode.OpenIndex, idxProbeCursorA[i], 0, 0, indexProbeA[i]!.Value.IndexName);
                            idxProbeKeyColsA[i] = Math.Max(1, indexProbeA[i]!.Value.KeyColumnCount);
                            idxProbeKeyRegA[i] = ctx.AllocTemp(idxProbeKeyColsA[i]);
                        }
                    }
                    if (outerRowidPlanA != null)
                    {
                        if (outerRowidPlanA.Type == QueryPlan.PlanType.RowidEquality)
                        {
                            ExprCompiler.Compile(outerRowidPlanA.EqualityTerm!.Value.ValueExpr, outerRowidKeyRegA, ctx);
                            b.AddOp2(Opcode.IsNull, outerRowidKeyRegA, cursorMap[0].endLabel);
                            b.AddOp4Int(Opcode.SeekGE, cursorMap[0].cursor, cursorMap[0].endLabel, outerRowidKeyRegA, 1);
                        }
                        else
                        {
                            if (outerRowidPlanA.LowerBound != null)
                            {
                                ExprCompiler.Compile(outerRowidPlanA.LowerBound.Value.ValueExpr, outerRowidKeyRegA, ctx);
                                b.AddOp2(Opcode.IsNull, outerRowidKeyRegA, cursorMap[0].endLabel);
                                var seekOpA = outerRowidPlanA.LowerOp == ">=" ? Opcode.SeekGE : Opcode.SeekGT;
                                b.AddOp4Int(seekOpA, cursorMap[0].cursor, cursorMap[0].endLabel, outerRowidKeyRegA, 1);
                            }
                            else
                            {
                                b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                            }

                            if (outerRowidPlanA.UpperBound != null)
                            {
                                ExprCompiler.Compile(outerRowidPlanA.UpperBound.Value.ValueExpr, outerRowidUpperRegA, ctx);
                                b.AddOp2(Opcode.IsNull, outerRowidUpperRegA, cursorMap[0].endLabel);
                            }
                        }
                    }
                    else
                    {
                        b.AddOp2(Opcode.Rewind, cursorMap[0].cursor, cursorMap[0].endLabel);
                    }
                    loopTops.Add(b.Vdbe.NOp);
                    if (outerRowidPlanA != null)
                    {
                        int currentOuterRowidRegA = ctx.AllocTemp();
                        b.AddOp2(Opcode.Rowid, cursorMap[0].cursor, currentOuterRowidRegA);
                        noGrpJoinColumnRegs ??= new Dictionary<(int Cursor, int Column), int>(1);
                        SeedRowidColumnCache(noGrpJoinColumnRegs, outerTableInfoNoGrpA, cursorMap[0].cursor, currentOuterRowidRegA);
                        if (outerRowidPlanA.Type == QueryPlan.PlanType.RowidEquality)
                        {
                            b.AddOp3(Opcode.Gt, currentOuterRowidRegA, cursorMap[0].endLabel, outerRowidKeyRegA);
                        }
                        else if (outerRowidPlanA.UpperBound != null)
                        {
                            var stopOpA = outerRowidPlanA.UpperOp == "<=" ? Opcode.Gt : Opcode.Ge;
                            b.AddOp3(stopOpA, currentOuterRowidRegA, cursorMap[0].endLabel, outerRowidUpperRegA);
                        }
                    }
                    for (int i = 1; i < cursorMap.Count; i++)
                    {
                        if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 0, matchedRegsA[i]);
                        if (tvfJoinInfo.TryGetValue(cursorMap[i].cursor, out var tvfJN))
                        {
                            for (int ai = 0; ai < tvfJN.args.Count; ai++)
                                ExprCompiler.Compile(tvfJN.args[ai], tvfJN.argReg + ai, ctx);
                            if (tvfJN.args.Count == 0) b.AddOp2(Opcode.Null, 0, tvfJN.argReg);
                            b.AddOp4Str(Opcode.TvfOpen, cursorMap[i].cursor, tvfJN.argReg, tvfJN.args.Count, tvfJN.funcName);
                        }
                        if (rowidProbeExprA[i] != null)
                        {
                            loopTops.Add(-1);
                        }
                        else if (indexProbeA[i] != null)
                        {
                            CompileIndexProbeKey(indexProbeA[i]!.Value, idxProbeKeyRegA[i], ctx, noGrpJoinColumnRegs);
                            if (matchedRegsA[i] >= 0)
                                for (int keyCol = 0; keyCol < idxProbeKeyColsA[i]; keyCol++)
                                    b.AddOp2(Opcode.IsNull, idxProbeKeyRegA[i] + keyCol, cursorMap[i].endLabel);
                            b.AddOp4Int(Opcode.SeekGE, idxProbeCursorA[i], cursorMap[i].endLabel, idxProbeKeyRegA[i], idxProbeKeyColsA[i]);
                            loopTops.Add(b.Vdbe.NOp);
                        }
                        else
                        {
                            b.AddOp2(Opcode.Rewind, cursorMap[i].cursor, cursorMap[i].endLabel);
                            loopTops.Add(b.Vdbe.NOp);
                        }
                    }
                }

                int skipLabel = b.MakeLabel();
                for (int i = 1; i < cursorMap.Count; i++)
                {
                    if (joinOnCondsA[i] == null)
                    {
                        if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    if (rowidProbeExprA[i] != null)
                    {
                        int rowidR = ctx.AllocTemp();
                        if (noGrpJoinColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(rowidProbeExprA[i]!, rowidR, ctx, noGrpJoinColumnRegs);
                        else
                            ExprCompiler.Compile(rowidProbeExprA[i]!, rowidR, ctx);
                        b.AddOp2(Opcode.MustBeInt, rowidR, skipLabel);
                        int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidR);
                        if (InnerCursorUnusedAfterPlanning(lateWhereA, sel.GroupBy, sel.Having, sel.OrderBy,
                                resultExprs, aggInfoList, nonAggInfoList, cursorMap[i].cursor, ctx))
                            b.Vdbe.AOp[notExistsOp].P5 = NotExistsExistsOnly;
                        else
                            b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfoA[i]);
                        continue;
                    }
                    if (indexProbeA[i] != null)
                    {
                        b.AddOp4Int(Opcode.IdxGT, idxProbeCursorA[i], cursorMap[i].endLabel, idxProbeKeyRegA[i], idxProbeKeyColsA[i]);
                        int rowidR4 = ctx.AllocTemp();
                        b.AddOp2(Opcode.IdxRowid, idxProbeCursorA[i], rowidR4);
                        int notExistsOp = b.AddOp3(Opcode.NotExists, cursorMap[i].cursor, skipLabel, rowidR4);
                        b.Vdbe.AOp[notExistsOp].P5 = RowidPayloadCacheMode(innerTableInfoA[i], innerIndexInfoA[i]);
                        if (indexProbeA[i]!.Value.Residual != null)
                        {
                            int cRr = ctx.AllocTemp();
                            if (noGrpJoinColumnRegs != null)
                                ExprCompiler.CompileWithColumnCache(indexProbeA[i]!.Value.Residual!, cRr, ctx, noGrpJoinColumnRegs);
                            else
                                ExprCompiler.Compile(indexProbeA[i]!.Value.Residual!, cRr, ctx);
                            b.AddOp2(Opcode.IfNot, cRr, skipLabel);
                        }
                        if (matchedRegsA[i] >= 0)
                            b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                        continue;
                    }
                    int condR = ctx.AllocTemp();
                    if (noGrpJoinColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(joinOnCondsA[i]!, condR, ctx, noGrpJoinColumnRegs);
                    else
                        ExprCompiler.Compile(joinOnCondsA[i]!, condR, ctx);
                    b.AddOp2(Opcode.IfNot, condR, skipLabel);
                    if (matchedRegsA[i] >= 0) b.AddOp2(Opcode.Integer, 1, matchedRegsA[i]);
                }

                if (lateWhereA != null)
                {
                    int condReg = ctx.AllocTemp();
                    if (noGrpJoinColumnRegs != null)
                        ExprCompiler.CompileWithColumnCache(lateWhereA, condReg, ctx, noGrpJoinColumnRegs);
                    else
                        ExprCompiler.Compile(lateWhereA, condReg, ctx);
                    b.AddOp2(Opcode.IfNot, condReg, skipLabel);
                }

                for (int i = 0; i < nCols; i++)
                {
                    var expr = resultExprs[i].Expression;
                    if (IsAggCall(expr))
                    {
                        string funcName = expr!.Name ?? "count";
                        bool isCountStar = funcName.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                             && expr.Args?.Count == 1
                                             && expr.Args[0].Kind == ExprKind.Star;
                        int nArgs = isCountStar ? 0 : (expr.Args?.Count ?? 0);
                        int argBase = nArgs > 0 ? ctx.AllocTemp(nArgs) : 0;
                        for (int j = 0; j < nArgs; j++)
                        {
                            if (noGrpJoinColumnRegs != null)
                                ExprCompiler.CompileWithColumnCache(expr.Args![j], argBase + j, ctx, noGrpJoinColumnRegs);
                            else
                                ExprCompiler.Compile(expr.Args![j], argBase + j, ctx);
                        }
                        int? filterSkip = null;
                        if (expr.Filter != null)
                        {
                            int filterReg = ctx.AllocTemp();
                            if (noGrpJoinColumnRegs != null)
                                ExprCompiler.CompileWithColumnCache(expr.Filter, filterReg, ctx, noGrpJoinColumnRegs);
                            else
                                ExprCompiler.Compile(expr.Filter, filterReg, ctx);
                            filterSkip = b.MakeLabel();
                            b.AddOp2(Opcode.IfNot, filterReg, filterSkip.Value);
                        }
                        b.AddOp4Str(Opcode.AggStep, nArgs, argBase, resultBase + i, funcName);
                        if (filterSkip.HasValue) b.ResolveLabel(filterSkip.Value);
                    }
                    else if (wrappedAggColSet.Contains(i))
                    {

                    }
                    else
                    {
                        if (noGrpJoinColumnRegs != null)
                            ExprCompiler.CompileWithColumnCache(expr!, resultBase + i, ctx, noGrpJoinColumnRegs);
                        else
                            ExprCompiler.Compile(expr!, resultBase + i, ctx);
                    }
                }

                for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
                {
                    var (wfn, wNA, wStar, _, _, wAggExpr) = hiddenWrappedAggs[wh];
                    int argReg = wStar ? 0 : ctx.AllocTemp(Math.Max(wNA, 1));
                    if (!wStar && wAggExpr.Args != null)
                        for (int j = 0; j < wNA && j < wAggExpr.Args.Count; j++)
                        {
                            if (noGrpJoinColumnRegs != null)
                                ExprCompiler.CompileWithColumnCache(wAggExpr.Args[j], argReg + j, ctx, noGrpJoinColumnRegs);
                            else
                                ExprCompiler.Compile(wAggExpr.Args[j], argReg + j, ctx);
                        }
                    b.AddOp4Str(Opcode.AggStep, wNA, argReg, noGrpHidRegs[wh], wfn);
                }

                b.ResolveLabel(skipLabel);

                for (int i = cursorMap.Count - 1; i >= 0; i--)
                {
                    var (cursor, endLabel) = cursorMap[i];
                    if (i > 0 && loopTops[i] < 0)
                    {
                        b.ResolveLabel(endLabel);
                        continue;
                    }
                    int nextCursorN = (i > 0 && indexProbeA[i] != null) ? idxProbeCursorA[i] : cursor;
                    b.AddOp2(Opcode.Next, nextCursorN, loopTops[i]);
                    b.ResolveLabel(endLabel);

                    if (i > 0 && matchedRegsA[i] >= 0)
                    {
                        int afterNullLA = b.MakeLabel();
                        b.AddOp2(Opcode.If, matchedRegsA[i], afterNullLA);
                        b.AddOp2(Opcode.NullRow, cursor, 0);
                        for (int ci3 = 0; ci3 < nCols; ci3++)
                        {
                            var expr3 = resultExprs[ci3].Expression;
                            if (!IsAggCall(expr3)) continue;
                            string fn3 = expr3!.Name ?? "count";
                            bool isStar3 = fn3.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                           && expr3.Args?.Count == 1
                                           && expr3.Args[0].Kind == ExprKind.Star;
                            int nArgs3 = isStar3 ? 0 : (expr3.Args?.Count ?? 0);
                            int argBase3 = nArgs3 > 0 ? ctx.AllocTemp(nArgs3) : 0;
                            for (int j3 = 0; j3 < nArgs3; j3++)
                                ExprCompiler.Compile(expr3.Args![j3], argBase3 + j3, ctx);
                            b.AddOp4Str(Opcode.AggStep, nArgs3, argBase3, resultBase + ci3, fn3);
                        }
                        b.ResolveLabel(afterNullLA);
                    }
                }

                for (int i = 1; i < cursorMap.Count; i++)
                {
                    var fi2 = sel.From[i];
                    if ((fi2.Join & JoinType.Full) == 0) continue;

                    int leftCursorA = cursorMap[i - 1].cursor;
                    int rightCursorA = cursorMap[i].cursor;

                    int fojEndA = b.MakeLabel();
                    int fojTopA = b.MakeLabel();
                    int fojAEndA = b.MakeLabel();
                    int fojATopA = b.MakeLabel();
                    int fojFoundA = ctx.AllocTemp();
                    int fojSkipA = b.MakeLabel();

                    b.AddOp2(Opcode.Rewind, rightCursorA, fojEndA);
                    b.ResolveLabel(fojTopA);

                    b.AddOp2(Opcode.Integer, 0, fojFoundA);
                    b.AddOp2(Opcode.Rewind, leftCursorA, fojAEndA);
                    b.ResolveLabel(fojATopA);
                    if (joinOnCondsA[i] != null)
                    {
                        int onRA = ctx.AllocTemp();
                        ExprCompiler.Compile(joinOnCondsA[i]!, onRA, ctx);
                        int skipAMatchA = b.MakeLabel();
                        b.AddOp2(Opcode.IfNot, onRA, skipAMatchA);
                        b.AddOp2(Opcode.Integer, 1, fojFoundA);
                        b.AddOp2(Opcode.Goto, 0, fojAEndA);
                        b.ResolveLabel(skipAMatchA);
                    }
                    else
                    {
                        b.AddOp2(Opcode.Integer, 1, fojFoundA);
                        b.AddOp2(Opcode.Goto, 0, fojAEndA);
                    }
                    b.AddOp2(Opcode.Next, leftCursorA, fojATopA);
                    b.ResolveLabel(fojAEndA);

                    b.AddOp2(Opcode.If, fojFoundA, fojSkipA);

                    b.AddOp2(Opcode.NullRow, leftCursorA, 0);

                    for (int ci2 = 0; ci2 < nCols; ci2++)
                    {
                        var expr2 = resultExprs[ci2].Expression;
                        if (IsAggCall(expr2))
                        {
                            string fn2 = expr2!.Name ?? "count";
                            bool isStar2 = fn2.Equals("COUNT", StringComparison.OrdinalIgnoreCase)
                                           && expr2.Args?.Count == 1
                                           && expr2.Args[0].Kind == ExprKind.Star;
                            int nArgs2 = isStar2 ? 0 : (expr2.Args?.Count ?? 0);
                            int argBase2 = nArgs2 > 0 ? ctx.AllocTemp(nArgs2) : 0;
                            for (int j2 = 0; j2 < nArgs2; j2++)
                                ExprCompiler.Compile(expr2.Args![j2], argBase2 + j2, ctx);
                            b.AddOp4Str(Opcode.AggStep, nArgs2, argBase2, resultBase + ci2, fn2);
                        }
                    }
                    b.ResolveLabel(fojSkipA);
                    b.AddOp2(Opcode.Next, rightCursorA, fojTopA);
                    b.ResolveLabel(fojEndA);
                }

                foreach (var (ci, fn, _, _, _) in aggInfoList)
                    b.AddOp4Str(Opcode.AggFinal, resultBase + ci, resultBase + ci, 0, fn);

                if (hiddenWrappedAggs.Count > 0)
                {
                    var noGrpHavingMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var noGrpHavingExprMap = new Dictionary<Expr, int>();
                    for (int wh = 0; wh < hiddenWrappedAggs.Count; wh++)
                    {
                        var (wfn6, _, _, _, _, wAggExpr6) = hiddenWrappedAggs[wh];
                        b.AddOp4Str(Opcode.AggFinal, noGrpHidRegs[wh], noGrpHidRegs[wh], 0, wfn6);
                        AddHavingResultMapping(noGrpHavingMap, noGrpHavingExprMap, wAggExpr6, noGrpHidRegs[wh]);
                    }
                    var savedMap6 = ctx.HavingResultMap;
                    var savedExprMap6 = ctx.HavingResultExprMap;
                    ctx.HavingResultMap = noGrpHavingMap;
                    ctx.HavingResultExprMap = noGrpHavingExprMap;
                    foreach (var (ci6, _) in nonAggInfoList)
                        if (wrappedAggColSet.Contains(ci6))
                            ExprCompiler.Compile(resultExprs[ci6].Expression!, resultBase + ci6, ctx);
                    ctx.HavingResultMap = savedMap6;
                    ctx.HavingResultExprMap = savedExprMap6;
                }

                int havSkip = -1;
                if (sel.Having != null)
                {
                    int hav = ctx.AllocTemp();
                    ExprCompiler.Compile(sel.Having, hav, ctx);
                    havSkip = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, hav, havSkip);
                }
                if (hasAggOrderBy)
                {

                    var noGrpObMap = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var noGrpObExprMap = new Dictionary<Expr, int>();
                    foreach (var (ciH, _, _, _, _) in aggInfoList)
                    {
                        AddHavingResultMapping(noGrpObMap, noGrpObExprMap, resultExprs[ciH].Expression, resultBase + ciH);
                        string? alias2 = resultExprs[ciH].Alias;
                        if (!string.IsNullOrEmpty(alias2))
                            noGrpObMap[alias2] = resultBase + ciH;
                    }

                    foreach (var (ciN, _) in nonAggInfoList)
                    {
                        string? alias3 = resultExprs[ciN].Alias;
                        if (!string.IsNullOrEmpty(alias3))
                            noGrpObMap[alias3] = resultBase + ciN;
                    }
                    var savedMapOb = ctx.HavingResultMap;
                    var savedExprMapOb = ctx.HavingResultExprMap;
                    ctx.HavingResultMap = noGrpObMap;
                    ctx.HavingResultExprMap = noGrpObExprMap;
                    for (int k = 0; k < nAggOrderBy; k++)
                        ExprCompiler.Compile(sel.OrderBy![k].Expr, aggOutSortBase + k, ctx);
                    ctx.HavingResultMap = savedMapOb;
                    ctx.HavingResultExprMap = savedExprMapOb;
                    for (int k = 0; k < nCols; k++)
                        b.AddOp2(Opcode.SCopy, resultBase + k, aggOutSortBase + nAggOrderBy + k);
                    b.AddOp3(Opcode.SorterInsert, aggOutSorterCur, aggOutSortBase, nAggOrderBy + nCols);
                }
                else
                {
                    b.AddOp2(Opcode.ResultRow, resultBase, nCols);
                }
                if (havSkip != -1) b.ResolveLabel(havSkip);
            }


            if (hasAggOrderBy)
            {
                int aggDrainEndLabel = b.MakeLabel();
                b.AddOp1(Opcode.SorterSort, aggOutSorterCur);
                b.AddOp2(Opcode.Rewind, aggOutSorterCur, aggDrainEndLabel);
                int aggDrainTop = b.Vdbe.NOp;
                int drainBase = ctx.AllocTemp(nCols);

                if (aggLimitReg >= 0)
                    b.AddOp2(Opcode.IfNot, aggLimitReg, aggDrainEndLabel);
                if (aggOffsetReg >= 0)
                {
                    int aggDrainDontSkip = b.MakeLabel();
                    b.AddOp2(Opcode.IfNot, aggOffsetReg, aggDrainDontSkip);
                    b.AddOp2(Opcode.AddImm, aggOffsetReg, -1);
                    b.AddOp2(Opcode.SorterNext, aggOutSorterCur, aggDrainTop);
                    b.ResolveLabel(aggDrainDontSkip);
                }
                b.AddOp3(Opcode.SorterData, aggOutSorterCur, drainBase, nCols);
                b.AddOp2(Opcode.ResultRow, drainBase, nCols);
                if (aggLimitReg >= 0)
                    b.AddOp2(Opcode.DecrJumpZero, aggLimitReg, aggDrainEndLabel);
                b.AddOp2(Opcode.SorterNext, aggOutSorterCur, aggDrainTop);
                b.ResolveLabel(aggDrainEndLabel);
            }
        }

        b.AddOp0(Opcode.Halt);

        b.SetNumCols(nCols);
        for (int i = 0; i < nCols; i++)
        {
            string colName = resultExprs[i].Alias
                ?? ExprToName(resultExprs[i].Expression)
                ?? $"col{i}";
            b.SetColName(i, 0, colName);
        }
    }

}
