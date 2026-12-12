using Xunit;

namespace SatsaviDB.Tests;

public class WindowFunctionTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public WindowFunctionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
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

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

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
    public void RankPartitionByLimit()
    {
        DbHelper.Exec(_conn, "CREATE TABLE part_t (id INTEGER PRIMARY KEY, cat TEXT, score INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO part_t VALUES (1,'A',100),(2,'A',90),(3,'A',80),(4,'B',70),(5,'B',60)");
        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT RANK() OVER (PARTITION BY cat ORDER BY score DESC) FROM part_t LIMIT 3");
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public void RowNumberNoPartitionLimit()
    {
        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT ROW_NUMBER() OVER (ORDER BY id) FROM wf LIMIT 2");
        Assert.Equal(new[] { "1", "2" }, rows);
    }

    [Fact]
    public void RowNumberOverIndexedOrderStreamsWithoutSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE wf_idx (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_wf_idx_amount ON wf_idx(amount)");
        DbHelper.Exec(_conn, "INSERT INTO wf_idx VALUES (1, 30), (2, 10), (3, 20)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, ROW_NUMBER() OVER (ORDER BY amount) FROM wf_idx LIMIT 2");
        Assert.Equal(2, rows.Count);
        Assert.Equal(["2", "1"], rows[0]);
        Assert.Equal(["3", "2"], rows[1]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT id, ROW_NUMBER() OVER (ORDER BY amount) FROM wf_idx LIMIT 2",
            col: 1);
        Assert.Contains("OpenIndex", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
        Assert.DoesNotContain("SorterInsert", opcodes);
    }

    [Fact]
    public void RowNumberPartitionedOverIndexedOrderStreamsWithoutSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE wf_part_idx (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_wf_part_idx_category_amount ON wf_part_idx(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO wf_part_idx VALUES (1, 1, 20), (2, 1, 10), (3, 2, 5), (4, 1, 30), (5, 2, 1)");

        var rows = DbHelper.Query(_conn,
            "SELECT category, amount, ROW_NUMBER() OVER (PARTITION BY category ORDER BY amount) FROM wf_part_idx LIMIT 4");
        Assert.Equal(4, rows.Count);
        Assert.Equal(["1", "10", "1"], rows[0]);
        Assert.Equal(["1", "20", "2"], rows[1]);
        Assert.Equal(["1", "30", "3"], rows[2]);
        Assert.Equal(["2", "1", "1"], rows[3]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT category, amount, ROW_NUMBER() OVER (PARTITION BY category ORDER BY amount) FROM wf_part_idx LIMIT 4",
            col: 1);
        Assert.Contains("OpenIndex", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
        Assert.DoesNotContain("SorterInsert", opcodes);
    }

    [Fact]
    public void RankDenseRankOverIndexedOrderStreamsWithoutSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE rank_idx (id INTEGER PRIMARY KEY, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_rank_idx_amount ON rank_idx(amount)");
        DbHelper.Exec(_conn, "INSERT INTO rank_idx VALUES (1, 30), (2, 10), (3, 20), (4, 20)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, RANK() OVER (ORDER BY amount DESC), DENSE_RANK() OVER (ORDER BY amount DESC) FROM rank_idx");
        Assert.Equal(4, rows.Count);
        Assert.Equal(["1", "1", "1"], rows[0]);
        Assert.Equal(["4", "2", "2"], rows[1]);
        Assert.Equal(["3", "2", "2"], rows[2]);
        Assert.Equal(["2", "4", "3"], rows[3]);

        var opcodes = DbHelper.Column(_conn,
            "EXPLAIN SELECT id, RANK() OVER (ORDER BY amount DESC), DENSE_RANK() OVER (ORDER BY amount DESC) FROM rank_idx",
            col: 1);
        Assert.Contains("OpenIndex", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
        Assert.DoesNotContain("SorterInsert", opcodes);
    }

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
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public NamedWindowTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t(x INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1),(2),(3),(4),(5)");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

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
        while (rdr.Read()) { rn.Add(rdr.GetValue(0)!.ToString()!); rk.Add(rdr.GetValue(1)!.ToString()!); }
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, rn);
        Assert.Equal(new[] { "1", "2", "3", "4", "5" }, rk);
    }
}

public sealed class WindowFrameTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public WindowFrameTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT, v INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES(1,10),(2,20),(3,30),(4,40),(5,50)");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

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
    public void Frame_Rows_UnboundedPreceding_CurrentRow_PrimaryKeyOrder_Streams()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pk_sales(id INTEGER PRIMARY KEY, amount INT)");
        DbHelper.Exec(_conn, "INSERT INTO pk_sales VALUES(3,30),(1,10),(2,20)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, amount, SUM(amount) OVER (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) " +
            "FROM pk_sales LIMIT 3");

        Assert.Equal(new[] { "1", "10", "10" }, rows[0]);
        Assert.Equal(new[] { "2", "20", "30" }, rows[1]);
        Assert.Equal(new[] { "3", "30", "60" }, rows[2]);
    }

    [Fact]
    public void Frame_Rows_BoundedSum_PrimaryKeyOrder_UsesRowPositions()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sparse_sales(id INTEGER PRIMARY KEY, amount INT)");
        DbHelper.Exec(_conn, "INSERT INTO sparse_sales VALUES(10,1),(20,2),(30,NULL),(40,4)");

        var rows = DbHelper.Query(_conn,
            "SELECT id, SUM(amount) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) " +
            "FROM sparse_sales LIMIT 4");

        Assert.Equal(new[] { "10", "3" }, rows[0]);
        Assert.Equal(new[] { "20", "3" }, rows[1]);
        Assert.Equal(new[] { "30", "6" }, rows[2]);
        Assert.Equal(new[] { "40", "4" }, rows[3]);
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
        Assert.Equal(new[] { "15.0", "20.0", "30.0", "40.0", "45.0" }, rows);
    }
}

public sealed class WindowInArithmeticTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public WindowInArithmeticTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE emp (id INTEGER PRIMARY KEY, name TEXT, salary INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (1,'Alice',95000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (2,'Bob',82000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (3,'Carol',71000)");
        DbHelper.Exec(_conn, "INSERT INTO emp VALUES (4,'Dave',68000)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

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
        Assert.Equal(["0.0", "0.33", "0.67", "1.0"], rows);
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
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public ChainedCteTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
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

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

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
    public void RecursiveCte_FeedsSecondCte_PreservesNamedColumn()
    {
        const string sql = @"
            WITH RECURSIVE numbers(n) AS (
                SELECT 1
                UNION ALL
                SELECT n + 1 FROM numbers WHERE n < 5
            ),
            squares AS (
                SELECT n, n * n AS square FROM numbers
            )
            SELECT square FROM squares ORDER BY n";

        var squares = DbHelper.ColumnTimeout(_conn, sql);
        Assert.Equal(["1", "4", "9", "16", "25"], squares);
    }

    [Fact]
    public void RecursiveCte_FeedsAggregateCte_PreservesNamedColumn()
    {
        const string sql = @"
            WITH RECURSIVE numbers(n) AS (
                SELECT 1
                UNION ALL
                SELECT n + 1 FROM numbers WHERE n < 5
            ),
            total AS (
                SELECT SUM(n * n) AS value FROM numbers
            )
            SELECT value FROM total";

        Assert.Equal("55", DbHelper.ScalarTimeout(_conn, sql));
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
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public RangeFrameTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE scores (id INT, grp INT, val INT)");
        DbHelper.Exec(_conn,
            "INSERT INTO scores VALUES " +
            "(1,1,10),(2,1,10),(3,1,20),(4,1,30)," +
            "(5,2,5),(6,2,5),(7,2,15)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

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


public sealed class RangeFrameExtendedTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public RangeFrameExtendedTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);

        DbHelper.Exec(_conn, "CREATE TABLE t (id INT, grp TEXT, val INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1,'A',30),(2,'A',30),(3,'A',35),(4,'A',40),(5,'B',10),(6,'B',10),(7,'B',15)");
    }
    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Range_CurrentRow_PeerGroup_BothPeersGetSameSum()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (ORDER BY val RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) FROM t ORDER BY id");
        Assert.Equal(["95", "95", "130", "170", "20", "20", "35"], rows);
    }

    [Fact]
    public void Range_ValuePreceding_Clamps_To_PartitionStart()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (PARTITION BY grp ORDER BY val RANGE BETWEEN 100 PRECEDING AND CURRENT ROW) FROM t ORDER BY id");
        Assert.Equal("60", rows[0]);
        Assert.Equal("60", rows[1]);
        Assert.Equal("95", rows[2]);
        Assert.Equal("135", rows[3]);
    }

    [Fact]
    public void Range_NFollowing_Advances_End_By_Value()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (PARTITION BY grp ORDER BY val RANGE BETWEEN CURRENT ROW AND 5 FOLLOWING) FROM t ORDER BY id");
        Assert.Equal("95", rows[0]);
        Assert.Equal("95", rows[1]);
        Assert.Equal("75", rows[2]);
        Assert.Equal("40", rows[3]);
    }

    [Fact]
    public void Range_UnboundedPreceding_UnboundedFollowing_WithPartition_GivesGroupTotal()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (PARTITION BY grp RANGE BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM t ORDER BY id");
        Assert.Equal(["135", "135", "135", "135", "35", "35", "35"], rows);
    }

    [Fact]
    public void Range_UnboundedFollowing_Partitioned_Ordered()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(val) OVER (PARTITION BY grp ORDER BY val RANGE BETWEEN CURRENT ROW AND UNBOUNDED FOLLOWING) FROM t ORDER BY id");
        Assert.Equal(["135", "135", "75", "40", "35", "35", "15"], rows);
    }
}

public sealed class VdbeOpcodeSmoke : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;
    public VdbeOpcodeSmoke()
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
    public void DropTable_Removes_Table()
    {
        DbHelper.Exec(_conn, "CREATE TABLE tmp (id INT)");
        DbHelper.Exec(_conn, "DROP TABLE tmp");
        Assert.ThrowsAny<Exception>(() => DbHelper.Scalar(_conn, "SELECT * FROM tmp"));
    }

    [Fact]
    public void DropIndex_Removes_Index()
    {
        DbHelper.Exec(_conn, "CREATE TABLE ti (id INT, val INT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_ti ON ti(val)");
        DbHelper.Exec(_conn, "DROP INDEX idx_ti");
        Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM ti"));
    }

    [Fact]
    public void DropTrigger_Removes_Trigger()
    {
        DbHelper.Exec(_conn, "CREATE TABLE tt (id INT)");
        DbHelper.Exec(_conn, "CREATE TABLE tlog (x INT)");
        DbHelper.Exec(_conn, "CREATE TRIGGER trg AFTER INSERT ON tt FOR EACH ROW BEGIN INSERT INTO tlog VALUES(1); END");
        DbHelper.Exec(_conn, "DROP TRIGGER trg");
        DbHelper.Exec(_conn, "INSERT INTO tt VALUES(1)");
        Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM tlog"));
    }

    [Fact]
    public void MustBeInt_Cast_Valid()
    {
        Assert.Equal("42", DbHelper.Scalar(_conn, "SELECT CAST('42' AS INTEGER)"));
    }

    [Fact]
    public void RealAffinity_Float_Result()
    {
        Assert.Equal("3.14", DbHelper.Scalar(_conn, "SELECT CAST(3.14 AS REAL)"));
    }

    [Fact]
    public void IsNull_And_NotNull()
    {
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT CASE WHEN NULL IS NULL THEN 1 ELSE 0 END"));
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT CASE WHEN 1 IS NOT NULL THEN 1 ELSE 0 END"));
    }

    [Fact]
    public void OffsetLimit_Clause()
    {
        DbHelper.Exec(_conn, "CREATE TABLE nums (n INT)");
        DbHelper.Exec(_conn, "INSERT INTO nums VALUES(1),(2),(3),(4),(5)");
        var rows = DbHelper.Column(_conn, "SELECT n FROM nums ORDER BY n LIMIT 3 OFFSET 1");
        Assert.Equal(["2", "3", "4"], rows);
    }

    [Fact]
    public void Coroutine_Recursive_CTE_Uses_Yield()
    {
        var rows = DbHelper.Column(_conn,
            "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<5) SELECT n FROM cnt");
        Assert.Equal(["1", "2", "3", "4", "5"], rows);
    }

    [Fact]
    public void AggInverse_SlidingWindow_Count()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sv (v INT)");
        DbHelper.Exec(_conn, "INSERT INTO sv VALUES (1),(2),(3),(4),(5)");
        var rows = DbHelper.Column(_conn,
            "SELECT COUNT(v) OVER (ORDER BY v ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM sv ORDER BY v");
        Assert.Equal(["2", "3", "3", "3", "2"], rows);
    }

    [Fact]
    public void SeekScan_Range_Scan()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sr (id INT PRIMARY KEY, val INT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sr_val ON sr(val)");
        for (int i = 1; i <= 10; i++)
            DbHelper.Exec(_conn, $"INSERT INTO sr VALUES ({i}, {i * 10})");
        var rows = DbHelper.Column(_conn, "SELECT id FROM sr WHERE val >= 30 AND val <= 60 ORDER BY id");
        Assert.Equal(["3", "4", "5", "6"], rows);
    }
}

public sealed class WindowNavFuncTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public WindowNavFuncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INT, grp TEXT, val INT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1,'A',10),(2,'A',20),(3,'A',30),(4,'A',40)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (5,'B',5),(6,'B',15),(7,'B',25)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Ntile_2_EvenSplit()
    {
        var r = DbHelper.Column(_conn,
            "SELECT NTILE(2) OVER (ORDER BY id) FROM t ORDER BY id");
        Assert.Equal(["1", "1", "1", "1", "2", "2", "2"], r);
    }

    [Fact]
    public void Ntile_4_Partition()
    {
        var r = DbHelper.Column(_conn,
            "SELECT NTILE(2) OVER (PARTITION BY grp ORDER BY id) FROM t ORDER BY id");
        Assert.Equal(["1", "1", "2", "2", "1", "1", "2"], r);
    }

    [Fact]
    public void Ntile_MoreBucketsThanRows_EachRowOwnBucket()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (1),(2),(3)");
            var r = DbHelper.Column(c, "SELECT NTILE(5) OVER (ORDER BY v) FROM s ORDER BY v");
            Assert.Equal(["1", "2", "3"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void CumeDist_Basic()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (10),(20),(30),(40),(50)");
            var r = DbHelper.Column(c,
                "SELECT CAST(CUME_DIST() OVER (ORDER BY v) * 100 AS INTEGER) FROM s ORDER BY v");
            Assert.Equal(["20", "40", "60", "80", "100"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void CumeDist_WithTies()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (10),(10),(30)");
            var r = DbHelper.Column(c,
                "SELECT ROUND(CUME_DIST() OVER (ORDER BY v), 4) FROM s ORDER BY v");
            Assert.Equal(["0.6667", "0.6667", "1.0"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void PercentRank_Basic()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (10),(20),(30),(40),(50)");
            var r = DbHelper.Column(c,
                "SELECT ROUND(PERCENT_RANK() OVER (ORDER BY v), 2) FROM s ORDER BY v");
            Assert.Equal(["0.0", "0.25", "0.5", "0.75", "1.0"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void PercentRank_SingleRow_IsZero()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (42)");
            var r = DbHelper.Column(c,
                "SELECT PERCENT_RANK() OVER (ORDER BY v) FROM s");
            Assert.Equal(["0.0"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void FirstValue_Basic()
    {
        var r = DbHelper.Column(_conn,
            "SELECT FIRST_VALUE(val) OVER (PARTITION BY grp ORDER BY id) FROM t ORDER BY id");
        Assert.Equal(["10", "10", "10", "10", "5", "5", "5"], r);
    }

    [Fact]
    public void FirstValue_NoPartition()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (3),(1),(2)");
            var r = DbHelper.Column(c,
                "SELECT FIRST_VALUE(v) OVER (ORDER BY v) FROM s ORDER BY v");
            Assert.Equal(["1", "1", "1"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void LastValue_DefaultFrame_IsCurrentRow()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (1),(2),(3)");
            var r = DbHelper.Column(c,
                "SELECT LAST_VALUE(v) OVER (ORDER BY v) FROM s ORDER BY v");
            Assert.Equal(["1", "2", "3"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void NthValue_Second()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (10),(20),(30),(40)");
            var r = DbHelper.Column(c,
                "SELECT NTH_VALUE(v, 2) OVER (ORDER BY v ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM s ORDER BY v");
            Assert.Equal(["20", "20", "20", "20"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void NthValue_First_SameAsFirstValue()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (5),(10),(15)");
            var r = DbHelper.Column(c,
                "SELECT NTH_VALUE(v, 1) OVER (ORDER BY v ROWS BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM s ORDER BY v");
            Assert.Equal(["5", "5", "5"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void Lag_DefaultValue_UsedWhenNoPriorRow()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (10),(20),(30)");
            var r = DbHelper.Column(c,
                "SELECT LAG(v, 1, 0) OVER (ORDER BY v) FROM s ORDER BY v");
            Assert.Equal(["0", "10", "20"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void Lead_DefaultValue_UsedWhenNoNextRow()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (10),(20),(30)");
            var r = DbHelper.Column(c,
                "SELECT LEAD(v, 1, 0) OVER (ORDER BY v) FROM s ORDER BY v");
            Assert.Equal(["20", "30", "0"], r);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }

    [Fact]
    public void RowNumber_PartitionBy_ResetsPerPartition()
    {
        var r = DbHelper.Column(_conn,
            "SELECT ROW_NUMBER() OVER (PARTITION BY grp ORDER BY id) FROM t ORDER BY id");
        Assert.Equal(["1", "2", "3", "4", "1", "2", "3"], r);
    }

    [Fact]
    public void Rank_DenseRank_WithTies()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        try
        {
            using var c = DbHelper.OpenFile(dbPath);
            DbHelper.Exec(c, "CREATE TABLE s (v INT)");
            DbHelper.Exec(c, "INSERT INTO s VALUES (10),(10),(20),(30),(30)");
            var rank = DbHelper.Column(c,
                "SELECT RANK() OVER (ORDER BY v) FROM s ORDER BY v");
            var drank = DbHelper.Column(c,
                "SELECT DENSE_RANK() OVER (ORDER BY v) FROM s ORDER BY v");
            Assert.Equal(["1", "1", "3", "4", "4"], rank);
            Assert.Equal(["1", "1", "2", "3", "3"], drank);
        }
        finally { DbHelper.DeleteDirectoryRecursive(tempDir); }
    }
}
