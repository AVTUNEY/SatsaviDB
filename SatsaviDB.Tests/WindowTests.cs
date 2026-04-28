using Xunit;

namespace SatsaviDB.Tests;

public class WindowFunctionTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public WindowFunctionTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE wf (id INTEGER PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO wf VALUES (1, 'a')");
        DbHelper.Exec(_conn, "INSERT INTO wf VALUES (2, 'b')");
        DbHelper.Exec(_conn, "INSERT INTO wf VALUES (3, 'c')");

        DbHelper.Exec(_conn, "CREATE TABLE rank_t (id INTEGER PRIMARY KEY, score INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO rank_t VALUES (1, 90)");
        DbHelper.Exec(_conn, "INSERT INTO rank_t VALUES (2, 80)");
        DbHelper.Exec(_conn, "INSERT INTO rank_t VALUES (3, 80)");
        DbHelper.Exec(_conn, "INSERT INTO rank_t VALUES (4, 70)");

        DbHelper.Exec(_conn, "CREATE TABLE lag_t (id INTEGER PRIMARY KEY, val INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO lag_t VALUES (1, 10)");
        DbHelper.Exec(_conn, "INSERT INTO lag_t VALUES (2, 20)");
        DbHelper.Exec(_conn, "INSERT INTO lag_t VALUES (3, 30)");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void RowNumber()
        => Assert.Equal(["1", "2", "3"],
            DbHelper.ColumnTimeout(_conn, "SELECT ROW_NUMBER() OVER (ORDER BY id) FROM wf"));

    [Fact]
    public void RowNumberDataCol()
        => Assert.Equal(["a", "b", "c"],
            DbHelper.ColumnTimeout(_conn, "SELECT val, ROW_NUMBER() OVER (ORDER BY id) FROM wf", col: 0));

    [Fact]
    public void RowNumberNumberCol()
        => Assert.Equal(["1", "2", "3"],
            DbHelper.ColumnTimeout(_conn, "SELECT val, ROW_NUMBER() OVER (ORDER BY id) FROM wf", col: 1));

    [Fact]
    public void Rank()
        => Assert.Equal(["1", "2", "2", "4"],
            DbHelper.ColumnTimeout(_conn, "SELECT RANK() OVER (ORDER BY score DESC) FROM rank_t"));

    [Fact]
    public void DenseRank()
        => Assert.Equal(["1", "2", "2", "3"],
            DbHelper.ColumnTimeout(_conn, "SELECT DENSE_RANK() OVER (ORDER BY score DESC) FROM rank_t"));

    [Fact]
    public void Lag()
        => Assert.Equal(["null", "10", "20"],
            DbHelper.ColumnTimeout(_conn, "SELECT LAG(val, 1) OVER (ORDER BY id) FROM lag_t"));

    [Fact]
    public void Lead()
        => Assert.Equal(["20", "30", "null"],
            DbHelper.ColumnTimeout(_conn, "SELECT LEAD(val, 1) OVER (ORDER BY id) FROM lag_t"));
}

public sealed class NamedWindowTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    public NamedWindowTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE t(x INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1),(2),(3),(4),(5)");
    }
    public void Dispose() => _conn.Dispose();

    [Fact]
    public void NamedWindow_RowNumber()
    {
        var rows = DbHelper.Column(_conn, "SELECT ROW_NUMBER() OVER w FROM t WINDOW w AS (ORDER BY x)");
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, rows);
    }

    [Fact]
    public void NamedWindow_Rank()
    {
        var rows = DbHelper.Column(_conn, "SELECT RANK() OVER w FROM t WINDOW w AS (ORDER BY x)");
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, rows);
    }

    [Fact]
    public void NamedWindow_ReferencedByTwoColumns()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT ROW_NUMBER() OVER w, RANK() OVER w FROM t WINDOW w AS (ORDER BY x) ORDER BY 1";
        using var rdr = cmd.ExecuteReader();
        var rn = new List<string>(); var rk = new List<string>();
        while (rdr.Read()) { rn.Add(rdr.GetValue(0).ToString()!); rk.Add(rdr.GetValue(1).ToString()!); }
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, rn);
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, rk);
    }
}

public sealed class WindowFrameTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    public WindowFrameTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,10),(2,20),(3,30),(4,40),(5,50)");
    }
    public void Dispose() => _conn.Dispose();

    [Fact]
    public void Frame_Rows_1Preceding_1Following_Sum()
    {
        // Row 1: frame [0,1] → 10+20=30
        // Row 2: frame [0,2] → 10+20+30=60
        // Row 3: frame [1,3] → 20+30+40=90
        // Row 4: frame [2,4] → 30+40+50=120
        // Row 5: frame [3,4] → 40+50=90
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "30", "60", "90", "120", "90" }, rows);
    }

    [Fact]
    public void Frame_Rows_CurrentRow_UnboundedFollowing_Sum()
    {
        // Running suffix sum
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) FROM t");
        Assert.Equal(new[] { "150", "140", "120", "90", "50" }, rows);
    }

    [Fact]
    public void Frame_Rows_UnboundedPreceding_UnboundedFollowing_Sum()
    {
        // Grand total on every row
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM t");
        Assert.Equal(new[] { "150", "150", "150", "150", "150" }, rows);
    }

    [Fact]
    public void Frame_Rows_1Preceding_1Following_Count()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT COUNT(*) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "2", "3", "3", "3", "2" }, rows);
    }

    [Fact]
    public void Frame_Rows_1Preceding_CurrentRow_Min()
    {
        // min of (prev, current)
        var rows = DbHelper.Column(_conn,
            "SELECT MIN(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM t");
        Assert.Equal(new[] { "10", "10", "20", "30", "40" }, rows);
    }

    [Fact]
    public void Frame_Rows_1Preceding_CurrentRow_Max()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT MAX(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM t");
        Assert.Equal(new[] { "10", "20", "30", "40", "50" }, rows);
    }

    [Fact]
    public void Frame_Rows_1Preceding_1Following_Avg()
    {
        // AVG: 30/2=15, 60/3=20, 90/3=30, 120/3=40, 90/2=45
        var rows = DbHelper.Column(_conn,
            "SELECT AVG(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "15", "20", "30", "40", "45" }, rows);
    }
}
