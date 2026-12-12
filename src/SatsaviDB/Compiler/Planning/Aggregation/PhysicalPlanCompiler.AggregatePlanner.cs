using System;
using System.Collections.Generic;
using SatsaviDB.Functions;
using SatsaviDB.Execution;

namespace SatsaviDB.Compiler;

internal static partial class PhysicalPlanCompiler
{
    private static class AggregatePlanner
    {
        public static bool TryMatchCountStarAggregate(
            Select select,
            PhysicalPlanNode node,
            out PhysicalPlanNode accessNode)
        {
            accessNode = null!;
            if (select.Where != null ||
                select.OrderBy is { Count: > 0 } ||
                select.Limit != null ||
                select.Offset != null ||
                !IsCountStarSelect(select))
            {
                return false;
            }

            if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
                return false;

            var aggregate = node.Children[0];
            if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
                aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
                aggregate.Children.Count != 1)
            {
                return false;
            }

            var child = aggregate.Children[0];
            if (child.Kind != PhysicalPlanKind.TableScan || child.Table == null)
                return false;

            accessNode = child;
            return true;
        }

        public static bool TryMatchTableAggregate(
            Select select,
            PhysicalPlanNode node,
            out PhysicalPlanNode accessNode)
        {
            accessNode = null!;
            if (select.Where != null ||
                select.OrderBy is { Count: > 0 } ||
                select.Limit != null ||
                select.Offset != null)
            {
                return false;
            }

            if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
                return false;

            var aggregate = node.Children[0];
            if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
                aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
                aggregate.Children.Count != 1)
            {
                return false;
            }

            var child = aggregate.Children[0];
            if (child.Kind != PhysicalPlanKind.TableScan || child.Table == null)
                return false;

            accessNode = child;
            return true;
        }

        public static bool TryMatchFilteredAggregate(
            Select select,
            PhysicalPlanNode node,
            out PhysicalPlanNode accessNode,
            out AccessKind accessKind)
        {
            accessNode = null!;
            accessKind = AccessKind.TableScan;
            if (select.Where == null ||
                select.OrderBy is { Count: > 0 } ||
                select.Limit != null ||
                select.Offset != null)
            {
                return false;
            }

            if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
                return false;

            var aggregate = node.Children[0];
            if (aggregate.Kind != PhysicalPlanKind.Aggregate ||
                aggregate.AggregateStrategy != PhysicalAggregateStrategy.Scalar ||
                aggregate.Children.Count != 1)
            {
                return false;
            }

            var child = aggregate.Children[0];
            if (child.Kind == PhysicalPlanKind.Filter)
            {
                if (child.Children.Count != 1)
                    return false;

                child = child.Children[0];
            }

            return TryMatchAccessNode(child, out accessNode, out accessKind);
        }

        public static bool TryMatchGroupedAggregate(
            Select select,
            PhysicalPlanNode node,
            out PhysicalPlanNode accessNode)
        {
            accessNode = null!;
            if (select.GroupBy is not { Count: > 0 } ||
                select.Having != null ||
                select.Distinct ||
                select.Limit != null ||
                select.Offset != null)
            {
                return false;
            }

            if (node.Kind != PhysicalPlanKind.Project || node.Children.Count != 1)
                return false;

            var current = node.Children[0];
            if (current.Kind == PhysicalPlanKind.Sort)
            {
                if (current.Children.Count != 1)
                    return false;
                current = current.Children[0];
            }

            if (current.Kind != PhysicalPlanKind.Aggregate ||
                current.Children.Count != 1 ||
                current.AggregateStrategy != PhysicalAggregateStrategy.Hash)
            {
                return false;
            }

            var child = current.Children[0];
            if (child.Kind == PhysicalPlanKind.Filter)
            {
                if (child.Children.Count != 1)
                    return false;
                child = child.Children[0];
            }

            if (child.Kind != PhysicalPlanKind.TableScan || child.Table == null)
                return false;
            if (HasCollatedExpression(select.GroupBy, child.Table))
                return false;

            accessNode = child;
            return true;
        }

        internal static bool HasCollatedExpression(IEnumerable<Expr> expressions, TableInfo table)
        {
            foreach (var expr in expressions)
                if (!IndexInfo.IsBinaryCollation(expr.Collation ?? ColumnCollationOf(expr, table)))
                    return true;
            return false;
        }

        private static string? ColumnCollationOf(Expr expr, TableInfo table)
        {
            if (expr.Kind != ExprKind.Column)
                return null;
            int index = table.ColumnIndex(expr.Name ?? "");
            return index >= 0 ? table.Columns[index].Collation : null;
        }

        public static bool CanCompileProjection(Select select, TableInfo table)
        {
            var alias = select.From[0].Alias ?? select.From[0].TableName;
            foreach (var column in select.Columns)
            {
                var expr = column.Expression;
                if (expr?.Kind != ExprKind.Function ||
                    expr.Over != null ||
                    expr.Filter != null ||
                    expr.Distinct ||
                    ToFastAggregateKind(expr.Name) == SatsaviAggFastKind.None)
                {
                    return false;
                }

                if (expr.Args is { Count: 1 } && expr.Args[0].Kind == ExprKind.Star)
                {
                    if (!string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase))
                        return false;
                    continue;
                }

                if (expr.Args is not { Count: 1 } || expr.Args[0].Kind != ExprKind.Column)
                    return false;

                var colExpr = expr.Args[0];
                if (!string.IsNullOrEmpty(colExpr.TableName) &&
                    !string.Equals(colExpr.TableName, alias, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(colExpr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (table.FindColumn(colExpr.Name ?? "") == null)
                    return false;
            }

            return true;
        }

        public static bool IsCountStarSelect(Select select)
        {
            if (select.Columns.Count != 1)
                return false;

            var column = select.Columns[0];
            return !column.IsStar &&
                column.TableStar == null &&
                IsCountStarExpr(column.Expression);
        }

        public static IndexInfo? FindFirstFullIndex(DatabaseSchema schema, TableInfo table)
        {
            foreach (var index in schema.IndexesForTable(table))
            {
                if (index.HasCollatedKeyColumns) continue;
                if (index.WhereExpr == null)
                    return index;
            }

            return null;
        }

        public static bool TryBuildTableAggSpec(
            Select select,
            TableInfo table,
            out TableAggSpec spec)
        {
            spec = null!;
            var funcs = new TableAggFuncSpec[select.Columns.Count];
            var columnSlots = new Dictionary<int, int>();
            var columnIndexes = new List<int>();
            var alias = select.From[0].Alias ?? select.From[0].TableName;

            for (int i = 0; i < select.Columns.Count; i++)
            {
                var expr = select.Columns[i].Expression;
                if (expr?.Kind != ExprKind.Function ||
                    expr.Over != null ||
                    expr.Filter != null ||
                    expr.Distinct)
                {
                    return false;
                }

                var kind = ToFastAggregateKind(expr.Name);
                if (kind == SatsaviAggFastKind.None)
                    return false;

                int argCount;
                int columnIndex;
                if (kind == SatsaviAggFastKind.Count &&
                    expr.Args is { Count: 1 } &&
                    expr.Args[0].Kind == ExprKind.Star)
                {
                    argCount = 0;
                    columnIndex = -1;
                }
                else
                {
                    if (expr.Args is not { Count: 1 } || expr.Args[0].Kind != ExprKind.Column)
                        return false;

                    var colExpr = expr.Args[0];
                    if (!string.IsNullOrEmpty(colExpr.TableName) &&
                        !string.Equals(colExpr.TableName, alias, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(colExpr.TableName, table.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    var column = table.FindColumn(colExpr.Name ?? "");
                    if (column == null || ExprCompiler.HasMissingFieldDefault(column) ||
                        (QueryPlanningHelpers.IsIntegerPrimaryKey(column) && !table.WithoutRowid))
                        return false;

                    columnIndex = column.Index;
                    argCount = 1;
                }

                int argSlot = -1;
                if (argCount > 0 && !columnSlots.TryGetValue(columnIndex, out argSlot))
                {
                    argSlot = columnIndexes.Count;
                    columnSlots[columnIndex] = argSlot;
                    columnIndexes.Add(columnIndex);
                }

                funcs[i] = new TableAggFuncSpec
                {
                    FastKind = kind,
                    ArgCount = argCount,
                    ColumnIndex = columnIndex,
                    ArgSlot = argSlot,
                    ResultColumnIndex = i
                };
            }

            spec = new TableAggSpec
            {
                Functions = funcs,
                ColumnIndexes = columnIndexes.ToArray()
            };
            return true;
        }

        public static bool TryBuildGroupAggSpec(
            Select select,
            TableInfo table,
            out GroupAggSpec spec,
            out int[] orderByResultColumns)
        {
            spec = null!;
            orderByResultColumns = [];
            if (select.GroupBy is not { Count: > 0 })
                return false;

            var from = select.From[0];
            for (int i = 0; i < select.GroupBy.Count; i++)
            {
                if (!CanCompileSingleTableExpression(select.GroupBy[i], from, table) ||
                    SqlCompilerUtilities.ContainsAggCall(select.GroupBy[i]))
                {
                    return false;
                }
            }

            var groupKeyResultColumns = new int[select.GroupBy.Count];
            Array.Fill(groupKeyResultColumns, -1);
            var funcs = new List<GroupAggFuncSpec>();
            var singleArgSlots = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int argSlotCount = 0;

            for (int i = 0; i < select.Columns.Count; i++)
            {
                var expr = select.Columns[i].Expression;
                if (expr == null || select.Columns[i].IsStar || select.Columns[i].TableStar != null)
                    return false;

                int groupKeyIndex = FindGroupKeyIndex(select, expr);
                if (groupKeyIndex >= 0)
                {
                    groupKeyResultColumns[groupKeyIndex] = i;
                    continue;
                }

                if (expr.Kind != ExprKind.Function ||
                    expr.Over != null ||
                    expr.Filter != null ||
                    expr.Distinct ||
                    !SqlCompilerUtilities.AggNames.Contains(expr.Name ?? ""))
                {
                    return false;
                }

                int argCount;
                int argOffset;
                if (IsCountStarExpr(expr))
                {
                    argCount = 0;
                    argOffset = 0;
                }
                else
                {
                    if (expr.Args == null)
                        return false;

                    argCount = expr.Args.Count;
                    for (int arg = 0; arg < argCount; arg++)
                    {
                        if (!CanCompileSingleTableExpression(expr.Args[arg], from, table))
                            return false;
                    }

                    if (argCount == 1)
                    {
                        string argKey = StatementSerializer.ExprToSql(expr.Args[0]);
                        if (!singleArgSlots.TryGetValue(argKey, out argOffset))
                        {
                            argOffset = argSlotCount++;
                            singleArgSlots[argKey] = argOffset;
                        }
                    }
                    else
                    {
                        argOffset = argSlotCount;
                        argSlotCount += argCount;
                    }
                }

                funcs.Add(new GroupAggFuncSpec
                {
                    FunctionName = expr.Name ?? "count",
                    ArgCount = argCount,
                    ArgOffset = argOffset,
                    ResultColumnIndex = i,
                    FastKind = ToGroupAggFastKind(expr.Name, argCount)
                });
            }

            if (funcs.Count == 0)
                return false;

            if (!TryMapGroupOrderBy(select, out orderByResultColumns))
                return false;

            spec = new GroupAggSpec
            {
                StateId = 0,
                KeyCount = select.GroupBy.Count,
                ArgSlotCount = argSlotCount,
                Functions = funcs.ToArray(),
                GroupKeyResultColumns = groupKeyResultColumns
            };
            return true;
        }

        private static int FindGroupKeyIndex(Select select, Expr expr)
        {
            string exprSql = StatementSerializer.ExprToSql(expr);
            for (int i = 0; i < select.GroupBy!.Count; i++)
            {
                if (string.Equals(exprSql, StatementSerializer.ExprToSql(select.GroupBy[i]), StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
        }

        private static bool TryMapGroupOrderBy(Select select, out int[] orderByResultColumns)
        {
            orderByResultColumns = [];
            if (select.OrderBy is not { Count: > 0 })
                return true;

            orderByResultColumns = new int[select.OrderBy.Count];
            for (int i = 0; i < select.OrderBy.Count; i++)
            {
                int projectionIndex = FindProjectionIndexForOrderBy(select, select.OrderBy[i].Expr);
                if (projectionIndex < 0)
                    return false;
                orderByResultColumns[i] = projectionIndex;
            }

            return true;
        }

        private static int FindProjectionIndexForOrderBy(Select select, Expr expr)
        {
            if (expr.Kind == ExprKind.Lit_Int && expr.IntVal >= 1 && expr.IntVal <= select.Columns.Count)
                return (int)expr.IntVal - 1;

            if (expr.Kind == ExprKind.Column && !string.IsNullOrEmpty(expr.Name))
            {
                for (int i = 0; i < select.Columns.Count; i++)
                {
                    if (string.Equals(select.Columns[i].Alias, expr.Name, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            string orderSql = StatementSerializer.ExprToSql(expr);
            for (int i = 0; i < select.Columns.Count; i++)
            {
                var projection = select.Columns[i].Expression;
                if (projection != null &&
                    string.Equals(orderSql, StatementSerializer.ExprToSql(projection), StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }

        private static GroupAggFastKind ToGroupAggFastKind(string? name, int argCount)
            => name?.ToLowerInvariant() switch
            {
                "count" => argCount == 0 ? GroupAggFastKind.CountAll : GroupAggFastKind.CountNonNull,
                "sum" => GroupAggFastKind.Sum,
                "avg" => GroupAggFastKind.Avg,
                "min" => GroupAggFastKind.Min,
                "max" => GroupAggFastKind.Max,
                _ => GroupAggFastKind.None
            };

        private static bool IsCountStarExpr(Expr? expr)
            => expr?.Kind == ExprKind.Function &&
               string.Equals(expr.Name, "COUNT", StringComparison.OrdinalIgnoreCase) &&
               expr.Over == null &&
               expr.Filter == null &&
               !expr.Distinct &&
               expr.Args is { Count: 1 } &&
               expr.Args[0].Kind == ExprKind.Star;

        private static SatsaviAggFastKind ToFastAggregateKind(string? name)
            => name?.ToLowerInvariant() switch
            {
                "count" => SatsaviAggFastKind.Count,
                "sum" => SatsaviAggFastKind.Sum,
                "total" => SatsaviAggFastKind.Total,
                "avg" => SatsaviAggFastKind.Avg,
                "min" => SatsaviAggFastKind.Min,
                "max" => SatsaviAggFastKind.Max,
                _ => SatsaviAggFastKind.None
            };
    }
}
