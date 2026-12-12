using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class LogicalPlanBuilderTests
{
    [Fact]
    public void Build_CreatesProjectFilterScanForSimpleWhere()
    {
        var schema = SchemaWith(
            Table("users", Column("id", "INT", primaryKey: true), Column("name", "TEXT"), Column("age", "INT")));
        var bound = Bind(schema, "SELECT u.name, u.age FROM users u WHERE u.age > 20");

        var plan = LogicalPlanBuilder.Build(bound);

        Assert.Equal(LogicalPlanKind.Project, plan.Root.Kind);
        Assert.Equal(2, plan.Root.Projections.Count);
        var filter = Assert.Single(plan.Root.Children);
        Assert.Equal(LogicalPlanKind.Filter, filter.Kind);
        Assert.Equal(">", filter.Predicate!.Name);
        var scan = Assert.Single(filter.Children);
        Assert.Equal(LogicalPlanKind.Scan, scan.Kind);
        Assert.Equal("users", scan.Table!.TableName);
        Assert.Equal("u", scan.Table.Alias);
        Assert.Equal(new[] { "name", "age" }, plan.Root.Properties.OutputSchema.Select(c => c.ColumnName).ToArray());
        Assert.Equal(new[] { "age", "name" },
            plan.Root.Properties.ReferencedColumns.Select(c => c.ColumnName).OrderBy(x => x).ToArray());
    }

    [Fact]
    public void Build_CreatesLeftDeepJoinTree()
    {
        var schema = SchemaWith(
            Table("users", Column("id", "INT"), Column("name", "TEXT")),
            Table("orders", Column("id", "INT"), Column("user_id", "INT"), Column("total", "INT")));
        var bound = Bind(schema,
            "SELECT u.name, o.total FROM users u JOIN orders o ON o.user_id = u.id");

        var plan = LogicalPlanBuilder.Build(bound);

        var join = Assert.Single(plan.Root.Children);
        Assert.Equal(LogicalPlanKind.Join, join.Kind);
        Assert.Equal("=", join.Predicate!.Name);
        Assert.Equal(LogicalPlanKind.Scan, join.Children[0].Kind);
        Assert.Equal("users", join.Children[0].Table!.TableName);
        Assert.Equal(LogicalPlanKind.Scan, join.Children[1].Kind);
        Assert.Equal("orders", join.Children[1].Table!.TableName);
        Assert.Equal(new[] { "id", "name", "total", "user_id" },
            plan.Root.Properties.ReferencedColumns.Select(c => c.ColumnName).OrderBy(x => x).ToArray());
    }

    [Fact]
    public void Build_AddsPrimaryKeyUniqueKeyWhenProjected()
    {
        var schema = SchemaWith(
            Table("users", Column("id", "INT", primaryKey: true), Column("name", "TEXT")));
        var bound = Bind(schema, "SELECT id, name FROM users");

        var plan = LogicalPlanBuilder.Build(bound);

        var key = Assert.Single(plan.Root.Properties.UniqueKeys);
        Assert.Equal("id", Assert.Single(key.Columns).ColumnName);
    }

    [Fact]
    public void Build_DropsPrimaryKeyUniqueKeyWhenNotProjected()
    {
        var schema = SchemaWith(
            Table("users", Column("id", "INT", primaryKey: true), Column("name", "TEXT")));
        var bound = Bind(schema, "SELECT name FROM users");

        var plan = LogicalPlanBuilder.Build(bound);

        Assert.Empty(plan.Root.Properties.UniqueKeys);
    }

    [Fact]
    public void Prune_RemovesUnusedScanColumnsButKeepsFilterColumns()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT"),
                Column("email", "TEXT")));
        var bound = Bind(schema, "SELECT name FROM users WHERE age > 20");

        var plan = new LogicalOptimizer().Optimize(bound);

        Assert.Equal(new[] { "name" }, plan.Root.OutputColumns.Select(c => c.ColumnName).ToArray());
        Assert.Empty(plan.Root.Properties.UniqueKeys);

        var filter = Assert.Single(plan.Root.Children);
        Assert.Equal(new[] { "name", "age" }, filter.OutputColumns.Select(c => c.ColumnName).ToArray());

        var scan = Assert.Single(filter.Children);
        Assert.Equal(LogicalPlanKind.Scan, scan.Kind);
        Assert.Equal(new[] { "name", "age" }, scan.OutputColumns.Select(c => c.ColumnName).ToArray());
    }

    [Fact]
    public void Prune_PreservesPrimaryKeyUniquenessWhenProjected()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT"),
                Column("email", "TEXT")));
        var bound = Bind(schema, "SELECT id, name FROM users WHERE age > 20");

        var plan = new LogicalOptimizer().Optimize(bound);

        var key = Assert.Single(plan.Root.Properties.UniqueKeys);
        Assert.Equal("id", Assert.Single(key.Columns).ColumnName);

        var scan = Assert.Single(Assert.Single(plan.Root.Children).Children);
        Assert.Equal(new[] { "id", "name", "age" }, scan.OutputColumns.Select(c => c.ColumnName).ToArray());
    }

    [Fact]
    public void Prune_SplitsRequiredColumnsAcrossJoinInputs()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("email", "TEXT")),
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("user_id", "INT"),
                Column("total", "INT"),
                Column("status", "TEXT")));
        var bound = Bind(schema,
            "SELECT u.name FROM users u JOIN orders o ON o.user_id = u.id WHERE o.total > 10");

        var result = new LogicalOptimizer().OptimizeWithTrace(bound);
        var plan = result.OptimizedPlan;

        var join = Assert.Single(plan.Root.Children);
        Assert.Equal(LogicalPlanKind.Join, join.Kind);
        Assert.Equal(new[] { "id", "name" }, join.Children[0].OutputColumns.Select(c => c.ColumnName).ToArray());
        var rightFilter = join.Children[1];
        Assert.Equal(LogicalPlanKind.Filter, rightFilter.Kind);
        Assert.Equal(new[] { "user_id", "total" }, rightFilter.OutputColumns.Select(c => c.ColumnName).ToArray());
        Assert.Equal(new[] { "name" }, plan.Root.OutputColumns.Select(c => c.ColumnName).ToArray());

        Assert.Equal(new[] { "predicate pushdown", "projection pruning" },
            result.Steps.Select(s => s.RuleName).ToArray());
        Assert.Contains(result.Steps, s => s.RuleName == "projection pruning" && s.Changed);
    }

    [Fact]
    public void Optimize_PushesSingleTablePredicatesBelowInnerJoin()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")),
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("user_id", "INT"),
                Column("total", "INT"),
                Column("status", "TEXT")));
        var bound = Bind(schema,
            "SELECT u.name FROM users u JOIN orders o ON o.user_id = u.id WHERE u.age > 20 AND o.total > 10");

        var result = new LogicalOptimizer().OptimizeWithTrace(bound);
        var plan = result.OptimizedPlan;

        var join = Assert.Single(plan.Root.Children);
        Assert.Equal(LogicalPlanKind.Join, join.Kind);

        var leftFilter = join.Children[0];
        var rightFilter = join.Children[1];
        Assert.Equal(LogicalPlanKind.Filter, leftFilter.Kind);
        Assert.Equal(LogicalPlanKind.Filter, rightFilter.Kind);
        Assert.Equal(">", leftFilter.Predicate!.Name);
        Assert.Equal(">", rightFilter.Predicate!.Name);
        Assert.Equal(new[] { "id", "name", "age" },
            Assert.Single(leftFilter.Children).OutputColumns.Select(c => c.ColumnName).ToArray());
        Assert.Equal(new[] { "user_id", "total" },
            Assert.Single(rightFilter.Children).OutputColumns.Select(c => c.ColumnName).ToArray());
        Assert.Contains(result.Steps, s => s.RuleName == "predicate pushdown" && s.Changed);
    }

    [Fact]
    public void Optimize_KeepsCrossTablePredicatesAboveJoin()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")),
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("user_id", "INT"),
                Column("total", "INT")));
        var bound = Bind(schema,
            "SELECT u.name FROM users u JOIN orders o ON o.user_id = u.id WHERE u.age > 20 AND u.id = o.user_id");

        var plan = new LogicalOptimizer().Optimize(bound);

        var filter = Assert.Single(plan.Root.Children);
        Assert.Equal(LogicalPlanKind.Filter, filter.Kind);
        Assert.Equal("=", filter.Predicate!.Name);

        var join = Assert.Single(filter.Children);
        Assert.Equal(LogicalPlanKind.Join, join.Kind);
        Assert.Equal(LogicalPlanKind.Filter, join.Children[0].Kind);
        Assert.Equal(LogicalPlanKind.Scan, join.Children[1].Kind);
    }

    [Fact]
    public void Optimize_AddsSortAndLimitBelowProject()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT name FROM users WHERE age > 20 ORDER BY name LIMIT 5");

        var plan = new LogicalOptimizer().Optimize(bound);

        Assert.Equal(LogicalPlanKind.Project, plan.Root.Kind);
        var limit = Assert.Single(plan.Root.Children);
        Assert.Equal(LogicalPlanKind.Limit, limit.Kind);
        Assert.NotNull(limit.Limit);

        var sort = Assert.Single(limit.Children);
        Assert.Equal(LogicalPlanKind.Sort, sort.Kind);
        Assert.Equal("name", Assert.Single(sort.OrderBy).Expression.Column!.ColumnName);

        var filter = Assert.Single(sort.Children);
        Assert.Equal(LogicalPlanKind.Filter, filter.Kind);
        var scan = Assert.Single(filter.Children);
        Assert.Equal(new[] { "name", "age" }, scan.OutputColumns.Select(c => c.ColumnName).ToArray());
    }

    [Fact]
    public void Optimize_AddsAggregateBelowSortAndLimit()
    {
        var schema = SchemaWith(
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("customer_id", "INT"),
                Column("amount", "INT")));
        var bound = Bind(schema,
            "SELECT customer_id, COUNT(*), SUM(amount) FROM orders GROUP BY customer_id HAVING SUM(amount) > 10 ORDER BY customer_id LIMIT 5");

        var plan = new LogicalOptimizer().Optimize(bound);

        var limit = Assert.Single(plan.Root.Children);
        Assert.Equal(LogicalPlanKind.Limit, limit.Kind);
        var sort = Assert.Single(limit.Children);
        Assert.Equal(LogicalPlanKind.Sort, sort.Kind);
        var aggregate = Assert.Single(sort.Children);
        Assert.Equal(LogicalPlanKind.Aggregate, aggregate.Kind);
        Assert.Equal("customer_id", Assert.Single(aggregate.GroupBy).Column!.ColumnName);
        Assert.Equal(new[] { "COUNT", "SUM" }, aggregate.Aggregates.Select(a => a.Name).ToArray());
        Assert.NotNull(aggregate.Predicate);

        var scan = Assert.Single(aggregate.Children);
        Assert.Equal(new[] { "amount", "customer_id" },
            scan.OutputColumns.Select(c => c.ColumnName).OrderBy(x => x).ToArray());
    }

    [Fact]
    public void Optimize_AddsDistinctBelowSortAndLimit()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT DISTINCT age FROM users WHERE age > 20 ORDER BY age LIMIT 5");

        var plan = new LogicalOptimizer().Optimize(bound);

        var limit = Assert.Single(plan.Root.Children);
        Assert.Equal(LogicalPlanKind.Limit, limit.Kind);
        var sort = Assert.Single(limit.Children);
        Assert.Equal(LogicalPlanKind.Sort, sort.Kind);
        var distinct = Assert.Single(sort.Children);
        Assert.Equal(LogicalPlanKind.Distinct, distinct.Kind);
        var filter = Assert.Single(distinct.Children);
        Assert.Equal(LogicalPlanKind.Filter, filter.Kind);
    }

    [Fact]
    public void PhysicalPlan_UsesOptimizedLogicalTreeAndHashJoinForEquijoin()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")),
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("user_id", "INT"),
                Column("total", "INT")));
        var bound = Bind(schema,
            "SELECT u.name FROM users u JOIN orders o ON o.user_id = u.id WHERE u.age > 20 AND o.total > 10");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        Assert.Equal(PhysicalPlanKind.Project, physical.Kind);
        var join = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.HashJoin, join.Kind);
        Assert.True(join.EstimatedRows > 0);
        Assert.True(join.EstimatedCost > 0);

        var leftFilter = join.Children[0];
        var rightFilter = join.Children[1];
        Assert.Equal(PhysicalPlanKind.Filter, leftFilter.Kind);
        Assert.Equal(PhysicalPlanKind.Filter, rightFilter.Kind);
        Assert.Equal(PhysicalPlanKind.TableScan, Assert.Single(leftFilter.Children).Kind);
        Assert.Equal(PhysicalPlanKind.TableScan, Assert.Single(rightFilter.Children).Kind);
    }

    [Fact]
    public void PhysicalPlan_MapsSortAndLimit()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT name FROM users WHERE age > 20 ORDER BY name DESC LIMIT 5");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        Assert.Equal(PhysicalPlanKind.Project, physical.Kind);
        var limit = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Limit, limit.Kind);
        var sort = Assert.Single(limit.Children);
        Assert.Equal(PhysicalPlanKind.Sort, sort.Kind);
        Assert.Contains("DESC", sort.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PhysicalPlanKind.Filter, Assert.Single(sort.Children).Kind);
    }

    [Fact]
    public void Explain_DescribesSortAndLimit()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT name FROM users WHERE age > 20 ORDER BY name LIMIT 5");

        var rows = LogicalPhysicalPlanBuilder.Explain(bound, schema);
        var details = rows.Select(r => r.Detail).ToArray();

        Assert.Contains(details, d => d.StartsWith("SORT", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(details, d => d.StartsWith("LIMIT/OFFSET", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PhysicalPlan_MapsAggregate()
    {
        var schema = SchemaWith(
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("customer_id", "INT"),
                Column("amount", "INT")));
        var bound = Bind(schema, "SELECT customer_id, COUNT(*) FROM orders GROUP BY customer_id");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var aggregate = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Aggregate, aggregate.Kind);
        Assert.Equal(PhysicalAggregateStrategy.Hash, aggregate.AggregateStrategy);
        Assert.Contains("group by", aggregate.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(PhysicalPlanKind.TableScan, Assert.Single(aggregate.Children).Kind);
    }

    [Fact]
    public void PhysicalPlan_UsesScalarAggregateForGlobalAggregate()
    {
        var schema = SchemaWith(
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("customer_id", "INT"),
                Column("amount", "INT")));
        var bound = Bind(schema, "SELECT COUNT(*) FROM orders");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var aggregate = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Aggregate, aggregate.Kind);
        Assert.Equal(PhysicalAggregateStrategy.Scalar, aggregate.AggregateStrategy);
        Assert.Contains("SCALAR", aggregate.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PhysicalPlan_UsesStreamingAggregateWhenInputOrderedByGroupKey()
    {
        var schema = SchemaWith(
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("amount", "INT")));
        var bound = Bind(schema, "SELECT id, COUNT(*) FROM orders GROUP BY id");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var aggregate = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Aggregate, aggregate.Kind);
        Assert.Equal(PhysicalAggregateStrategy.Streaming, aggregate.AggregateStrategy);
        Assert.Contains("STREAMING", aggregate.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PhysicalPlan_UsesStreamingAggregateForEqualityPrefixIndexGroupKey()
    {
        var sales = Table("sales",
            Column("id", "INT", primaryKey: true),
            Column("category", "INT"),
            Column("amount", "INT"));
        var schema = SchemaWith(sales);
        schema.AddIndex(Index("idx_sales_category_amount", sales, "category", "amount"));
        var bound = Bind(schema,
            "SELECT amount, COUNT(*) FROM sales WHERE category = 7 GROUP BY amount");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var aggregate = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Aggregate, aggregate.Kind);
        Assert.Equal(PhysicalAggregateStrategy.Streaming, aggregate.AggregateStrategy);
        var filter = Assert.Single(aggregate.Children);
        Assert.Equal(PhysicalPlanKind.Filter, filter.Kind);
        Assert.Equal(PhysicalPlanKind.IndexSeek, Assert.Single(filter.Children).Kind);
    }

    [Fact]
    public void PhysicalPlan_MapsDistinct()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT DISTINCT age FROM users WHERE age > 20");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var distinct = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Distinct, distinct.Kind);
        Assert.Equal(PhysicalPlanKind.Filter, Assert.Single(distinct.Children).Kind);
    }

    [Fact]
    public void PhysicalPlan_UsesNestedLoopForNonEquijoin()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")),
            Table("orders",
                Column("id", "INT", primaryKey: true),
                Column("user_id", "INT"),
                Column("total", "INT")));
        var bound = Bind(schema,
            "SELECT u.name FROM users u JOIN orders o ON u.age > o.total");

        var physical = LogicalPhysicalPlanBuilder.Build(bound);

        var join = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.NestedLoopJoin, join.Kind);
        Assert.Equal(PhysicalPlanKind.TableScan, join.Children[0].Kind);
        Assert.Equal(PhysicalPlanKind.TableScan, join.Children[1].Kind);
    }

    [Fact]
    public void PhysicalPlan_UsesRowidSeekForIntegerPrimaryKeyEquality()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT name FROM users WHERE id = 42");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Filter, filter.Kind);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.RowidSeek, seek.Kind);
        Assert.Equal(QueryPlan.PlanType.RowidEquality, seek.AccessPath!.Type);
        Assert.Equal("id", seek.AccessPath.EqualityTerm!.Value.ColName);
        Assert.True(seek.EstimatedRows > 0);
        Assert.True(seek.EstimatedCost > 0);
    }

    [Fact]
    public void PhysicalPlan_UsesRowidRangeForIntegerPrimaryKeyRange()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT name FROM users WHERE id >= 10 AND id < 20");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Filter, filter.Kind);
        var range = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.RowidRangeScan, range.Kind);
        Assert.Equal(QueryPlan.PlanType.RowidRange, range.AccessPath!.Type);
        Assert.Equal(">=", range.AccessPath.LowerOp);
        Assert.Equal("<", range.AccessPath.UpperOp);
        Assert.Equal("id", range.AccessPath.LowerBound!.Value.ColName);
        Assert.Equal("id", range.AccessPath.UpperBound!.Value.ColName);
    }

    [Fact]
    public void PhysicalPlan_UsesIndexSeekForIndexedColumnEquality()
    {
        var users = Table("users",
            Column("id", "INT", primaryKey: true),
            Column("name", "TEXT"),
            Column("age", "INT"));
        var schema = SchemaWith(users);
        schema.AddIndex(Index("idx_users_age", users, "age"));
        var bound = Bind(schema, "SELECT name FROM users WHERE age = 30");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Filter, filter.Kind);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexSeek, seek.Kind);
        Assert.Equal(QueryPlan.PlanType.IndexEquality, seek.AccessPath!.Type);
        Assert.Equal("idx_users_age", seek.AccessPath.IndexName);
        Assert.Equal("age", Assert.Single(seek.AccessPath.IndexPrefixTerms!).ColName);
    }

    [Fact]
    public void PhysicalPlan_IndexSeekKeepsResidualTerms()
    {
        var users = Table("users",
            Column("id", "INT", primaryKey: true),
            Column("name", "TEXT"),
            Column("age", "INT"));
        var schema = SchemaWith(users);
        schema.AddIndex(Index("idx_users_age", users, "age"));
        var bound = Bind(schema, "SELECT name FROM users WHERE age = 30 AND name = 'alice'");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexSeek, seek.Kind);
        Assert.Equal("age", Assert.Single(seek.AccessPath!.UsedTerms).ColName);
        var residual = Assert.Single(seek.AccessPath.RemainingTerms);
        Assert.Equal("name", residual.ColName);
        Assert.Equal("=", residual.Op);
    }

    [Fact]
    public void PhysicalPlan_IndexAccessExposesOrderingAndCoveredColumns()
    {
        var users = Table("users",
            Column("id", "INT", primaryKey: true),
            Column("name", "TEXT"),
            Column("age", "INT"));
        var schema = SchemaWith(users);
        schema.AddIndex(Index("idx_users_age_name", users, "age", "name"));
        var bound = Bind(schema, "SELECT name FROM users WHERE age = 30");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        var seek = Assert.Single(filter.Children);
        Assert.True(seek.Properties.ReadsFromIndex);
        Assert.Equal(new[] { "age", "name" },
            seek.Properties.ProvidedOrdering.Select(o => o.Column.ColumnName).ToArray());
        Assert.Contains(seek.Properties.CoveredColumns, c => c.ColumnName == "age");
        Assert.Contains(seek.Properties.CoveredColumns, c => c.ColumnName == "name");
        Assert.Contains(seek.Properties.CoveredColumns, c => c.ColumnName == "id");
        Assert.Contains(seek.Properties.EqualityColumns, c => c.ColumnName == "age");
    }

    [Fact]
    public void PhysicalPlan_SortProvidedOrderingPropagatesThroughProject()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT name FROM users ORDER BY name");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var ordering = Assert.Single(physical.Properties.ProvidedOrdering);
        Assert.Equal("name", ordering.Column.ColumnName);
        Assert.False(ordering.Descending);
    }

    [Fact]
    public void PhysicalPlan_RowidOrderingPropagatesThroughLimit()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT")));
        var bound = Bind(schema, "SELECT id FROM users WHERE id >= 10 LIMIT 5");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var ordering = Assert.Single(physical.Properties.ProvidedOrdering);
        Assert.Equal("id", ordering.Column.ColumnName);
    }

    [Fact]
    public void PhysicalPlan_RemovesSortWhenChildProvidesOrdering()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT")));
        var bound = Bind(schema, "SELECT id FROM users WHERE id >= 10 ORDER BY id LIMIT 5");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        Assert.Equal(PhysicalPlanKind.Project, physical.Kind);
        var limit = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Limit, limit.Kind);
        var filter = Assert.Single(limit.Children);
        Assert.Equal(PhysicalPlanKind.Filter, filter.Kind);
        Assert.Equal(PhysicalPlanKind.RowidRangeScan, Assert.Single(filter.Children).Kind);
    }

    [Fact]
    public void PhysicalPlan_KeepsSortWhenChildOrderingDoesNotMatch()
    {
        var schema = SchemaWith(
            Table("users",
                Column("id", "INT", primaryKey: true),
                Column("name", "TEXT"),
                Column("age", "INT")));
        var bound = Bind(schema, "SELECT name FROM users WHERE age > 20 ORDER BY name DESC LIMIT 5");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var limit = Assert.Single(physical.Children);
        var sort = Assert.Single(limit.Children);
        Assert.Equal(PhysicalPlanKind.Sort, sort.Kind);
        Assert.Contains("DESC", sort.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PhysicalPlan_RemovesSortForEqualityPrefixIndexOrdering()
    {
        var sales = Table("sales",
            Column("id", "INT", primaryKey: true),
            Column("category", "INT"),
            Column("amount", "INT"));
        var schema = SchemaWith(sales);
        schema.AddIndex(Index("idx_sales_category_amount", sales, "category", "amount"));
        var bound = Bind(schema, "SELECT amount FROM sales WHERE category = 7 ORDER BY amount LIMIT 5");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var limit = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Limit, limit.Kind);
        var filter = Assert.Single(limit.Children);
        Assert.Equal(PhysicalPlanKind.Filter, filter.Kind);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexSeek, seek.Kind);
        Assert.Equal(new[] { "category" }, seek.Properties.EqualityColumns.Select(c => c.ColumnName).ToArray());
    }

    [Fact]
    public void PhysicalPlan_RemovesSortForMultiColumnEqualityPrefixIndexOrdering()
    {
        var events = Table("events",
            Column("id", "INT", primaryKey: true),
            Column("tenant_id", "INT"),
            Column("kind", "TEXT"),
            Column("created_at", "INT"));
        var schema = SchemaWith(events);
        schema.AddIndex(Index("idx_events_tenant_kind_created", events, "tenant_id", "kind", "created_at"));
        var bound = Bind(schema,
            "SELECT created_at FROM events WHERE tenant_id = 7 AND kind = 'login' ORDER BY created_at LIMIT 5");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var limit = Assert.Single(physical.Children);
        var filter = Assert.Single(limit.Children);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexSeek, seek.Kind);
        Assert.Equal(new[] { "tenant_id", "kind" },
            seek.Properties.EqualityColumns.Select(c => c.ColumnName).ToArray());
    }

    [Fact]
    public void PhysicalPlan_KeepsSortForEqualityPrefixIndexOrderingDirectionMismatch()
    {
        var sales = Table("sales",
            Column("id", "INT", primaryKey: true),
            Column("category", "INT"),
            Column("amount", "INT"));
        var schema = SchemaWith(sales);
        schema.AddIndex(Index("idx_sales_category_amount", sales, "category", "amount"));
        var bound = Bind(schema, "SELECT amount FROM sales WHERE category = 7 ORDER BY amount DESC LIMIT 5");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var limit = Assert.Single(physical.Children);
        var sort = Assert.Single(limit.Children);
        Assert.Equal(PhysicalPlanKind.Sort, sort.Kind);
        var filter = Assert.Single(sort.Children);
        Assert.Equal(PhysicalPlanKind.Filter, filter.Kind);
        Assert.Equal(PhysicalPlanKind.IndexSeek, Assert.Single(filter.Children).Kind);
    }

    [Fact]
    public void PhysicalPlan_StreamingAggregateExposesGroupKeyOrdering()
    {
        var sales = Table("sales",
            Column("id", "INT", primaryKey: true),
            Column("category", "INT"),
            Column("amount", "INT"));
        var schema = SchemaWith(sales);
        schema.AddIndex(Index("idx_sales_category_amount", sales, "category", "amount"));
        var bound = Bind(schema,
            "SELECT category, amount, COUNT(*) FROM sales GROUP BY category, amount");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var aggregate = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Aggregate, aggregate.Kind);
        Assert.Equal(PhysicalAggregateStrategy.Streaming, aggregate.AggregateStrategy);
        Assert.Equal(new[] { "category", "amount" },
            aggregate.Properties.ProvidedOrdering.Select(o => o.Column.ColumnName).ToArray());
        Assert.Equal(PhysicalPlanKind.IndexScan, Assert.Single(aggregate.Children).Kind);
    }

    [Fact]
    public void PhysicalPlan_RemovesSortAfterStreamingAggregateForGroupKeyPrefix()
    {
        var sales = Table("sales",
            Column("id", "INT", primaryKey: true),
            Column("category", "INT"),
            Column("amount", "INT"));
        var schema = SchemaWith(sales);
        schema.AddIndex(Index("idx_sales_category_amount", sales, "category", "amount"));
        var bound = Bind(schema,
            "SELECT category, amount, COUNT(*) FROM sales GROUP BY category, amount ORDER BY category LIMIT 2");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        Assert.Equal(PhysicalPlanKind.Project, physical.Kind);
        var limit = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Limit, limit.Kind);
        var aggregate = Assert.Single(limit.Children);
        Assert.Equal(PhysicalPlanKind.Aggregate, aggregate.Kind);
        Assert.Equal(PhysicalAggregateStrategy.Streaming, aggregate.AggregateStrategy);
        Assert.Equal(PhysicalPlanKind.IndexScan, Assert.Single(aggregate.Children).Kind);
    }

    [Fact]
    public void PhysicalPlan_KeepsSortAfterStreamingAggregateForNonPrefixGroupKeyOrder()
    {
        var sales = Table("sales",
            Column("id", "INT", primaryKey: true),
            Column("category", "INT"),
            Column("amount", "INT"));
        var schema = SchemaWith(sales);
        schema.AddIndex(Index("idx_sales_category_amount", sales, "category", "amount"));
        var bound = Bind(schema,
            "SELECT category, amount, COUNT(*) FROM sales GROUP BY category, amount ORDER BY amount LIMIT 2");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var limit = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Limit, limit.Kind);
        var sort = Assert.Single(limit.Children);
        Assert.Equal(PhysicalPlanKind.Sort, sort.Kind);
        var aggregate = Assert.Single(sort.Children);
        Assert.Equal(PhysicalPlanKind.Aggregate, aggregate.Kind);
    }

    [Fact]
    public void PhysicalPlan_UsesIndexRangeForIndexedColumnRange()
    {
        var users = Table("users",
            Column("id", "INT", primaryKey: true),
            Column("name", "TEXT"),
            Column("age", "INT"));
        var schema = SchemaWith(users);
        schema.AddIndex(Index("idx_users_age", users, "age"));
        var bound = Bind(schema, "SELECT name FROM users WHERE age >= 21 AND age < 65");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        Assert.Equal(PhysicalPlanKind.Filter, filter.Kind);
        var range = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexRangeScan, range.Kind);
        Assert.Equal(QueryPlan.PlanType.IndexRange, range.AccessPath!.Type);
        Assert.Equal("idx_users_age", range.AccessPath.IndexName);
        Assert.Equal(">=", range.AccessPath.LowerOp);
        Assert.Equal("<", range.AccessPath.UpperOp);
        Assert.Equal("age", range.AccessPath.LowerBound!.Value.ColName);
        Assert.Equal("age", range.AccessPath.UpperBound!.Value.ColName);
    }

    [Fact]
    public void PhysicalPlan_UsesCompositeIndexEqualityPrefix()
    {
        var events = Table("events",
            Column("id", "INT", primaryKey: true),
            Column("tenant_id", "INT"),
            Column("kind", "TEXT"),
            Column("created_at", "INT"));
        var schema = SchemaWith(events);
        schema.AddIndex(Index("idx_events_tenant_kind_created", events, "tenant_id", "kind", "created_at"));
        var bound = Bind(schema, "SELECT created_at FROM events WHERE tenant_id = 7 AND kind = 'login'");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexSeek, seek.Kind);
        Assert.Equal(QueryPlan.PlanType.IndexEquality, seek.AccessPath!.Type);
        Assert.Equal("idx_events_tenant_kind_created", seek.AccessPath.IndexName);
        Assert.Equal(new[] { "tenant_id", "kind" },
            seek.AccessPath.IndexPrefixTerms!.Select(t => t.ColName).ToArray());
    }

    [Fact]
    public void PhysicalPlan_UsesCompositeIndexEqualityPrefixWithRange()
    {
        var events = Table("events",
            Column("id", "INT", primaryKey: true),
            Column("tenant_id", "INT"),
            Column("kind", "TEXT"),
            Column("created_at", "INT"));
        var schema = SchemaWith(events);
        schema.AddIndex(Index("idx_events_tenant_kind_created", events, "tenant_id", "kind", "created_at"));
        var bound = Bind(schema,
            "SELECT created_at FROM events WHERE tenant_id = 7 AND kind = 'login' AND created_at >= 100 AND created_at < 200");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        var range = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexRangeScan, range.Kind);
        Assert.Equal(QueryPlan.PlanType.IndexRange, range.AccessPath!.Type);
        Assert.Equal("idx_events_tenant_kind_created", range.AccessPath.IndexName);
        Assert.Equal(new[] { "tenant_id", "kind" },
            range.AccessPath.IndexPrefixTerms!.Select(t => t.ColName).ToArray());
        Assert.Equal("created_at", range.AccessPath.LowerBound!.Value.ColName);
        Assert.Equal("created_at", range.AccessPath.UpperBound!.Value.ColName);
    }

    [Fact]
    public void PhysicalPlan_PicksLongerCompositeIndexPrefixOverFirstMatchingIndex()
    {
        var events = Table("events",
            Column("id", "INT", primaryKey: true),
            Column("tenant_id", "INT"),
            Column("kind", "TEXT"),
            Column("created_at", "INT"));
        var schema = SchemaWith(events);
        schema.AddIndex(Index("idx_events_tenant", events, "tenant_id"));
        schema.AddIndex(Index("idx_events_tenant_kind", events, "tenant_id", "kind"));
        var bound = Bind(schema, "SELECT created_at FROM events WHERE tenant_id = 7 AND kind = 'login'");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexSeek, seek.Kind);
        Assert.Equal("idx_events_tenant_kind", seek.AccessPath!.IndexName);
        Assert.Equal(new[] { "tenant_id", "kind" },
            seek.AccessPath.IndexPrefixTerms!.Select(t => t.ColName).ToArray());
    }

    [Fact]
    public void PhysicalPlan_UsesStatisticsWhenChoosingBetweenMatchingIndexes()
    {
        var events = Table("events",
            Column("id", "INT", primaryKey: true),
            Column("tenant_id", "INT"),
            Column("kind", "TEXT"),
            Column("created_at", "INT"));
        var schema = SchemaWith(events);
        var tenantIndex = Index("idx_events_tenant", events, "tenant_id");
        tenantIndex.Statistics = new IndexStatistics
        {
            RowCount = 100_000,
            DistinctPrefixCounts = new long[] { 10 },
        };
        var kindIndex = Index("idx_events_kind", events, "kind");
        kindIndex.Statistics = new IndexStatistics
        {
            RowCount = 100_000,
            DistinctPrefixCounts = new long[] { 10_000 },
        };
        schema.AddIndex(tenantIndex);
        schema.AddIndex(kindIndex);
        var bound = Bind(schema, "SELECT created_at FROM events WHERE tenant_id = 7 AND kind = 'login'");

        var physical = LogicalPhysicalPlanBuilder.Build(bound, schema);

        var filter = Assert.Single(physical.Children);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexSeek, seek.Kind);
        Assert.Equal("idx_events_kind", seek.AccessPath!.IndexName);
    }

    [Fact]
    public void BuildWithTrace_ReturnsOptimizerStepsAndPhysicalPlan()
    {
        var users = Table("users",
            Column("id", "INT", primaryKey: true),
            Column("name", "TEXT"),
            Column("age", "INT"));
        var schema = SchemaWith(users);
        schema.AddIndex(Index("idx_users_age", users, "age"));
        var bound = Bind(schema, "SELECT name FROM users WHERE age = 30");

        var result = LogicalPhysicalPlanBuilder.BuildWithTrace(bound, schema);

        Assert.Equal(PhysicalPlanKind.Project, result.PhysicalPlan.Kind);
        Assert.Equal(new[] { "predicate pushdown", "projection pruning" },
            result.Optimization.Steps.Select(s => s.RuleName).ToArray());
        var filter = Assert.Single(result.PhysicalPlan.Children);
        var seek = Assert.Single(filter.Children);
        Assert.Equal(PhysicalPlanKind.IndexSeek, seek.Kind);
        Assert.Equal("idx_users_age", seek.AccessPath!.IndexName);
    }

    [Fact]
    public void Explain_IncludesLogicalRulesAndPhysicalAccessPath()
    {
        var users = Table("users",
            Column("id", "INT", primaryKey: true),
            Column("name", "TEXT"),
            Column("age", "INT"));
        var schema = SchemaWith(users);
        schema.AddIndex(Index("idx_users_age", users, "age"));
        var bound = Bind(schema, "SELECT name FROM users WHERE age = 30");

        var rows = LogicalPhysicalPlanBuilder.Explain(bound, schema);
        var details = rows.Select(r => r.Detail).ToArray();

        Assert.Contains("LOGICAL OPTIMIZATION", details);
        Assert.Contains(details, d => d.Contains("RULE predicate pushdown", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(details, d => d.Contains("RULE projection pruning", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("LOGICAL PLAN", details);
        Assert.Contains(details, d => d.StartsWith("LOGICAL PROJECT", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(details, d => d.StartsWith("LOGICAL FILTER", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("PHYSICAL PLAN", details);
        Assert.Contains(details, d => d.Contains("SEARCH users USING INDEX idx_users_age (age=?)", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Explain_DescribesCompositeIndexPrefixAndRangeTerms()
    {
        var events = Table("events",
            Column("id", "INT", primaryKey: true),
            Column("tenant_id", "INT"),
            Column("kind", "TEXT"),
            Column("created_at", "INT"));
        var schema = SchemaWith(events);
        schema.AddIndex(Index("idx_events_tenant_kind_created", events, "tenant_id", "kind", "created_at"));
        var bound = Bind(schema,
            "SELECT created_at FROM events WHERE tenant_id = 7 AND kind = 'login' AND created_at >= 100 AND created_at < 200");

        var rows = LogicalPhysicalPlanBuilder.Explain(bound, schema);

        Assert.Contains(rows, r => r.Detail.Contains(
            "SEARCH events USING INDEX idx_events_tenant_kind_created (tenant_id=? AND kind=? AND created_at>=? AND created_at<?)",
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Explain_DescribesGroupedIndexScan()
    {
        var sales = Table("sales",
            Column("id", "INT", primaryKey: true),
            Column("category", "INT"),
            Column("amount", "INT"));
        var schema = SchemaWith(sales);
        schema.AddIndex(Index("idx_sales_category_amount", sales, "category", "amount"));
        var bound = Bind(schema,
            "SELECT category, amount, COUNT(*) FROM sales GROUP BY category, amount ORDER BY category");

        var rows = LogicalPhysicalPlanBuilder.Explain(bound, schema);

        Assert.Contains(rows, r => r.Detail.Contains(
            "SCAN sales USING INDEX idx_sales_category_amount",
            StringComparison.OrdinalIgnoreCase));
        Assert.Contains(rows, r => r.Detail.Contains(
            "STREAMING AGGREGATE",
            StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_RejectsMalformedProject()
    {
        var malformed = new LogicalPlan
        {
            Root = new LogicalPlanNode(LogicalPlanKind.Project)
                .Add(new LogicalPlanNode(LogicalPlanKind.Scan)
                {
                    Table = new BoundTable
                    {
                        Table = Table("users", Column("id", "INT")),
                        TableName = "users",
                        SchemaName = "main",
                        SourceIndex = 0,
                    }
                }),
        };

        var ex = Assert.Throws<SatsaviException>(() => LogicalPlanValidator.Validate(malformed));
        Assert.Contains("project has no projections", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static BoundSelect Bind(DatabaseSchema schema, string sql)
        => new Binder(schema).BindSelect((Select)new Parser(sql).ParseOne());

    private static DatabaseSchema SchemaWith(params TableInfo[] tables)
    {
        var schema = new DatabaseSchema();
        foreach (var table in tables)
            schema.AddTable(table);
        return schema;
    }

    private static TableInfo Table(string name, params ColumnInfo[] columns)
    {
        var table = new TableInfo { Name = name };
        for (int i = 0; i < columns.Length; i++)
        {
            columns[i].Index = i;
            table.Columns.Add(columns[i]);
        }
        SchemaObjectFactory.MarkLegacyRowidAlias(table);
        return table;
    }

    private static ColumnInfo Column(string name, string type, bool primaryKey = false)
        => new()
        {
            Name = name,
            TypeName = type,
            PrimaryKey = primaryKey,
            NotNull = primaryKey,
        };

    private static IndexInfo Index(string name, TableInfo table, params string[] columns)
    {
        var index = new IndexInfo
        {
            Name = name,
            TableName = table.Name,
        };

        foreach (var columnName in columns)
        {
            var columnIndex = table.ColumnIndex(columnName);
            index.Columns.Add(columnName);
            index.ColumnIndexes.Add(columnIndex);
            index.Descending.Add(false);
            index.ColumnExprs.Add(null);
        }

        return index;
    }
}
