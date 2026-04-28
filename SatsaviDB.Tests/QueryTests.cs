using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class ParserGapTests
{
    private static Statement Parse(string sql)
        => new SatsaviDB.Compiler.Parser(sql).ParseAll()[0];

    [Fact]
    public void CurrentDate_ParsesAsFunction()
    {
        var sel = Assert.IsType<Select>(Parse("SELECT CURRENT_DATE"));
        var expr = sel.Columns[0].Expression!;
        Assert.Equal(ExprKind.Function, expr.Kind);
        Assert.Equal("current_date", expr.Name, ignoreCase: true);
    }

    [Fact]
    public void CurrentTimestamp_ParsesAsFunction()
    {
        var sel = Assert.IsType<Select>(Parse("SELECT CURRENT_TIMESTAMP"));
        var expr = sel.Columns[0].Expression!;
        Assert.Equal(ExprKind.Function, expr.Kind);
        Assert.Equal("current_timestamp", expr.Name, ignoreCase: true);
    }

    [Fact]
    public void RollbackToSavepoint_Parses()
    {
        var rb = Assert.IsType<RollbackStmt>(Parse("ROLLBACK TO SAVEPOINT sp1"));
        Assert.Equal("sp1", rb.Savepoint);
    }

    [Fact]
    public void CreateTable_Strict_Parses()
    {
        var ct = Assert.IsType<CreateTableStmt>(Parse("CREATE TABLE t1 (id INTEGER PRIMARY KEY) STRICT"));
        Assert.True(ct.Strict);
        Assert.Equal("t1", ct.Table);
    }

    [Fact]
    public void CreateTable_WithoutRowid_Parses()
    {
        var ct = Assert.IsType<CreateTableStmt>(Parse("CREATE TABLE t2 (id INTEGER PRIMARY KEY) WITHOUT ROWID"));
        Assert.True(ct.WithoutRowId);
    }

    [Fact]
    public void Attach_Parses()
    {
        var at = Assert.IsType<AttachStmt>(Parse("ATTACH DATABASE 'other.db' AS other"));
        Assert.Equal("other", at.SchemaName);
    }

    [Fact]
    public void Detach_Parses()
    {
        var dt = Assert.IsType<DetachStmt>(Parse("DETACH DATABASE other"));
        Assert.Equal("other", dt.SchemaName);
    }

    [Fact]
    public void Analyze_Parses()
    {
        var a = Assert.IsType<AnalyzeStmt>(Parse("ANALYZE mytable"));
        Assert.Equal("mytable", a.Target);
    }

    [Fact]
    public void MultiWordTypeName_Parses()
    {
        var ct = Assert.IsType<CreateTableStmt>(Parse("CREATE TABLE t3 (val DOUBLE PRECISION)"));
        Assert.Equal("DOUBLE PRECISION", ct.Columns[0].TypeName, ignoreCase: true);
    }

    [Fact]
    public void KeywordsAsColumnNames_Parse()
    {
        var sel = Assert.IsType<Select>(Parse("SELECT filter, over, strict FROM t"));
        Assert.Equal(3, sel.Columns.Count);
    }
}

public sealed class AdvancedQueryTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public AdvancedQueryTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE emp (id INTEGER, dept TEXT, salary INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (1,'Eng',100)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (2,'Eng',200)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (3,'HR',150)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (4,'HR',150)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (5,'Mkt',90)");

        DbHelper.Exec(_conn, "CREATE TABLE jdoc (id INTEGER, data TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO jdoc VALUES (1, '{\"name\":\"Alice\",\"age\":30}')");
        DbHelper.Exec(_conn, "INSERT INTO jdoc VALUES (2, '{\"name\":\"Bob\",\"age\":25}')");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void Distinct_RemovesDuplicates()
    {
        var rows = DbHelper.Column(_conn, "SELECT DISTINCT dept FROM emp ORDER BY dept");
        Assert.Equal(new[] { "Eng", "HR", "Mkt" }, rows);
    }

    [Fact]
    public void GroupBy_CountsPerGroup()
    {
        var rows = DbHelper.Column(_conn, "SELECT dept, COUNT(*) FROM emp GROUP BY dept ORDER BY dept", 1);
        // Eng=2, HR=2, Mkt=1
        Assert.Equal(new[] { "2", "2", "1" }, rows);
    }

    [Fact]
    public void GroupBy_Having_FiltersGroups()
    {
        var rows = DbHelper.Column(_conn, "SELECT dept FROM emp GROUP BY dept HAVING COUNT(*) > 1 ORDER BY dept");
        Assert.Equal(new[] { "Eng", "HR" }, rows);
    }

    [Fact]
    public void GroupBy_NoAggregates_Works()
    {
        var rows = DbHelper.Column(_conn, "SELECT DISTINCT dept FROM emp GROUP BY dept ORDER BY dept");
        Assert.Equal(new[] { "Eng", "HR", "Mkt" }, rows);
    }

    [Fact]
    public void GroupBy_Sum_Works()
    {
        var result = DbHelper.Scalar(_conn, "SELECT SUM(salary) FROM emp GROUP BY dept HAVING dept = 'Eng'");
        Assert.Equal("300", result);
    }

    [Fact]
    public void JsonArrow_ExtractsValue()
    {
        var result = DbHelper.Scalar(_conn, "SELECT data -> '$.name' FROM jdoc WHERE id = 1");
        Assert.Equal("Alice", result);
    }

    [Fact]
    public void JsonArrowArrow_ExtractsValue()
    {
        var result = DbHelper.Scalar(_conn, "SELECT data ->> '$.age' FROM jdoc WHERE id = 2");
        Assert.Equal("25", result);
    }

    [Fact]
    public void Match_ReturnsRows()
    {
        // MATCH stub always returns true; all rows visible
        var rows = DbHelper.Column(_conn, "SELECT id FROM jdoc WHERE data MATCH 'Alice'");
        Assert.Equal(2, rows.Count);
    }

    [Fact]
    public void GetSchemaTable_ReturnsColumns()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id, dept FROM emp LIMIT 1";
        using var rdr = cmd.ExecuteReader();
        var schema = rdr.GetSchemaTable();
        Assert.NotNull(schema);
        Assert.Equal(2, schema.Rows.Count);
        Assert.Equal("id", schema.Rows[0]["ColumnName"]);
        Assert.Equal("dept", schema.Rows[1]["ColumnName"]);
    }
}

public sealed class ValuesTableTests
{
    [Fact]
    public void ValuesAsTableSource_Basic()
    {
        using var conn = DbHelper.OpenMemory();
        var v = DbHelper.Scalar(conn, "SELECT a+b FROM (VALUES (1,2),(3,4)) AS t(a,b) WHERE a=1");
        Assert.Equal("3", v);
    }

    [Fact]
    public void ValuesAsTableSource_MultiRow()
    {
        using var conn = DbHelper.OpenMemory();
        var rows = DbHelper.Column(conn, "SELECT a FROM (VALUES (10),(20),(30)) AS t(a) ORDER BY a");
        Assert.Equal(new[] { "10", "20", "30" }, rows);
    }

    [Fact]
    public void ValuesAsTableSource_JoinedWithTable()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE items(id INT, name TEXT)");
        DbHelper.Exec(conn, "INSERT INTO items VALUES(1,'a'),(2,'b')");
        var rows = DbHelper.Column(conn, "SELECT items.name FROM items JOIN (VALUES(1),(2)) AS v(id) ON items.id=v.id ORDER BY items.name");
        Assert.Equal(new[] { "a", "b" }, rows);
    }
}

public sealed class UpdateDeleteLimitTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    public UpdateDeleteLimitTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,1),(2,2),(3,3),(4,4),(5,5)");
    }
    public void Dispose() => _conn.Dispose();

    [Fact]
    public void UpdateWithLimit()
    {
        DbHelper.Exec(_conn, "UPDATE t SET v=v*10 WHERE 1 ORDER BY id LIMIT 2");
        var rows = DbHelper.Column(_conn, "SELECT v FROM t ORDER BY id");
        Assert.Equal(new[] { "10", "20", "3", "4", "5" }, rows);
    }

    [Fact]
    public void DeleteWithLimit()
    {
        DbHelper.Exec(_conn, "DELETE FROM t ORDER BY id DESC LIMIT 2");
        var rows = DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id");
        Assert.Equal(new[] { "1", "2", "3" }, rows);
    }

    [Fact]
    public void DeleteWithOrderByAndLimit()
    {
        DbHelper.Exec(_conn, "DELETE FROM t WHERE v > 1 ORDER BY v ASC LIMIT 2");
        var rows = DbHelper.Column(_conn, "SELECT id FROM t ORDER BY id");
        Assert.Equal(new[] { "1", "4", "5" }, rows);
    }
}

public sealed class UpdateFromTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    public UpdateFromTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE orders(id INT, pid INT, total INT)");
        DbHelper.Exec(_conn, "INSERT INTO orders VALUES(1,1,0),(2,2,0)");
        DbHelper.Exec(_conn, "CREATE TABLE prices(id INT, price INT)");
        DbHelper.Exec(_conn, "INSERT INTO prices VALUES(1,100),(2,200)");
    }
    public void Dispose() => _conn.Dispose();

    [Fact]
    public void UpdateFrom_SetsValuesFromJoin()
    {
        DbHelper.Exec(_conn, "UPDATE orders SET total=prices.price FROM prices WHERE orders.pid=prices.id");
        Assert.Equal("100", DbHelper.Scalar(_conn, "SELECT total FROM orders WHERE id=1"));
        Assert.Equal("200", DbHelper.Scalar(_conn, "SELECT total FROM orders WHERE id=2"));
    }
}
