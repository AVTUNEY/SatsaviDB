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
}
