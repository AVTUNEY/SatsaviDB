using System;
using System.Collections.Generic;
using SatsaviDB.Functions;
using SatsaviDB.Vdbe;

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
            foreach (var index in schema.IndexesForTable(table.Name))
            {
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
                    if (column == null)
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
