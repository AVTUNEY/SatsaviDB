using System;
using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

internal static class SelectPlanBuilder
{
    public static SelectPlan Build(Select select, DatabaseSchema schema, bool caseSensitiveLike = false)
        => Build(select, schema, caseSensitiveLike, out _);

    public static SelectPlan Build(Select select, DatabaseSchema schema, bool caseSensitiveLike, out Select plannedSelect)
    {
        plannedSelect = CloneSelectForPlanning(select);
        var joinOrder = JoinOrderPlanner.Plan(plannedSelect, schema);
        if (joinOrder.Reordered)
        {
            if (!JoinOrderPlanner.ApplyBestOrder(plannedSelect, schema))
                throw new SatsaviException("join order planner requested reorder, but reordering could not be applied");
        }

        QueryPlan? singleTableAccessPath = null;
        if (TryBuildSingleTableAccessPath(plannedSelect, schema, caseSensitiveLike, out var accessPath))
            singleTableAccessPath = accessPath;

        var joinStrategies = BuildJoinStrategies(plannedSelect, schema);
        var logical = BuildLogical(plannedSelect, schema);
        var physical = BuildPhysical(plannedSelect, schema, caseSensitiveLike, singleTableAccessPath, joinStrategies);
        PlanCostEstimator.Estimate(physical, schema);
        var plan = new SelectPlan(logical, physical, singleTableAccessPath, joinStrategies, joinOrder);
        PlanInvariantValidator.Validate(plannedSelect, plan, schema);
        return plan;
    }

    public static IReadOnlyList<ExplainPlanRow> Explain(Select select, DatabaseSchema schema, bool caseSensitiveLike = false)
    {
        var plan = Build(select, schema, caseSensitiveLike);
        var rows = new List<ExplainPlanRow>();
        int id = 0;
        EmitPhysicalRows(plan.Physical, parent: 0, rows, ref id);
        return rows;
    }

    public static bool TryGetSingleTableAccessPath(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        out QueryPlan accessPath)
        => TryBuildSingleTableAccessPath(select, schema, caseSensitiveLike, out accessPath);

    public static PhysicalPlanKind[] GetJoinStrategies(Select select, DatabaseSchema schema)
        => BuildJoinStrategies(select, schema);

    private static bool TryBuildSingleTableAccessPath(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        out QueryPlan accessPath)
    {
        accessPath = new QueryPlan();
        if (!CanPushSingleTableWhere(select))
            return false;

        var item = select.From[0];
        var table = schema.FindTable(item.TableName!, item.SchemaName ?? "main");
        if (table == null)
            return false;

        string alias = item.Alias ?? item.TableName!;
        accessPath = BuildAccessPath(table, alias, select.Where, schema, caseSensitiveLike);
        return true;
    }

    private static PhysicalPlanKind[] BuildJoinStrategies(Select select, DatabaseSchema schema)
    {
        var strategies = new PhysicalPlanKind[Math.Max(select.From.Count, 1)];
        if (strategies.Length > 0)
            strategies[0] = PhysicalPlanKind.TableScan;

        for (int i = 1; i < select.From.Count; i++)
            strategies[i] = ChooseJoinKind(select.From[i], schema);

        return strategies;
    }

    private static RelationalPlanNode BuildLogical(Select select, DatabaseSchema schema)
    {
        RelationalPlanNode input;

        if (select.Prior != null || select.CompoundOp != CompoundOp.None)
        {
            input = new RelationalPlanNode(RelationalPlanKind.Compound, $"LOGICAL COMPOUND {select.CompoundOp}");
            if (select.Prior != null)
                input.Add(BuildLogical(select.Prior, schema));
        }
        else
        {
            input = BuildLogicalFrom(select, schema);
        }

        if (select.Where != null)
            input = new RelationalPlanNode(RelationalPlanKind.Filter, $"LOGICAL FILTER {ExprSql(select.Where)}")
            {
                Predicate = select.Where
            }.Add(input);

        if ((select.GroupBy != null && select.GroupBy.Count > 0) || HasAggregateProjection(select))
        {
            string keys = select.GroupBy == null || select.GroupBy.Count == 0
                ? "global"
                : string.Join(", ", select.GroupBy.Select(ExprSql));
            input = new RelationalPlanNode(RelationalPlanKind.Aggregate, $"LOGICAL AGGREGATE group by {keys}").Add(input);
        }

        if (select.Distinct)
            input = new RelationalPlanNode(RelationalPlanKind.Distinct, "LOGICAL DISTINCT").Add(input);

        if (select.OrderBy != null && select.OrderBy.Count > 0)
        {
            string keys = string.Join(", ", select.OrderBy.Select(o => ExprSql(o.Expr) + (o.Desc ? " DESC" : "")));
            input = new RelationalPlanNode(RelationalPlanKind.Sort, $"LOGICAL SORT {keys}").Add(input);
        }

        if (select.Limit != null || select.Offset != null)
            input = new RelationalPlanNode(RelationalPlanKind.Limit, "LOGICAL LIMIT/OFFSET").Add(input);

        return new RelationalPlanNode(RelationalPlanKind.Project, $"LOGICAL PROJECT {select.Columns.Count} column(s)").Add(input);
    }

    private static RelationalPlanNode BuildLogicalFrom(Select select, DatabaseSchema schema)
    {
        if (select.From.Count == 0)
            return new RelationalPlanNode(RelationalPlanKind.Scan, "LOGICAL CONSTANT ROW");

        var current = BuildLogicalSource(select.From[0], schema);
        for (int i = 1; i < select.From.Count; i++)
        {
            var item = select.From[i];
            var join = new RelationalPlanNode(RelationalPlanKind.Join, $"LOGICAL {JoinName(item.Join)} JOIN")
            {
                Predicate = item.JoinOn
            };
            join.Add(current);
            join.Add(BuildLogicalSource(item, schema));
            current = join;
        }

        return current;
    }

    private static RelationalPlanNode BuildLogicalSource(FromItem item, DatabaseSchema schema)
    {
        if (item.ValuesList != null)
            return new RelationalPlanNode(RelationalPlanKind.Values, $"LOGICAL VALUES {item.ValuesList.Count} row(s)")
            {
                Source = item
            };

        if (item.FuncName != null)
            return new RelationalPlanNode(RelationalPlanKind.TableValuedFunction, $"LOGICAL TVF {item.FuncName}")
            {
                Source = item
            };

        if (item.SubSelect != null)
            return new RelationalPlanNode(RelationalPlanKind.Subquery, $"LOGICAL SUBQUERY {item.Alias ?? ""}".Trim())
            {
                Source = item,
                Select = item.SubSelect
            }.Add(BuildLogical(item.SubSelect, schema));

        var table = item.TableName == null ? null : schema.FindTable(item.TableName, item.SchemaName ?? "main");
        string name = item.TableName ?? "constant";
        string alias = item.Alias != null && !string.Equals(item.Alias, name, StringComparison.OrdinalIgnoreCase)
            ? $" AS {item.Alias}"
            : "";
        return new RelationalPlanNode(RelationalPlanKind.Scan, $"LOGICAL SCAN {name}{alias}")
        {
            Table = table,
            Source = item
        };
    }

    private static PhysicalPlanNode BuildPhysical(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        QueryPlan? singleTableAccessPath,
        IReadOnlyList<PhysicalPlanKind> joinStrategies)
    {
        PhysicalPlanNode input;

        if (select.Prior != null || select.CompoundOp != CompoundOp.None)
        {
            input = new PhysicalPlanNode(PhysicalPlanKind.Compound, $"COMPOUND {select.CompoundOp}");
            if (select.Prior != null)
                input.Add(BuildPhysical(
                    select.Prior,
                    schema,
                    caseSensitiveLike,
                    singleTableAccessPath: null,
                    BuildJoinStrategies(select.Prior, schema)));
        }
        else
        {
            input = BuildPhysicalFrom(select, schema, caseSensitiveLike, singleTableAccessPath, joinStrategies);
        }

        if (select.Where != null && !CanPushSingleTableWhere(select))
            input = new PhysicalPlanNode(PhysicalPlanKind.Filter, $"FILTER {ExprSql(select.Where)}")
            {
                Predicate = select.Where
            }.Add(input);

        if ((select.GroupBy != null && select.GroupBy.Count > 0) || HasAggregateProjection(select))
        {
            string keys = select.GroupBy == null || select.GroupBy.Count == 0
                ? "global"
                : string.Join(", ", select.GroupBy.Select(ExprSql));
            var strategy = select.GroupBy == null || select.GroupBy.Count == 0
                ? PhysicalAggregateStrategy.Scalar
                : PhysicalAggregateStrategy.Hash;
            input = new PhysicalPlanNode(
                PhysicalPlanKind.Aggregate,
                $"{AggregateStrategyName(strategy)} AGGREGATE group by {keys}")
            {
                AggregateStrategy = strategy,
            }.Add(input);
        }

        if (select.Distinct)
            input = new PhysicalPlanNode(PhysicalPlanKind.Distinct, "DISTINCT").Add(input);

        if (select.OrderBy != null && select.OrderBy.Count > 0)
        {
            string keys = string.Join(", ", select.OrderBy.Select(o => ExprSql(o.Expr) + (o.Desc ? " DESC" : "")));
            input = new PhysicalPlanNode(PhysicalPlanKind.Sort, $"SORT {keys}").Add(input);
        }

        if (select.Limit != null || select.Offset != null)
            input = new PhysicalPlanNode(PhysicalPlanKind.Limit, "LIMIT/OFFSET").Add(input);

        return new PhysicalPlanNode(PhysicalPlanKind.Project, $"PROJECT {select.Columns.Count} column(s)").Add(input);
    }

    private static PhysicalPlanNode BuildPhysicalFrom(
        Select select,
        DatabaseSchema schema,
        bool caseSensitiveLike,
        QueryPlan? singleTableAccessPath,
        IReadOnlyList<PhysicalPlanKind> joinStrategies)
    {
        if (select.From.Count == 0)
            return new PhysicalPlanNode(PhysicalPlanKind.TableScan, "SCAN CONSTANT ROW");

        bool pushWhereToOnlyTable = CanPushSingleTableWhere(select);
        var current = BuildPhysicalSource(
            select.From[0],
            schema,
            pushWhereToOnlyTable ? select.Where : null,
            caseSensitiveLike,
            singleTableAccessPath);

        for (int i = 1; i < select.From.Count; i++)
        {
            var item = select.From[i];
            var joinKind = i < joinStrategies.Count ? joinStrategies[i] : PhysicalPlanKind.NestedLoopJoin;
            var join = new PhysicalPlanNode(joinKind, $"{PhysicalJoinName(joinKind)} {JoinName(item.Join)}")
            {
                Predicate = item.JoinOn
            };
            join.Add(current);
            join.Add(BuildPhysicalSource(item, schema, null, caseSensitiveLike, plannedAccessPath: null));
            current = join;
        }

        return current;
    }

    private static PhysicalPlanNode BuildPhysicalSource(
        FromItem item,
        DatabaseSchema schema,
        Expr? pushedWhere,
        bool caseSensitiveLike,
        QueryPlan? plannedAccessPath)
    {
        if (item.ValuesList != null)
            return new PhysicalPlanNode(PhysicalPlanKind.ValuesScan, $"SCAN VALUES {item.ValuesList.Count} row(s)");

        if (item.FuncName != null)
            return new PhysicalPlanNode(PhysicalPlanKind.TableValuedFunctionScan, $"SCAN TVF {item.FuncName}");

        if (item.SubSelect != null)
            return new PhysicalPlanNode(PhysicalPlanKind.SubqueryScan, $"SCAN SUBQUERY {item.Alias ?? ""}".Trim())
                .Add(BuildPhysical(
                    item.SubSelect,
                    schema,
                    caseSensitiveLike,
                    singleTableAccessPath: null,
                    BuildJoinStrategies(item.SubSelect, schema)));

        if (item.TableName == null)
            return new PhysicalPlanNode(PhysicalPlanKind.TableScan, "SCAN CONSTANT ROW");

        var table = schema.FindTable(item.TableName, item.SchemaName ?? "main");
        string alias = item.Alias ?? item.TableName;
        if (table == null)
            return new PhysicalPlanNode(PhysicalPlanKind.TableScan, $"SCAN {item.TableName}");

        var accessPath = plannedAccessPath ?? BuildAccessPath(table, alias, pushedWhere, schema, caseSensitiveLike);
        return CreateScanNode(table, alias, accessPath);
    }

    private static QueryPlan BuildAccessPath(
        TableInfo table,
        string alias,
        Expr? where,
        DatabaseSchema schema,
        bool caseSensitiveLike)
    {
        var terms = QueryPlanningHelpers.CollectWhereTerms(where);
        return PhysicalSelectCompiler.SelectQueryPlan(terms, alias, table, schema, caseSensitiveLike, where);
    }

    private static PhysicalPlanNode CreateScanNode(TableInfo table, string alias, QueryPlan accessPath)
    {
        string tableName = string.Equals(alias, table.Name, StringComparison.OrdinalIgnoreCase)
            ? table.Name
            : $"{table.Name} AS {alias}";

        return accessPath.Type switch
        {
            QueryPlan.PlanType.RowidEquality => new PhysicalPlanNode(
                PhysicalPlanKind.RowidSeek,
                $"SEARCH {tableName} USING INTEGER PRIMARY KEY")
            { Table = table, AccessPath = accessPath, EstimatedRows = 1, EstimatedCost = 1 },

            QueryPlan.PlanType.RowidRange => new PhysicalPlanNode(
                PhysicalPlanKind.RowidRangeScan,
                $"SEARCH {tableName} USING INTEGER PRIMARY KEY RANGE")
            { Table = table, AccessPath = accessPath },

            QueryPlan.PlanType.IndexEquality => new PhysicalPlanNode(
                PhysicalPlanKind.IndexSeek,
                $"SEARCH {tableName} USING INDEX {accessPath.IndexName} ({DescribeTerms(accessPath)})")
            { Table = table, AccessPath = accessPath },

            QueryPlan.PlanType.IndexRange => new PhysicalPlanNode(
                PhysicalPlanKind.IndexRangeScan,
                $"SEARCH {tableName} USING INDEX {accessPath.IndexName} RANGE ({DescribeTerms(accessPath)})")
            { Table = table, AccessPath = accessPath },

            QueryPlan.PlanType.IndexIsNull => new PhysicalPlanNode(
                PhysicalPlanKind.IndexSeek,
                $"SEARCH {tableName} USING INDEX {accessPath.IndexName} IS NULL")
            { Table = table, AccessPath = accessPath },

            QueryPlan.PlanType.IndexMultiPoint => new PhysicalPlanNode(
                PhysicalPlanKind.IndexMultiPointScan,
                $"SEARCH {tableName} USING INDEX {accessPath.IndexName} MULTI-POINT")
            { Table = table, AccessPath = accessPath },

            QueryPlan.PlanType.IndexLikePrefixRange => new PhysicalPlanNode(
                PhysicalPlanKind.IndexLikePrefixRangeScan,
                $"SEARCH {tableName} USING INDEX {accessPath.IndexName} LIKE PREFIX")
            { Table = table, AccessPath = accessPath },

            _ => new PhysicalPlanNode(PhysicalPlanKind.TableScan, $"SCAN {tableName}")
            { Table = table, AccessPath = accessPath }
        };
    }

    private static bool CanPushSingleTableWhere(Select select)
        => select.Where != null &&
           select.From.Count == 1 &&
           select.From[0].TableName != null &&
           select.From[0].SubSelect == null &&
           select.From[0].ValuesList == null &&
           select.From[0].FuncName == null;

    private static PhysicalPlanKind ChooseJoinKind(FromItem item, DatabaseSchema schema)
    {
        if (item.JoinOn == null)
            return PhysicalPlanKind.NestedLoopJoin;

        var innerTable = item.TableName == null ? null : schema.FindTable(item.TableName, item.SchemaName ?? "main");
        string innerAlias = item.Alias ?? item.TableName ?? "";

        if (innerTable != null && TryFindInnerEqualityColumn(item.JoinOn, innerAlias, innerTable, out var innerColumnName))
        {
            var innerColumn = innerTable.FindColumn(innerColumnName);
            if (innerColumn != null && QueryPlanningHelpers.IsIntegerPrimaryKey(innerColumn) && !innerTable.WithoutRowid)
                return PhysicalPlanKind.RowidLookupJoin;

            foreach (var index in schema.IndexesForTable(innerTable))
            {
                if (index.HasCollatedKeyColumns) continue;
                if (index.Columns.Count > 0 &&
                    string.Equals(index.Columns[0], innerColumnName, StringComparison.OrdinalIgnoreCase))
                    return PhysicalPlanKind.IndexedJoin;
            }
        }

        if (IsEqualityJoin(item.JoinOn))
            return PhysicalPlanKind.HashJoin;

        return PhysicalPlanKind.NestedLoopJoin;
    }

    private static bool TryFindInnerEqualityColumn(
        Expr expr,
        string innerAlias,
        TableInfo innerTable,
        out string columnName)
    {
        columnName = "";
        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "=", StringComparison.OrdinalIgnoreCase) &&
            expr.Args is { Count: >= 2 })
        {
            if (IsColumnFromInner(expr.Args[0], innerAlias, innerTable))
            {
                columnName = expr.Args[0].Name ?? "";
                return columnName.Length > 0;
            }

            if (IsColumnFromInner(expr.Args[1], innerAlias, innerTable))
            {
                columnName = expr.Args[1].Name ?? "";
                return columnName.Length > 0;
            }
        }

        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expr.Args != null)
        {
            foreach (var arg in expr.Args)
                if (TryFindInnerEqualityColumn(arg, innerAlias, innerTable, out columnName))
                    return true;
        }

        return false;
    }

    private static bool IsColumnFromInner(Expr expr, string innerAlias, TableInfo innerTable)
    {
        if (expr.Kind != ExprKind.Column || string.IsNullOrEmpty(expr.Name))
            return false;

        if (string.IsNullOrEmpty(expr.TableName))
            return innerTable.FindColumn(expr.Name) != null;

        return string.Equals(expr.TableName, innerAlias, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(expr.TableName, innerTable.Name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsEqualityJoin(Expr expr)
    {
        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "=", StringComparison.OrdinalIgnoreCase))
            return true;
        if (expr.Kind == ExprKind.Binary &&
            string.Equals(expr.Name, "AND", StringComparison.OrdinalIgnoreCase) &&
            expr.Args != null)
            return expr.Args.Any(IsEqualityJoin);
        return false;
    }

    private static string JoinName(JoinType join)
    {
        if ((join & JoinType.Full) != 0) return "FULL";
        if ((join & JoinType.Right) != 0) return "RIGHT";
        if ((join & JoinType.Left) != 0) return "LEFT";
        if ((join & JoinType.Cross) != 0) return "CROSS";
        if ((join & JoinType.Natural) != 0) return "NATURAL";
        return "INNER";
    }

    private static string PhysicalJoinName(PhysicalPlanKind kind) => kind switch
    {
        PhysicalPlanKind.HashJoin => "HASH JOIN",
        PhysicalPlanKind.IndexedJoin => "INDEXED JOIN",
        PhysicalPlanKind.RowidLookupJoin => "ROWID LOOKUP JOIN",
        _ => "NESTED LOOP JOIN"
    };

    private static string AggregateStrategyName(PhysicalAggregateStrategy strategy) => strategy switch
    {
        PhysicalAggregateStrategy.Scalar => "SCALAR",
        PhysicalAggregateStrategy.Streaming => "STREAMING",
        PhysicalAggregateStrategy.Hash => "HASH",
        _ => "UNKNOWN"
    };

    private static string DescribeTerms(QueryPlan plan)
    {
        if (plan.IndexPrefixTerms is { Count: > 0 })
            return string.Join(" AND ", plan.IndexPrefixTerms.Select(t => $"{t.ColName}{t.Op}?"));
        if (plan.EqualityTerm != null)
            return $"{plan.EqualityTerm.Value.ColName}=?";
        if (plan.LowerBound != null && plan.UpperBound != null)
            return $"{plan.LowerBound.Value.ColName}{plan.LowerOp}? AND {plan.UpperBound.Value.ColName}{plan.UpperOp}?";
        if (plan.LowerBound != null)
            return $"{plan.LowerBound.Value.ColName}{plan.LowerOp}?";
        if (plan.UpperBound != null)
            return $"{plan.UpperBound.Value.ColName}{plan.UpperOp}?";
        return "key";
    }

    private static void EmitPhysicalRows(
        PhysicalPlanNode node,
        int parent,
        List<ExplainPlanRow> rows,
        ref int nextId)
    {
        int id = ++nextId;
        rows.Add(new ExplainPlanRow(id, parent, FormatExplainDetail(node)));
        foreach (var child in node.Children)
            EmitPhysicalRows(child, id, rows, ref nextId);
    }

    private static string FormatExplainDetail(PhysicalPlanNode node)
    {
        if (node.EstimatedRows < 0 || node.EstimatedCost < 0)
            return node.Detail;

        return $"{node.Detail} (rows={node.EstimatedRows}, cost={node.EstimatedCost:0.##})";
    }

    private static bool HasAggregateProjection(Select select)
    {
        foreach (var column in select.Columns)
            if (column.Expression != null && SqlCompilerUtilities.ContainsAggCall(column.Expression))
                return true;
        return false;
    }

    private static string ExprSql(Expr expr) => StatementSerializer.ExprToSql(expr);

    private static Select CloneSelectForPlanning(Select select)
        => new()
        {
            Distinct = select.Distinct,
            All = select.All,
            Columns = select.Columns,
            From = select.From.Select(CloneFromItemForPlanning).ToList(),
            Where = select.Where,
            GroupBy = select.GroupBy,
            Having = select.Having,
            OrderBy = select.OrderBy,
            Limit = select.Limit,
            Offset = select.Offset,
            WithTies = select.WithTies,
            CompoundOp = select.CompoundOp,
            Prior = select.Prior,
            Ctes = select.Ctes,
            WindowDefs = select.WindowDefs,
        };

    private static FromItem CloneFromItemForPlanning(FromItem item)
        => new()
        {
            TableName = item.TableName,
            SchemaName = item.SchemaName,
            Alias = item.Alias,
            SubSelect = item.SubSelect,
            ValuesList = item.ValuesList,
            ValuesColumns = item.ValuesColumns,
            Join = item.Join,
            JoinOn = item.JoinOn,
            JoinUsing = item.JoinUsing,
            FuncName = item.FuncName,
            FuncArgs = item.FuncArgs,
        };

}
