using Xunit;

namespace SatsaviDB.Tests;

public class FeatureProbeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public FeatureProbeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void GeneratedVirtualColumn_ComputedOnRead()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(a INT, b INT GENERATED ALWAYS AS (a*3) VIRTUAL)");
        DbHelper.Exec(_conn, "INSERT INTO t(a) VALUES (5)");
        Assert.Equal("15", DbHelper.Scalar(_conn, "SELECT b FROM t"));
    }

    [Fact]
    public void RightJoin_ReturnsAllFromRightTable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE a(id INT, v TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE b(id INT, v TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO a VALUES(1,'a1')");
        DbHelper.Exec(_conn, "INSERT INTO b VALUES(1,'b1'),(2,'b2')");
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT count(*) FROM a RIGHT JOIN b ON a.id=b.id"));
    }

    [Fact]
    public void FullOuterJoin_CountsAllRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE a(id INT)");
        DbHelper.Exec(_conn, "CREATE TABLE b(id INT)");
        DbHelper.Exec(_conn, "INSERT INTO a VALUES(1),(2)");
        DbHelper.Exec(_conn, "INSERT INTO b VALUES(2),(3)");
        Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT count(*) FROM a FULL OUTER JOIN b ON a.id=b.id"));
    }

    [Fact]
    public void ValuesAsTableSource_Works()
    {
        Assert.Equal("42", DbHelper.Scalar(_conn, "SELECT x FROM (VALUES (42)) AS t(x)"));
    }

    [Fact]
    public void AttachDatabase_CrossSchemaQuery()
    {
        var attachedPath = Path.Combine(_tempDir, "aux.satsavi").Replace("'", "''");
        DbHelper.Exec(_conn, $"ATTACH DATABASE '{attachedPath}' AS aux");
        DbHelper.Exec(_conn, "CREATE TABLE aux.data(x INT)");
        DbHelper.Exec(_conn, "INSERT INTO aux.data VALUES(99)");
        Assert.Equal("99", DbHelper.Scalar(_conn, "SELECT x FROM aux.data"));
    }

    [Fact]
    public void PragmaIntegrityCheck_ReturnsOk()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT)");
        Assert.Equal("ok", DbHelper.Scalar(_conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void RTree_RangeQuery_FiltersByCoordinate()
    {
        DbHelper.Exec(_conn, "CREATE VIRTUAL TABLE pts USING rtree(id, minX, maxX, minY, maxY)");
        DbHelper.Exec(_conn, "INSERT INTO pts VALUES(1, 0, 1, 0, 1)");
        DbHelper.Exec(_conn, "INSERT INTO pts VALUES(2, 5, 6, 5, 6)");
        var ids = DbHelper.Column(_conn, "SELECT id FROM pts WHERE maxX <= 2");
        Assert.Single(ids);
        Assert.Equal("1", ids[0]);
    }

    [Fact]
    public void UpdateReturning_Expression()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,10)");
        Assert.Equal("30", DbHelper.Scalar(_conn, "UPDATE t SET v=v+5 WHERE id=1 RETURNING v*2"));
    }

    [Fact]
    public void NamedWindow_Definition()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(v INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1),(2),(3)");
        var rn = DbHelper.Column(_conn, "SELECT row_number() OVER w FROM t WINDOW w AS (ORDER BY v)");
        Assert.Equal(["1", "2", "3"], rn);
    }

    [Fact]
    public void InsertSelectWithCte_Works()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(x INT)");
        DbHelper.Exec(_conn, "WITH v(n) AS (SELECT 42) INSERT INTO t SELECT n FROM v");
        Assert.Equal("42", DbHelper.Scalar(_conn, "SELECT x FROM t"));
    }
}
