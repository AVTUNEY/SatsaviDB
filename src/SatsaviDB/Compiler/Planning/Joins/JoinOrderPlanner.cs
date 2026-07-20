using System;
using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

internal static class JoinOrderPlanner
{
    private const long DefaultRows = 10_000;

    public static JoinOrderPlan Plan(Select select, DatabaseSchema schema)
    {
        if (!CanReorder(select, schema, out var inputs))
            return IdentityPlan(select.From.Count, "join order fixed by query shape");

        var identity = Enumerable.Range(0, inputs.Length).ToArray();
        var identityCost = EstimateOrder(identity, inputs, AttachRequirement.AnyJoin);

        var bestOrder = SearchBestOrder(inputs);
        var bestCost = EstimateOrder(bestOrder, inputs, AttachRequirement.AnyProbe);
        bool reordered = !identity.SequenceEqual(bestOrder) && bestCost < identityCost;

        return new JoinOrderPlan(
            reordered ? bestOrder : identity,
            reordered ? bestCost : identityCost,
            reordered,
            reordered ? "cost-based inner join reorder" : "input order is cheapest");
    }

    public static bool ApplyBestOrder(Select select, DatabaseSchema schema)
    {
        var plan = Plan(select, schema);
        if (!plan.Reordered)
            return false;

        var original = select.From.ToArray();
        var reordered = new List<FromItem>(original.Length);
        var usedPredicates = new bool[original.Length];

        for (int pos = 0; pos < plan.OriginalIndexes.Count; pos++)
        {
            int tableIdx = plan.OriginalIndexes[pos];
            if (pos == 0)
            {
                reordered.Add(CloneFromItem(original[tableIdx], JoinType.None, null));
                continue;
            }

            int predIdx = FindAttachPredicate(tableIdx, plan.OriginalIndexes, pos, original, usedPredicates, schema);
            if (predIdx < 0)
                return false;

            usedPredicates[predIdx] = true;
            reordered.Add(CloneFromItem(original[tableIdx], JoinType.Inner, original[predIdx].JoinOn));
        }

        if (reordered.Count != original.Length)
            return false;

        select.From = reordered;
        return true;
    }

    private static int[] SearchBestOrder(JoinInput[] inputs)
    {
        int n = inputs.Length;
        int fullMask = (1 << n) - 1;
        var states = new JoinState[1 << n];

        for (int i = 0; i < n; i++)
        {
            int mask = 1 << i;
            states[mask] = new JoinState
            {
                Cost = inputs[i].FilteredRows,
                Rows = inputs[i].FilteredRows,
                Order = new[] { i },
                IsValid = true
            };
        }

        for (int mask = 1; mask <= fullMask; mask++)
        {
            if (!states[mask].IsValid)
                continue;

            for (int next = 0; next < n; next++)
            {
                if ((mask & (1 << next)) != 0)
                    continue;
                if (!CanAttach(next, mask, inputs, AttachRequirement.AnyProbe))
                    continue;

                int nextMask = mask | (1 << next);
                var candidate = Extend(states[mask], inputs[next], next, mask, AttachRequirement.AnyProbe);
                if (!states[nextMask].IsValid || candidate.Cost < states[nextMask].Cost)
                    states[nextMask] = candidate;
            }
        }

        return states[fullMask].IsValid
            ? states[fullMask].Order
            : Enumerable.Range(0, n).ToArray();
    }

    private static JoinState Extend(
        JoinState state,
        JoinInput input,
        int next,
        int placedMask,
        AttachRequirement requirement)
    {
        bool canProbe = TryGetAttachedProbeRows(input, placedMask, requirement, out long rowsPerProbe);
        double workPerOuter = canProbe
            ? Math.Log2(Math.Max(2, input.BaseRows)) + rowsPerProbe
            : input.FilteredRows;
        double cost = state.Cost + state.Rows * workPerOuter;
        long rows = SaturatingMultiply(state.Rows, canProbe ? rowsPerProbe : input.FilteredRows);

        var order = new int[state.Order.Length + 1];
        Array.Copy(state.Order, order, state.Order.Length);
        order[^1] = next;

        return new JoinState
        {
            Cost = Math.Max(1, cost),
            Rows = rows,
            Order = order,
            IsValid = true
        };
    }

    private static double EstimateOrder(int[] order, JoinInput[] inputs, AttachRequirement requirement)
    {
        if (order.Length == 0)
            return 1;

        var state = new JoinState
        {
            Cost = inputs[order[0]].FilteredRows,
            Rows = inputs[order[0]].FilteredRows,
            Order = new[] { order[0] },
            IsValid = true
        };

        int mask = 1 << order[0];
        for (int i = 1; i < order.Length; i++)
        {
            int next = order[i];
            if (!CanAttach(next, mask, inputs, requirement))
                return double.MaxValue;
            state = Extend(state, inputs[next], next, mask, requirement);
            mask |= 1 << next;
        }

        return state.Cost;
    }

    private static bool TryGetAttachedProbeRows(
        JoinInput input,
        int placedMask,
        AttachRequirement requirement,
        out long rowsPerProbe)
    {
        rowsPerProbe = long.MaxValue;
        foreach (var predicate in input.JoinPredicates)
        {
            bool referencesPlaced = false;
            bool referencesUnplaced = false;
            foreach (int referenced in predicate.ReferencedTables)
            {
                if (referenced == input.OriginalIndex)
                    continue;
                if ((placedMask & (1 << referenced)) != 0)
                    referencesPlaced = true;
                else
                    referencesUnplaced = true;
            }

            if (!referencesPlaced || referencesUnplaced)
                continue;

            if (requirement == AttachRequirement.RowidProbe)
            {
                if (predicate.RowidProbeableTables.Contains(input.OriginalIndex))
                    rowsPerProbe = 1;
                continue;
            }

            if (predicate.ProbeRowsByTable.TryGetValue(input.OriginalIndex, out long estimate))
                rowsPerProbe = Math.Min(rowsPerProbe, Math.Max(1, estimate));
        }

        return rowsPerProbe != long.MaxValue;
    }

    private static long SaturatingMultiply(long left, long right)
    {
        left = Math.Max(1, left);
        right = Math.Max(1, right);
        return left > long.MaxValue / right ? long.MaxValue : left * right;
    }

    private static bool CanAttach(int tableIdx, int placedMask, JoinInput[] inputs, AttachRequirement requirement)
    {
        foreach (var pred in inputs[tableIdx].JoinPredicates)
        {
            if (!pred.ReferencedTables.Contains(tableIdx))
                continue;
            if (requirement == AttachRequirement.RowidProbe)
            {
                if (!pred.RowidProbeableTables.Contains(tableIdx))
                    continue;
            }
            else if (requirement == AttachRequirement.AnyProbe)
            {
                if (!pred.ProbeableTables.Contains(tableIdx))
                    continue;
            }

            bool refsPlaced = false;
            bool refsUnplacedOther = false;
            foreach (int referenced in pred.ReferencedTables)
            {
                if (referenced == tableIdx)
                    continue;
                if ((placedMask & (1 << referenced)) != 0)
                    refsPlaced = true;
                else
                    refsUnplacedOther = true;
            }

            if (refsPlaced && !refsUnplacedOther)
                return true;
        }

        return false;
    }

    private static int FindAttachPredicate(
        int tableIdx,
        IReadOnlyList<int> order,
        int position,
        FromItem[] original,
        bool[] usedPredicates,
        DatabaseSchema schema)
    {
        var placed = new HashSet<int>();
        for (int i = 0; i < position; i++)
            placed.Add(order[i]);

        for (int predIdx = 1; predIdx < original.Length; predIdx++)
        {
            var joinOn = original[predIdx].JoinOn;
            if (usedPredicates[predIdx] || joinOn == null)
                continue;

            var aliases = BuildAliases(original);
            var referenced = ReferencedTableIndexes(joinOn, aliases);
            if (!referenced.Contains(tableIdx))
                continue;

            bool refsPlaced = referenced.Any(placed.Contains);
            bool refsFuture = referenced.Any(i => i != tableIdx && !placed.Contains(i));
            var table = original[tableIdx].TableName == null
                ? null
                : schema.FindTable(original[tableIdx].TableName!, original[tableIdx].SchemaName ?? "main");
            string alias = original[tableIdx].Alias ?? original[tableIdx].TableName ?? "";
            if (refsPlaced &&
                !refsFuture &&
                table != null &&
                CanProbeInnerFromJoin(joinOn, alias, table, schema))
                return predIdx;
        }

        return -1;
    }

    private static bool CanReorder(Select select, DatabaseSchema schema, out JoinInput[] inputs)
    {
        inputs = Array.Empty<JoinInput>();
        if (select.From.Count < 2 || select.From.Count > 8)
            return false;
        if (HasStarProjection(select.Columns))
            return false;
        if (select.GroupBy != null || select.Having != null || select.Columns.Any(c => SqlCompilerUtilities.ContainsAggCall(c.Expression)))
            return false;

        var aliases = BuildAliases(select.From);
        var result = new JoinInput[select.From.Count];

        for (int i = 0; i < select.From.Count; i++)
        {
            var item = select.From[i];
            if (!IsPlainTable(item))
                return false;
            if (i == 0)
            {
                if (item.Join != JoinType.None || item.JoinOn != null || item.JoinUsing != null)
                    return false;
            }
            else if (!IsSimpleInnerJoin(item))
            {
                return false;
            }

            for (int j = 0; j < i; j++)
                if (string.Equals(aliases[i], aliases[j], StringComparison.OrdinalIgnoreCase))
                    return false;

            var table = schema.FindTable(item.TableName!, item.SchemaName ?? "main");
            if (table == null)
                return false;

            long baseRows = EstimateTableRows(table);
            long filteredRows = EstimateLocalFilteredRows(baseRows, select.Where, aliases[i], table, result, i);
            result[i] = new JoinInput(i, aliases[i], table, baseRows, filteredRows);
        }

        for (int predIdx = 1; predIdx < select.From.Count; predIdx++)
        {
            var pred = select.From[predIdx].JoinOn;
            if (pred == null)
                return false;

            var referenced = ReferencedTableIndexes(pred, aliases);
            if (referenced.Count < 2)
                return false;

            var predicate = new JoinPredicate(predIdx, referenced);
            foreach (int tableIdx in referenced)
            {
                result[tableIdx].JoinPredicates.Add(predicate);
                if (TryEstimateProbeRows(
                        pred,
                        aliases[tableIdx],
                        result[tableIdx].Table,
                        schema,
                        out long probeRows))
                {
                    result[tableIdx].HasProbeableJoin = true;
                    predicate.ProbeableTables.Add(tableIdx);
                    predicate.ProbeRowsByTable[tableIdx] = probeRows;
                }
                if (CanRowidProbeInnerFromJoin(pred, aliases[tableIdx], result[tableIdx].Table))
                {
                    result[tableIdx].HasRowidProbeableJoin = true;
                    predicate.RowidProbeableTables.Add(tableIdx);
                }
            }
        }

        inputs = result;
        return IsConnected(result);
    }

    private static bool IsConnected(JoinInput[] inputs)
    {
        var placed = new HashSet<int> { 0 };
        bool changed;
        do
        {
            changed = false;
            for (int i = 1; i < inputs.Length; i++)
            {
                if (placed.Contains(i))
                    continue;
                if (inputs[i].JoinPredicates.Any(p => p.ReferencedTables.Any(placed.Contains)))
                {
                    placed.Add(i);
                    changed = true;
                }
            }
        } while (changed);

        return placed.Count == inputs.Length;
    }

    private static long EstimateLocalFilteredRows(
        long baseRows,
        Expr? where,
        string alias,
        TableInfo table,
        JoinInput?[] inputs,
        int tableIndex)
    {
        long rows = Math.Max(1, baseRows);
        foreach (var term in QueryPlanningHelpers.CollectWhereTerms(where))
        {
            if (!TermBelongsToTable(term, alias, table, inputs, tableIndex))
                continue;
            rows = Math.Max(1, term.Op switch
            {
                "=" => EstimateEqualityRows(rows, term, table),
                "IS NULL" => rows / 100,
                "IN" => rows / 20,
                "LIKE_PREFIX" => rows / 20,
                ">" or ">=" or "<" or "<=" => rows / 4,
                _ => rows / 2
            });
        }

        return rows;
    }

    private static long EstimateEqualityRows(long rows, WhereTerm term, TableInfo table)
    {
        if (!string.IsNullOrEmpty(term.ColName) &&
            table.FindColumn(term.ColName) is { } column &&
            QueryPlanningHelpers.IsIntegerPrimaryKey(column))
        {
            return 1;
        }

        return rows / 100;
    }

    private static bool TermBelongsToTable(
        WhereTerm term,
        string alias,
        TableInfo table,
        JoinInput?[] inputs,
        int tableIndex)
    {
        if (!string.IsNullOrEmpty(term.TableAlias))
            return string.Equals(term.TableAlias, alias, StringComparison.OrdinalIgnoreCase);

        if (string.IsNullOrEmpty(term.ColName) || table.FindColumn(term.ColName) == null)
            return false;

        for (int i = 0; i < inputs.Length; i++)
        {
            if (i == tableIndex || inputs[i] == null)
                continue;
            if (inputs[i]!.Table.FindColumn(term.ColName) != null)
                return false;
        }

        return true;
    }

    private static long EstimateTableRows(TableInfo table)
    {
        var stats = table.Statistics;
        if (stats != null)
            return Math.Max(1, stats.RowCount);
        return DefaultRows;
    }

    private static bool CanProbeInnerFromJoin(
        Expr joinOn,
        string innerAlias,
        TableInfo innerTable,
        DatabaseSchema schema)
        => TryEstimateProbeRows(joinOn, innerAlias, innerTable, schema, out _);

    private static bool TryEstimateProbeRows(
        Expr joinOn,
        string innerAlias,
        TableInfo innerTable,
        DatabaseSchema schema,
        out long rowsPerProbe)
    {
        rowsPerProbe = long.MaxValue;
        var conjuncts = new List<Expr>();
        CollectAndConjuncts(joinOn, conjuncts);
        var equalityColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var expr in conjuncts)
        {
            if (expr.Kind != ExprKind.Binary || expr.Name != "=" || expr.Args == null || expr.Args.Count != 2)
                continue;

            if (TryGetInnerColumn(expr.Args[0], innerAlias, innerTable, out var leftColumn) &&
                ExprRefsOtherAlias(expr.Args[1], innerAlias))
                equalityColumns.Add(leftColumn.Name);
            if (TryGetInnerColumn(expr.Args[1], innerAlias, innerTable, out var rightColumn) &&
                ExprRefsOtherAlias(expr.Args[0], innerAlias))
                equalityColumns.Add(rightColumn.Name);
        }

        if (equalityColumns.Count == 0)
            return false;

        foreach (string columnName in equalityColumns)
        {
            var column = innerTable.FindColumn(columnName);
            if (column != null && QueryPlanningHelpers.IsIntegerPrimaryKey(column))
            {
                rowsPerProbe = 1;
                return true;
            }
        }

        foreach (var index in schema.IndexesForTable(innerTable.Name))
        {
            if (index.WhereExpr != null || index.Columns.Count == 0)
                continue;

            int prefixColumns = 0;
            while (prefixColumns < index.Columns.Count &&
                   equalityColumns.Contains(index.Columns[prefixColumns]))
                prefixColumns++;
            if (prefixColumns == 0)
                continue;

            // Preserve the historical one-row assumption until ANALYZE provides
            // distribution evidence; table size alone cannot establish fanout.
            long estimate = index.Statistics?.AverageRowsPerPrefix(prefixColumns) ?? 1;
            rowsPerProbe = Math.Min(rowsPerProbe, Math.Max(1, estimate));
        }

        return rowsPerProbe != long.MaxValue;
    }

    private static bool TryGetInnerColumn(
        Expr expr,
        string innerAlias,
        TableInfo innerTable,
        out ColumnInfo column)
    {
        column = null!;
        if (expr.Kind != ExprKind.Column ||
            !string.Equals(expr.TableName, innerAlias, StringComparison.OrdinalIgnoreCase))
            return false;

        column = innerTable.FindColumn(expr.Name ?? "")!;
        return column != null;
    }

    private static bool CanRowidProbeInnerFromJoin(
        Expr joinOn,
        string innerAlias,
        TableInfo innerTable)
    {
        var conjuncts = new List<Expr>();
        CollectAndConjuncts(joinOn, conjuncts);
        foreach (var expr in conjuncts)
        {
            if (expr.Kind != ExprKind.Binary || expr.Name != "=" || expr.Args == null || expr.Args.Count != 2)
                continue;

            if (TryRowidProbeColumn(expr.Args[0], innerAlias, innerTable) && ExprRefsOtherAlias(expr.Args[1], innerAlias))
                return true;
            if (TryRowidProbeColumn(expr.Args[1], innerAlias, innerTable) && ExprRefsOtherAlias(expr.Args[0], innerAlias))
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

    private static bool TryProbeColumn(Expr expr, string innerAlias, TableInfo innerTable, DatabaseSchema schema)
    {
        if (expr.Kind != ExprKind.Column ||
            !string.Equals(expr.TableName, innerAlias, StringComparison.OrdinalIgnoreCase))
            return false;

        var column = innerTable.FindColumn(expr.Name ?? "");
        if (column == null)
            return false;
        if (QueryPlanningHelpers.IsIntegerPrimaryKey(column))
            return true;

        foreach (var index in schema.IndexesForTable(innerTable.Name))
            if (index.WhereExpr == null &&
                index.Columns.Count > 0 &&
                string.Equals(index.Columns[0], column.Name, StringComparison.OrdinalIgnoreCase))
                return true;

        return false;
    }

    private static bool TryRowidProbeColumn(Expr expr, string innerAlias, TableInfo innerTable)
    {
        if (expr.Kind != ExprKind.Column ||
            !string.Equals(expr.TableName, innerAlias, StringComparison.OrdinalIgnoreCase))
            return false;

        var column = innerTable.FindColumn(expr.Name ?? "");
        return column != null && QueryPlanningHelpers.IsIntegerPrimaryKey(column);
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
        return expr.Args.Any(arg => ExprRefsOtherAlias(arg, alias));
    }

    private static HashSet<int> ReferencedTableIndexes(Expr expr, string[] aliases)
    {
        var result = new HashSet<int>();
        CollectReferencedTableIndexes(expr, aliases, result);
        return result;
    }

    private static void CollectReferencedTableIndexes(Expr expr, string[] aliases, HashSet<int> result)
    {
        if (expr.Kind == ExprKind.Column && expr.TableName != null)
        {
            for (int i = 0; i < aliases.Length; i++)
            {
                if (string.Equals(expr.TableName, aliases[i], StringComparison.OrdinalIgnoreCase))
                {
                    result.Add(i);
                    break;
                }
            }
        }

        if (expr.Args == null)
            return;
        foreach (var arg in expr.Args)
            CollectReferencedTableIndexes(arg, aliases, result);
    }

    private static string[] BuildAliases(IReadOnlyList<FromItem> from)
    {
        var aliases = new string[from.Count];
        for (int i = 0; i < from.Count; i++)
            aliases[i] = from[i].Alias ?? from[i].TableName ?? "";
        return aliases;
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

    private static bool HasStarProjection(List<ResultColumn> columns)
        => columns.Any(column => column.IsStar || column.TableStar != null);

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

    private static JoinOrderPlan IdentityPlan(int count, string reason)
        => new(Enumerable.Range(0, Math.Max(0, count)).ToArray(), 0, reordered: false, reason);

    private sealed class JoinInput
    {
        public int OriginalIndex { get; }
        public string Alias { get; }
        public TableInfo Table { get; }
        public long BaseRows { get; }
        public long FilteredRows { get; }
        public bool HasProbeableJoin { get; set; }
        public bool HasRowidProbeableJoin { get; set; }
        public List<JoinPredicate> JoinPredicates { get; } = new();

        public JoinInput(int originalIndex, string alias, TableInfo table, long baseRows, long filteredRows)
        {
            OriginalIndex = originalIndex;
            Alias = alias;
            Table = table;
            BaseRows = Math.Max(1, baseRows);
            FilteredRows = Math.Max(1, filteredRows);
        }
    }

    private sealed class JoinPredicate
    {
        public int OriginalPredicateIndex { get; }
        public HashSet<int> ReferencedTables { get; }
        public HashSet<int> ProbeableTables { get; } = new();
        public HashSet<int> RowidProbeableTables { get; } = new();
        public Dictionary<int, long> ProbeRowsByTable { get; } = new();

        public JoinPredicate(int originalPredicateIndex, HashSet<int> referencedTables)
        {
            OriginalPredicateIndex = originalPredicateIndex;
            ReferencedTables = referencedTables;
        }
    }

    private struct JoinState
    {
        public double Cost;
        public long Rows;
        public int[] Order;
        public bool IsValid;
    }

    private enum AttachRequirement
    {
        AnyJoin,
        AnyProbe,
        RowidProbe
    }
}
