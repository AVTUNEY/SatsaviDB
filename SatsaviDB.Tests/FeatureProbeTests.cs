using Xunit;

namespace SatsaviDB.Tests;

public class FeatureProbeTests
{
    [Fact]
    public void GeneratedVirtualColumn_ComputedOnRead()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "CREATE TABLE t(a INT, b INT GENERATED ALWAYS AS (a*3) VIRTUAL)");
        DbHelper.Exec(c, "INSERT INTO t(a) VALUES (5)");
        Assert.Equal("15", DbHelper.Scalar(c, "SELECT b FROM t"));
    }

    [Fact]
    public void RightJoin_ReturnsAllFromRightTable()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "CREATE TABLE a(id INT, v TEXT)");
        DbHelper.Exec(c, "CREATE TABLE b(id INT, v TEXT)");
        DbHelper.Exec(c, "INSERT INTO a VALUES(1,'a1')");
        DbHelper.Exec(c, "INSERT INTO b VALUES(1,'b1'),(2,'b2')");
        Assert.Equal("2", DbHelper.Scalar(c, "SELECT count(*) FROM a RIGHT JOIN b ON a.id=b.id"));
    }

    [Fact]
    public void FullOuterJoin_CountsAllRows()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "CREATE TABLE a(id INT)");
        DbHelper.Exec(c, "CREATE TABLE b(id INT)");
        DbHelper.Exec(c, "INSERT INTO a VALUES(1),(2)");
        DbHelper.Exec(c, "INSERT INTO b VALUES(2),(3)");
        Assert.Equal("3", DbHelper.Scalar(c, "SELECT count(*) FROM a FULL OUTER JOIN b ON a.id=b.id"));
    }

    [Fact]
    public void ValuesAsTableSource_Works()
    {
        using var c = DbHelper.OpenMemory();
        Assert.Equal("42", DbHelper.Scalar(c, "SELECT x FROM (VALUES (42)) AS t(x)"));
    }

    [Fact]
    public void AttachDatabase_CrossSchemaQuery()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "ATTACH DATABASE ':memory:' AS aux");
        DbHelper.Exec(c, "CREATE TABLE aux.data(x INT)");
        DbHelper.Exec(c, "INSERT INTO aux.data VALUES(99)");
        Assert.Equal("99", DbHelper.Scalar(c, "SELECT x FROM aux.data"));
    }

    [Fact]
    public void PragmaIntegrityCheck_ReturnsOk()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "CREATE TABLE t(id INT)");
        Assert.Equal("ok", DbHelper.Scalar(c, "PRAGMA integrity_check"));
    }

    [Fact]
    public void RTree_RangeQuery_FiltersByCoordinate()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "CREATE VIRTUAL TABLE pts USING rtree(id, minX, maxX, minY, maxY)");
        DbHelper.Exec(c, "INSERT INTO pts VALUES(1, 0, 1, 0, 1)");
        DbHelper.Exec(c, "INSERT INTO pts VALUES(2, 5, 6, 5, 6)");
        var ids = DbHelper.Column(c, "SELECT id FROM pts WHERE maxX <= 2");
        Assert.Single(ids);
        Assert.Equal("1", ids[0]);
    }

    [Fact]
    public void UpdateReturning_Expression()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "CREATE TABLE t(id INT, v INT)");
        DbHelper.Exec(c, "INSERT INTO t VALUES(1,10)");
        Assert.Equal("30", DbHelper.Scalar(c, "UPDATE t SET v=v+5 WHERE id=1 RETURNING v*2"));
    }

    [Fact]
    public void NamedWindow_Definition()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "CREATE TABLE t(v INT)");
        DbHelper.Exec(c, "INSERT INTO t VALUES(1),(2),(3)");
        var rn = DbHelper.Column(c, "SELECT row_number() OVER w FROM t WINDOW w AS (ORDER BY v)");
        Assert.Equal(["1", "2", "3"], rn);
    }

    [Fact]
    public void InsertSelectWithCte_Works()
    {
        using var c = DbHelper.OpenMemory();
        DbHelper.Exec(c, "CREATE TABLE t(x INT)");
        DbHelper.Exec(c, "WITH v(n) AS (SELECT 42) INSERT INTO t SELECT n FROM v");
        Assert.Equal("42", DbHelper.Scalar(c, "SELECT x FROM t"));
    }
}

