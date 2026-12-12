using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class PhysicalJoinReorderRules
{
    public static void Apply(Select select, DatabaseSchema schema)
    {
        NormalizeRightJoins(select, schema);
        TryReorderSelectiveInnerJoinGraph(select, schema);
        TryReorderTwoTableSelectiveInnerJoin(select, schema);
        TryReorderTwoTableAggregateJoin(select, schema);
        TryReorderThreeTableAggregateJoin(select, schema);
    }

    private static void NormalizeRightJoins(Select sel, DatabaseSchema schema)
    {
        if (sel.From.Count < 2) return;
        for (int i = 1; i < sel.From.Count; i++)
        {
            var fi = sel.From[i];
            if ((fi.Join & JoinType.Right) == 0) continue;
            if (i != 1)
            {
                ExpandStarsInFromOrder(sel, schema);
                if (!TryMoveJoinedItemsIntoDerivedTable(sel, i, schema))
                    throw new SatsaviException("RIGHT JOIN is only supported between the first two FROM items");
                i = 1;
                continue;
            }

            ExpandStarsInFromOrder(sel, schema);
            var prev = sel.From[0];
            sel.From[0] = new FromItem
            {
                TableName = fi.TableName,
                Alias = fi.Alias,
                SubSelect = fi.SubSelect,
                ValuesList = fi.ValuesList,
                ValuesColumns = fi.ValuesColumns,
                SchemaName = fi.SchemaName,
                FuncName = fi.FuncName,
                FuncArgs = fi.FuncArgs,
                Join = JoinType.None,
            };

            sel.From[1] = new FromItem
            {
                TableName = prev.TableName,
                Alias = prev.Alias,
                SubSelect = prev.SubSelect,
                JoinOn = fi.JoinOn,
                JoinUsing = fi.JoinUsing,
                ValuesList = prev.ValuesList,
                ValuesColumns = prev.ValuesColumns,
                SchemaName = prev.SchemaName,
                FuncName = prev.FuncName,
                FuncArgs = prev.FuncArgs,
                Join = (fi.Join & ~JoinType.Right) | JoinType.Left,
            };
        }
    }

    private static bool TryMoveJoinedItemsIntoDerivedTable(Select sel, int rightIndex, DatabaseSchema schema)
    {
        if (HasStarProjection(sel.Columns))
            return false;
        for (int i = 0; i <= rightIndex; i++)
        {
            var item = sel.From[i];
            if (item.JoinUsing != null || (item.Join & JoinType.Natural) != 0)
                return false;
        }

        var lifted = new bool[sel.From.Count];
        for (int i = 0; i < rightIndex; i++)
            lifted[i] = true;
        string derivedAlias = "__right_join" + rightIndex;
        var lifter = new SourceColumnLifter(sel.From, schema, sel.Ctes, lifted, derivedAlias + "_c");
        foreach (var column in sel.Columns)
        {
            if (!lifter.Collect(column.Expression, requireResolved: false))
                return false;
        }

        var aliases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in sel.Columns)
        {
            if (column.Alias != null)
                aliases.Add(column.Alias);
        }

        if (!lifter.Collect(sel.Where, false) || !lifter.Collect(sel.Having, false, aliases))
            return false;
        foreach (var expr in sel.GroupBy ?? [])
        {
            if (!lifter.Collect(expr, false, aliases))
                return false;
        }

        foreach (var item in sel.OrderBy ?? [])
        {
            if (!lifter.Collect(item.Expr, false, aliases))
                return false;
        }

        for (int i = rightIndex; i < sel.From.Count; i++)
        {
            if (!lifter.Collect(sel.From[i].JoinOn, false))
                return false;
        }

        var inner = new Select();
        for (int i = 0; i < rightIndex; i++)
            inner.From.Add(sel.From[i]);
        for (int i = 0; i < lifter.Count; i++)
            inner.Columns.Add(new ResultColumn { Expression = lifter.Source(i), Alias = lifter.SlotName(i) });
        if (lifter.Count == 0)
            inner.Columns.Add(new ResultColumn { Expression = new Expr { Kind = ExprKind.Lit_Int, IntVal = 1 }, Alias = derivedAlias + "_c0" });

        var right = sel.From[rightIndex];
        var from = new List<FromItem>(sel.From.Count - rightIndex + 1)
        {
            new()
            {
                TableName = right.TableName,
                Alias = right.Alias,
                SubSelect = right.SubSelect,
                ValuesList = right.ValuesList,
                ValuesColumns = right.ValuesColumns,
                SchemaName = right.SchemaName,
                FuncName = right.FuncName,
                FuncArgs = right.FuncArgs,
                Join = JoinType.None,
            },
            new()
            {
                SubSelect = inner,
                Alias = derivedAlias,
                JoinOn = lifter.RewriteOptional(right.JoinOn),
                Join = (right.Join & ~JoinType.Right) | JoinType.Left,
            },
        };
        for (int i = rightIndex + 1; i < sel.From.Count; i++)
        {
            var item = sel.From[i];
            item.JoinOn = lifter.RewriteOptional(item.JoinOn);
            from.Add(item);
        }

        foreach (var column in sel.Columns)
        {
            if (column.Expression == null)
                continue;
            if (column.Alias == null && column.Expression.Kind == ExprKind.Column)
                column.Alias = column.Expression.Name;
            column.Expression = lifter.Rewrite(column.Expression);
        }

        sel.From = from;
        sel.Where = lifter.RewriteOptional(sel.Where);
        sel.Having = lifter.RewriteOptional(sel.Having);
        if (sel.GroupBy != null)
        {
            for (int i = 0; i < sel.GroupBy.Count; i++)
                sel.GroupBy[i] = lifter.Rewrite(sel.GroupBy[i]);
        }

        foreach (var item in sel.OrderBy ?? [])
            item.Expr = lifter.Rewrite(item.Expr);
        return true;
    }

    private static void ExpandStarsInFromOrder(Select sel, DatabaseSchema schema)
    {
        if (!HasStarProjection(sel.Columns))
            return;

        var expanded = new List<ResultColumn>(sel.Columns.Count);
        foreach (var column in sel.Columns)
        {
            if (!IsStarColumn(column))
            {
                expanded.Add(column);
                continue;
            }

            string? tableStar = column.TableStar ?? column.Expression?.TableName;
            foreach (var item in sel.From)
            {
                string itemName = item.Alias ?? item.TableName ?? "";
                if (tableStar != null &&
                    !string.Equals(tableStar, itemName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                foreach (string columnName in FromItemColumnNames(item, itemName, schema))
                {
                    expanded.Add(new ResultColumn
                    {
                        Expression = new Expr { Kind = ExprKind.Column, Name = columnName, TableName = itemName },
                        Alias = columnName,
                    });
                }
            }
        }

        sel.Columns = expanded;
    }

    private static List<string> FromItemColumnNames(FromItem item, string itemName, DatabaseSchema schema)
    {
        TableInfo? table = null;
        if (item.SubSelect == null && item.TableName != null && item.FuncName == null && item.ValuesList == null)
            table = schema.FindTable(item.TableName, item.SchemaName ?? "main");

        if (table == null || table.IsView || table.Columns.Count == 0)
            throw new SatsaviException($"SELECT * with RIGHT JOIN is only supported over tables, not {itemName}");

        var names = new List<string>(table.Columns.Count);
        foreach (var column in table.Columns)
            names.Add(column.Name);
        return names;
    }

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
            SqlCompilerUtilities.CollectAggCalls(col.Expression, aggCalls);
        if (!AnyAggregateArgumentReferencesAlias(aggCalls, factAlias))
            return;

        var dimTable = schema.FindTable(dim.TableName!, dim.SchemaName ?? "main");
        var factTable = schema.FindTable(fact.TableName!, fact.SchemaName ?? "main");
        if (dimTable == null || factTable == null)
            return;

        if (!TryGetDimensionFactJoin(fact.JoinOn, dimAlias, factAlias, dimTable, factTable,
                out var factJoinColumn))
            return;
        if (!HasUnfilteredIndexStartingWith(schema, factTable, factJoinColumn))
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
            SqlCompilerUtilities.CollectAggCalls(col.Expression, aggCalls);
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
        if (factCol == null ||
            dimCol == null ||
            !QueryPlanningHelpers.IsIntegerPrimaryKey(dimCol) ||
            QueryPlanningHelpers.IsIntegerPrimaryKey(factCol))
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
        if (QueryPlanningHelpers.IsIntegerPrimaryKey(col))
            return true;
        return HasUnfilteredIndexStartingWith(schema, innerTable, col.Name);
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
            if (IsStarColumn(columns[i]))
                return true;
        }
        return false;
    }

    private static bool IsStarColumn(ResultColumn column)
        => column.IsStar || column.TableStar != null || column.Expression?.Kind == ExprKind.Star;

    private static bool HasAggregateProjection(List<ResultColumn> columns)
    {
        for (int i = 0; i < columns.Count; i++)
        {
            if (SqlCompilerUtilities.ContainsAggCall(columns[i].Expression))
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

    private static bool HasUnfilteredIndexStartingWith(DatabaseSchema schema, TableInfo table, string columnName)
    {
        foreach (var index in schema.IndexesForTable(table))
        {
            if (index.HasCollatedKeyColumns) continue;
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
}
