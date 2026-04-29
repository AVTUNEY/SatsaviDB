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





        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "30", "60", "90", "120", "90" }, rows);
    }

    [Fact]
    public void Frame_Rows_CurrentRow_UnboundedFollowing_Sum()
    {

        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) FROM t");
        Assert.Equal(new[] { "150", "140", "120", "90", "50" }, rows);
    }

    [Fact]
    public void Frame_Rows_UnboundedPreceding_UnboundedFollowing_Sum()
    {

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

        var rows = DbHelper.Column(_conn,
            "SELECT AVG(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "15", "20", "30", "40", "45" }, rows);
    }
}

public sealed class WindowInArithmeticTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public WindowInArithmeticTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE emp (id INTEGER PRIMARY KEY, name TEXT, salary INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (1,'Alice',95000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (2,'Bob',82000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (3,'Carol',71000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (4,'Dave',68000)");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void SalaryMinusLag_ReturnsArithmeticResult()
    {



        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT salary - LAG(salary, 1) OVER (ORDER BY salary) AS diff FROM emp ORDER BY salary",
            col: 0);
        Assert.Equal(["null", "3000", "11000", "13000"], rows);
    }

    [Fact]
    public void SalaryMinusLag_OuterOrderByDescendingPreserved()
    {

        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT salary - LAG(salary, 1) OVER (ORDER BY salary) AS diff FROM emp ORDER BY salary DESC",
            col: 0);
        Assert.Equal(["13000", "11000", "3000", "null"], rows);
    }

    [Fact]
    public void NameColumnAlongsideWindowArithmetic_Correct()
    {

        var names = DbHelper.ColumnTimeout(_conn,
            "SELECT name, salary - LAG(salary, 1) OVER (ORDER BY salary) AS diff FROM emp ORDER BY salary",
            col: 0);
        Assert.Equal(["Dave", "Carol", "Bob", "Alice"], names);
    }

    [Fact]
    public void RoundPercentRankNested_ReturnsCorrectValues()
    {


        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT ROUND(PERCENT_RANK() OVER (ORDER BY salary), 2) FROM emp ORDER BY salary");
        Assert.Equal(["0", "0.33", "0.67", "1"], rows);
    }

    [Fact]
    public void OuterOrderBy_WindowQuerySortsCorrectly()
    {

        var ids = DbHelper.ColumnTimeout(_conn,
            "SELECT id, ROW_NUMBER() OVER (ORDER BY salary DESC) AS rn FROM emp ORDER BY id");
        Assert.Equal(["1", "2", "3", "4"], ids);
        var rns = DbHelper.ColumnTimeout(_conn,
            "SELECT id, ROW_NUMBER() OVER (ORDER BY salary DESC) AS rn FROM emp ORDER BY id",
            col: 1);

        Assert.Equal(["1", "2", "3", "4"], rns);
    }

    [Fact]
    public void OuterOrderBy_AscendingByRank()
    {

        var names = DbHelper.ColumnTimeout(_conn,
            "SELECT name, RANK() OVER (ORDER BY salary DESC) AS rn FROM emp ORDER BY rn",
            col: 0);
        Assert.Equal(["Alice", "Bob", "Carol", "Dave"], names);
    }
}

public sealed class ChainedCteTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public ChainedCteTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE emp (id INTEGER PRIMARY KEY, name TEXT, dept_id INTEGER, salary INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE dept (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO dept VALUES (1,'Engineering'),(2,'Marketing'),(3,'Sales')");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (1,'Alice',1,95000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (2,'Bob',1,82000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (3,'Carol',2,71000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (4,'Dave',2,68000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (5,'Eve',3,91000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (6,'Frank',3,75000)");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void TwoCtes_SecondReferencesFirst_CorrectRowCount()
    {




        const string sql = @"
            WITH dept_avg AS (
                SELECT dept_id, AVG(salary) AS avg_sal FROM emp GROUP BY dept_id
            ),
            above_avg AS (
                SELECT e.name, e.salary
                FROM emp AS e
                JOIN dept_avg AS da ON e.dept_id = da.dept_id
                WHERE e.salary > da.avg_sal
            )
            SELECT name FROM above_avg ORDER BY salary DESC";
        var names = DbHelper.ColumnTimeout(_conn, sql);
        Assert.Equal(["Alice", "Eve", "Carol"], names);
    }

    [Fact]
    public void TwoCtes_SecondReferencesFirst_SalaryValues()
    {
        const string sql = @"
            WITH dept_avg AS (
                SELECT dept_id, AVG(salary) AS avg_sal FROM emp GROUP BY dept_id
            ),
            above_avg AS (
                SELECT e.name, e.salary
                FROM emp AS e
                JOIN dept_avg AS da ON e.dept_id = da.dept_id
                WHERE e.salary > da.avg_sal
            )
            SELECT salary FROM above_avg ORDER BY salary DESC";
        var salaries = DbHelper.ColumnTimeout(_conn, sql);
        Assert.Equal(["95000", "91000", "71000"], salaries);
    }

    [Fact]
    public void ThreeCtes_ChainedCorrectly()
    {

        const string sql = @"
            WITH base AS (
                SELECT id, salary FROM emp WHERE salary > 70000
            ),
            high AS (
                SELECT id, salary FROM base WHERE salary > 85000
            ),
            top AS (
                SELECT id FROM high WHERE salary > 90000
            )
            SELECT id FROM top ORDER BY id";
        var ids = DbHelper.ColumnTimeout(_conn, sql);
        Assert.Equal(["1", "5"], ids);
    }

    [Fact]
    public void Cte_WithWindowFunc_InChain()
    {

        const string sql = @"
            WITH ranked AS (
                SELECT name, salary,
                    ROW_NUMBER() OVER (ORDER BY salary DESC) AS rn
                FROM emp
            )
            SELECT name FROM ranked WHERE rn <= 2 ORDER BY salary DESC";
        var names = DbHelper.ColumnTimeout(_conn, sql);
        Assert.Equal(["Alice", "Eve"], names);
    }

    [Fact]
    public void Cte_WithWindowAndJoin_PartitionBy()
    {

        const string sql = @"
            WITH ranked AS (
                SELECT e.name, d.name AS dept, e.salary,
                    ROW_NUMBER() OVER (PARTITION BY e.dept_id ORDER BY e.salary DESC) AS rn
                FROM emp AS e
                JOIN dept AS d ON e.dept_id = d.id
            )
            SELECT name, dept FROM ranked WHERE rn = 1 ORDER BY salary DESC";
        var names = DbHelper.ColumnTimeout(_conn, sql, col: 0);
        Assert.Equal(["Alice", "Eve", "Carol"], names);
    }
}

public sealed class RangeFrameTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public RangeFrameTests()
    {
        _conn = DbHelper.OpenMemory();
        DbHelper.Exec(_conn, "CREATE TABLE scores (id INT, grp INT, val INT)");
        DbHelper.Exec(_conn,
            "INSERT INTO scores VALUES " +
            "(1,1,10),(2,1,10),(3,1,20),(4,1,30)," +
            "(5,2,5),(6,2,5),(7,2,15)");
    }

    public void Dispose() => _conn.Dispose();

    [Fact]
    public void Range_CurrentRow_IncludesPeers_Sum()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (ORDER BY val RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM scores ORDER BY id");
        Assert.Equal(["30", "30", "65", "95", "10", "10", "45"], rows);
    }

    [Fact]
    public void Range_Preceding_ValueOffset_Sum()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (ORDER BY val RANGE BETWEEN 10 PRECEDING AND CURRENT ROW) FROM scores ORDER BY id");
        Assert.Equal(["30", "30", "55", "50", "10", "10", "45"], rows);
    }

    [Fact]
    public void Range_Following_ValueOffset_Sum()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (ORDER BY val RANGE BETWEEN CURRENT ROW AND 10 FOLLOWING) FROM scores ORDER BY id");
        Assert.Equal(["55", "55", "50", "30", "45", "45", "35"], rows);
    }

    [Fact]
    public void Range_UnboundedFollowing_Partitioned_Sum()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (PARTITION BY grp ORDER BY val RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) FROM scores ORDER BY id");
        Assert.Equal(["70", "70", "50", "30", "25", "25", "15"], rows);
    }

    [Fact]
    public void Range_Partitioned_UnboundedPreceding_UnboundedFollowing()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (PARTITION BY grp ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM scores ORDER BY id");
        Assert.Equal(["70", "70", "70", "70", "25", "25", "25"], rows);
    }
}

