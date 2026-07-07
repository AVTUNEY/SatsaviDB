using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class BinderTests
{
    [Fact]
    public void BindSelect_BindsSimpleTableAliasAndWhere()
    {
        var schema = SchemaWith(
            Table("users", Column("id", "INT", primaryKey: true), Column("name", "TEXT"), Column("age", "INT")));
        var select = ParseSelect("SELECT u.name, u.age FROM users u WHERE u.age > 20");

        var bound = new Binder(schema).BindSelect(select);

        Assert.Single(bound.From);
        Assert.Equal("users", bound.From[0].TableName);
        Assert.Equal("u", bound.From[0].Alias);
        Assert.Equal(2, bound.Projections.Count);
        Assert.Equal("name", bound.Projections[0].Expression.Column!.ColumnName);
        Assert.Equal("age", bound.Projections[1].Expression.Column!.ColumnName);
        Assert.Equal(BoundExpressionKind.Binary, bound.Where!.Kind);
        Assert.Equal(">", bound.Where.Name);
        Assert.Equal("age", bound.Where.Args[0].Column!.ColumnName);
        Assert.Equal(20L, bound.Where.Args[1].LiteralValue);
    }

    [Fact]
    public void BindSelect_BindsUnqualifiedColumnWhenUnique()
    {
        var schema = SchemaWith(Table("users", Column("id", "INT"), Column("name", "TEXT")));
        var select = ParseSelect("SELECT name FROM users");

        var bound = new Binder(schema).BindSelect(select);

        Assert.Equal("name", bound.Projections[0].Expression.Column!.ColumnName);
    }

    [Fact]
    public void BindSelect_RejectsUnknownTable()
    {
        var schema = new DatabaseSchema();
        var select = ParseSelect("SELECT id FROM missing");

        var ex = Assert.Throws<SatsaviException>(() => new Binder(schema).BindSelect(select));
        Assert.Contains("unknown table", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BindSelect_RejectsUnknownColumn()
    {
        var schema = SchemaWith(Table("users", Column("id", "INT")));
        var select = ParseSelect("SELECT missing FROM users");

        var ex = Assert.Throws<SatsaviException>(() => new Binder(schema).BindSelect(select));
        Assert.Contains("unknown column", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BindSelect_RejectsAmbiguousUnqualifiedColumn()
    {
        var schema = SchemaWith(
            Table("users", Column("id", "INT"), Column("name", "TEXT")),
            Table("orders", Column("id", "INT"), Column("user_id", "INT")));
        var select = ParseSelect("SELECT id FROM users u JOIN orders o ON o.user_id = u.id");

        var ex = Assert.Throws<SatsaviException>(() => new Binder(schema).BindSelect(select));
        Assert.Contains("ambiguous column", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BindSelect_ExpandsStar()
    {
        var schema = SchemaWith(Table("users", Column("id", "INT"), Column("name", "TEXT"), Column("age", "INT")));
        var select = ParseSelect("SELECT * FROM users");

        var bound = new Binder(schema).BindSelect(select);

        Assert.Equal(new[] { "id", "name", "age" }, bound.Projections.Select(p => p.OutputName).ToArray());
    }

    [Fact]
    public void BindSelect_ExpandsTableStar()
    {
        var schema = SchemaWith(
            Table("users", Column("id", "INT"), Column("name", "TEXT")),
            Table("orders", Column("id", "INT"), Column("user_id", "INT")));
        var select = ParseSelect("SELECT u.* FROM users u JOIN orders o ON o.user_id = u.id");

        var bound = new Binder(schema).BindSelect(select);

        Assert.Equal(new[] { "id", "name" }, bound.Projections.Select(p => p.OutputName).ToArray());
    }

    private static Select ParseSelect(string sql) => (Select)new Parser(sql).ParseOne();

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
    {
        return new ColumnInfo
        {
            Name = name,
            TypeName = type,
            PrimaryKey = primaryKey,
            NotNull = primaryKey,
        };
    }
}
