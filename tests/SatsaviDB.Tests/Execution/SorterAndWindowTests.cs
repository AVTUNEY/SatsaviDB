using Xunit;

namespace SatsaviDB.Tests;

public sealed class SorterCompareTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public SorterCompareTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER, grp INTEGER, val INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1,1,10)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (2,1,20)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (3,2,30)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (4,2,40)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (5,3,50)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void GroupBy_SingleKey_Sum()
    {
        var rows = DbHelper.Query(_conn,
            "SELECT grp, SUM(val) FROM t GROUP BY grp ORDER BY grp");
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "1", "30" }, rows[0]);
        Assert.Equal(new[] { "2", "70" }, rows[1]);
        Assert.Equal(new[] { "3", "50" }, rows[2]);
    }

    [Fact]
    public void GroupBy_SingleKey_Count()
    {
        var rows = DbHelper.Query(_conn,
            "SELECT grp, COUNT(*) FROM t GROUP BY grp ORDER BY grp");
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "1", "2" }, rows[0]);
        Assert.Equal(new[] { "2", "2" }, rows[1]);
        Assert.Equal(new[] { "3", "1" }, rows[2]);
    }

    [Fact]
    public void GroupBy_SingleKey_Avg()
    {
        var rows = DbHelper.Query(_conn,
            "SELECT grp, AVG(val) FROM t GROUP BY grp ORDER BY grp");
        Assert.Equal(3, rows.Count);
        Assert.Equal("15.0", rows[0][1]);
        Assert.Equal("35.0", rows[1][1]);
        Assert.Equal("50.0", rows[2][1]);
    }

    [Fact]
    public void GroupBy_MultiKey_Sum()
    {
        DbHelper.Exec(_conn, "CREATE TABLE mt (a INTEGER, b INTEGER, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO mt VALUES (1,1,5)");
        DbHelper.Exec(_conn, "INSERT INTO mt VALUES (1,1,15)");
        DbHelper.Exec(_conn, "INSERT INTO mt VALUES (1,2,10)");
        DbHelper.Exec(_conn, "INSERT INTO mt VALUES (2,1,20)");

        var rows = DbHelper.Query(_conn,
            "SELECT a, b, SUM(v) FROM mt GROUP BY a, b ORDER BY a, b");
        Assert.Equal(3, rows.Count);
        Assert.Equal(new[] { "1", "1", "20" }, rows[0]);
        Assert.Equal(new[] { "1", "2", "10" }, rows[1]);
        Assert.Equal(new[] { "2", "1", "20" }, rows[2]);
    }

    [Fact]
    public void GroupBy_OrderByAggDesc()
    {
        var rows = DbHelper.Query(_conn,
            "SELECT grp, SUM(val) FROM t GROUP BY grp ORDER BY SUM(val) DESC");
        Assert.Equal(3, rows.Count);
        Assert.Equal("2", rows[0][0]);
        Assert.Equal("3", rows[1][0]);
        Assert.Equal("1", rows[2][0]);
    }

    [Fact]
    public void GroupBy_Having()
    {
        var rows = DbHelper.Query(_conn,
            "SELECT grp, SUM(val) FROM t GROUP BY grp HAVING SUM(val) > 30 ORDER BY grp");
        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "2", "70" }, rows[0]);
        Assert.Equal(new[] { "3", "50" }, rows[1]);
    }

    [Fact]
    public void GroupBy_HiddenAvgHaving_CountSumFastPathHandlesNulls()
    {
        DbHelper.Exec(_conn, "CREATE TABLE hidden_having (grp INTEGER, val INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO hidden_having VALUES (1,10), (1,NULL), (2,30), (2,50), (3,NULL)");

        var rows = DbHelper.Query(_conn, """
            SELECT grp, COUNT(*), SUM(val)
            FROM hidden_having
            GROUP BY grp
            HAVING AVG(val) > 20
            ORDER BY grp
            """);

        Assert.Single(rows);
        Assert.Equal(new[] { "2", "2", "80" }, rows[0]);
    }

    [Fact]
    public void GroupBy_TextKey()
    {
        DbHelper.Exec(_conn, "CREATE TABLE st (cat TEXT, n INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO st VALUES ('apple', 1)");
        DbHelper.Exec(_conn, "INSERT INTO st VALUES ('banana', 2)");
        DbHelper.Exec(_conn, "INSERT INTO st VALUES ('apple', 3)");
        DbHelper.Exec(_conn, "INSERT INTO st VALUES ('banana', 4)");

        var rows = DbHelper.Query(_conn,
            "SELECT cat, SUM(n) FROM st GROUP BY cat ORDER BY cat");
        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "apple", "4" }, rows[0]);
        Assert.Equal(new[] { "banana", "6" }, rows[1]);
    }

    [Fact]
    public void GroupBy_MultiAgg_WithWhere_OrderByLimit()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales (cat TEXT, amount INTEGER)");
        DbHelper.Exec(_conn, @"
            INSERT INTO sales VALUES
            ('a', 10), ('a', 20), ('a', 30),
            ('b', 100), ('b', 10),
            ('c', 5), ('c', 15), ('c', 25)");

        var rows = DbHelper.Query(_conn, @"
            SELECT cat, COUNT(*), AVG(amount), SUM(amount)
            FROM sales
            WHERE amount >= 10
            GROUP BY cat
            ORDER BY SUM(amount) DESC
            LIMIT 2");

        Assert.Equal(2, rows.Count);
        Assert.Equal(new[] { "b", "2", "55.0", "110" }, rows[0]);
        Assert.Equal(new[] { "a", "3", "20.0", "60" }, rows[1]);
    }

    [Fact]
    public void Explain_GroupBy_FastPath_UsesGroupAggOpcodes()
    {
        var rows = DbHelper.Query(_conn,
            "EXPLAIN SELECT grp, COUNT(*), AVG(val) FROM t WHERE val >= 10 GROUP BY grp ORDER BY AVG(val) DESC LIMIT 2");

        Assert.Contains(rows, r => r.Any(c => c == "GroupAggOpen"));
        Assert.Contains(rows, r => r.Any(c => c == "GroupAggStep"));
        Assert.Contains(rows, r => r.Any(c => c == "GroupAggLoad"));
    }

    [Fact]
    public void GroupBy_IntegerPrimaryKey_StreamsWithoutGroupAggState()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pk_stream (id INTEGER PRIMARY KEY, val INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO pk_stream VALUES (3,30)");
        DbHelper.Exec(_conn, "INSERT INTO pk_stream VALUES (1,10)");
        DbHelper.Exec(_conn, "INSERT INTO pk_stream VALUES (2,20)");

        var result = DbHelper.Query(_conn,
            "SELECT id, COUNT(*), SUM(val) FROM pk_stream WHERE val >= 20 GROUP BY id");

        Assert.Equal(2, result.Count);
        Assert.Equal(new[] { "2", "1", "20" }, result[0]);
        Assert.Equal(new[] { "3", "1", "30" }, result[1]);

        var opcodes = DbHelper.Query(_conn,
            "EXPLAIN SELECT id, COUNT(*), SUM(val) FROM pk_stream WHERE val >= 20 GROUP BY id");

        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "GroupAggOpen"));
        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "SorterOpen"));
        Assert.Contains(opcodes, r => r.Any(c => c == "AggStep"));
    }

    [Fact]
    public void GroupBy_EqualityPrefixIndex_StreamsWithinPrefix()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales_stream (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_stream_category_amount ON sales_stream(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream VALUES (1,7,20)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream VALUES (2,8,10)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream VALUES (3,7,10)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream VALUES (4,7,20)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream VALUES (5,8,20)");

        var result = DbHelper.Query(_conn,
            "SELECT amount, COUNT(*) FROM sales_stream WHERE category = 7 GROUP BY amount");

        Assert.Equal(2, result.Count);
        Assert.Equal(new[] { "10", "1" }, result[0]);
        Assert.Equal(new[] { "20", "2" }, result[1]);

        var opcodes = DbHelper.Query(_conn,
            "EXPLAIN SELECT amount, COUNT(*) FROM sales_stream WHERE category = 7 GROUP BY amount");

        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "GroupAggOpen"));
        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "SorterOpen"));
        Assert.Contains(opcodes, r => r.Any(c => c == "SeekGE"));
        Assert.Contains(opcodes, r => r.Any(c => c == "IdxGT"));
    }

    [Fact]
    public void GroupBy_EqualityPrefixIndex_StreamsWithTableLookupForAggregateArgs()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales_stream_qty (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, qty INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_stream_qty_category_amount ON sales_stream_qty(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_qty VALUES (1,7,20,2)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_qty VALUES (2,8,10,9)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_qty VALUES (3,7,10,4)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_qty VALUES (4,7,20,5)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_qty VALUES (5,8,20,7)");

        var result = DbHelper.Query(_conn,
            "SELECT amount, COUNT(*), SUM(qty) FROM sales_stream_qty WHERE category = 7 GROUP BY amount");

        Assert.Equal(2, result.Count);
        Assert.Equal(new[] { "10", "1", "4" }, result[0]);
        Assert.Equal(new[] { "20", "2", "7" }, result[1]);

        var opcodes = DbHelper.Query(_conn,
            "EXPLAIN SELECT amount, COUNT(*), SUM(qty) FROM sales_stream_qty WHERE category = 7 GROUP BY amount");

        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "GroupAggOpen"));
        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "SorterOpen"));
        Assert.Contains(opcodes, r => r.Any(c => c == "SeekGE"));
        Assert.Contains(opcodes, r => r.Any(c => c == "IdxGT"));
        Assert.Contains(opcodes, r => r.Any(c => c == "NotExists"));
    }

    [Fact]
    public void GroupBy_EqualityPrefixIndex_OrderByGroupKeyAvoidsOutputSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales_stream_ordered (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, qty INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_stream_ordered_category_amount ON sales_stream_ordered(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_ordered VALUES (1,7,20,2)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_ordered VALUES (2,7,10,4)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_ordered VALUES (3,7,20,5)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_ordered VALUES (4,8,10,9)");

        var result = DbHelper.Query(_conn,
            "SELECT amount, SUM(qty) FROM sales_stream_ordered WHERE category = 7 GROUP BY amount ORDER BY amount LIMIT 1");

        Assert.Single(result);
        Assert.Equal(new[] { "10", "4" }, result[0]);

        var opcodes = DbHelper.Query(_conn,
            "EXPLAIN SELECT amount, SUM(qty) FROM sales_stream_ordered WHERE category = 7 GROUP BY amount ORDER BY amount LIMIT 1");

        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "GroupAggOpen"));
        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "SorterOpen"));
        Assert.Contains(opcodes, r => r.Any(c => c == "SeekGE"));
        Assert.Contains(opcodes, r => r.Any(c => c == "IdxGT"));
    }

    [Fact]
    public void GroupBy_EqualityPrefixIndex_OrderByGroupKeyDescKeepsOutputSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales_stream_ordered_desc (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, qty INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_stream_ordered_desc_category_amount ON sales_stream_ordered_desc(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_ordered_desc VALUES (1,7,20,2)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_ordered_desc VALUES (2,7,10,4)");

        var opcodes = DbHelper.Query(_conn,
            "EXPLAIN SELECT amount, SUM(qty) FROM sales_stream_ordered_desc WHERE category = 7 GROUP BY amount ORDER BY amount DESC");

        Assert.Contains(opcodes, r => r.Any(c => c == "SorterOpen"));
    }

    [Fact]
    public void GroupBy_IndexOrder_OrderByGroupKeyPrefixAvoidsOutputSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales_stream_prefix (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, qty INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_stream_prefix_category_amount ON sales_stream_prefix(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_prefix VALUES (1,2,20,2)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_prefix VALUES (2,1,30,4)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_prefix VALUES (3,1,10,5)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_prefix VALUES (4,2,10,9)");

        var result = DbHelper.Query(_conn,
            "SELECT category, amount, COUNT(*) FROM sales_stream_prefix GROUP BY category, amount ORDER BY category LIMIT 2");

        Assert.Equal(2, result.Count);
        Assert.Equal("1", result[0][0]);
        Assert.Equal("1", result[1][0]);

        var opcodes = DbHelper.Query(_conn,
            "EXPLAIN SELECT category, amount, COUNT(*) FROM sales_stream_prefix GROUP BY category, amount ORDER BY category LIMIT 2");

        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "GroupAggOpen"));
        Assert.DoesNotContain(opcodes, r => r.Any(c => c == "SorterOpen"));
    }

    [Fact]
    public void GroupBy_IndexOrder_OrderByNonPrefixGroupKeyKeepsOutputSorter()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sales_stream_nonprefix (id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, qty INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_sales_stream_nonprefix_category_amount ON sales_stream_nonprefix(category, amount)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_nonprefix VALUES (1,2,20,2)");
        DbHelper.Exec(_conn, "INSERT INTO sales_stream_nonprefix VALUES (2,1,30,4)");

        var opcodes = DbHelper.Query(_conn,
            "EXPLAIN SELECT category, amount, SUM(qty) FROM sales_stream_nonprefix GROUP BY category, amount ORDER BY amount");

        Assert.Contains(opcodes, r => r.Any(c => c == "SorterOpen"));
    }

    [Fact]
    public void Explain_NonCoveringIndexedGroupBy_UsesHashGroupAgg()
    {
        DbHelper.Exec(_conn, "CREATE INDEX idx_t_grp ON t(grp)");

        var rows = DbHelper.Query(_conn,
            "EXPLAIN SELECT grp, COUNT(*), AVG(val), MAX(val), MIN(val) FROM t GROUP BY grp");

        Assert.Contains(rows, r => r.Any(c => c == "GroupAggOpen"));
        Assert.Contains(rows, r => r.Any(c => c == "GroupAggStep"));
        Assert.Contains(rows, r => r.Any(c => c == "GroupAggLoad"));
    }

    [Fact]
    public void Explain_IndexedGroupByHaving_CountSum_UsesIndexAggregate()
    {
        DbHelper.Exec(_conn, "CREATE INDEX idx_t_grp_val ON t(grp, val)");

        var rows = DbHelper.Query(_conn,
            "EXPLAIN SELECT grp, COUNT(*), SUM(val) FROM t GROUP BY grp HAVING COUNT(*) > 1");

        Assert.Contains(rows, r => r.Any(c => c == "GroupIndexCountSum"));
        Assert.DoesNotContain(rows, r => r.Any(c => c == "GroupAggOpen"));
    }

    [Fact]
    public void Explain_GroupBy_ThreeWayJoin_UsesGroupAggOpcodes()
    {
        DbHelper.Exec(_conn, "CREATE TABLE customers (id INTEGER, region TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER, category TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE orders (id INTEGER, customer_id INTEGER, product_id INTEGER, total INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_orders_customer_id ON orders(customer_id)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_orders_product_id ON orders(product_id)");

        var rows = DbHelper.Query(_conn, @"
            EXPLAIN
            SELECT c.region, p.category, COUNT(*) cnt, SUM(o.total) tot
            FROM customers c
            JOIN orders o ON c.id = o.customer_id
            JOIN products p ON o.product_id = p.id
            GROUP BY c.region, p.category
            ORDER BY tot DESC");

        Assert.Contains(rows, r => r.Any(c => c == "GroupAggOpen"));
        Assert.Contains(rows, r => r.Any(c => c == "GroupAggStep"));
        Assert.Contains(rows, r => r.Any(c => c == "GroupAggLoad"));
    }
}

public sealed class AggInverseTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public AggInverseTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE t (id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1,10)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (2,20)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (3,30)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (4,40)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (5,50)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void SlidingWindow_Sum_1Preceding_1Following()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "30", "60", "90", "120", "90" }, rows);
    }

    [Fact]
    public void SlidingWindow_Sum_2Preceding_CurrentRow()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND CURRENT ROW) FROM t");
        Assert.Equal(new[] { "10", "30", "60", "90", "120" }, rows);
    }

    [Fact]
    public void SlidingWindow_Avg_1Preceding_1Following()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT AVG(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "15.0", "20.0", "30.0", "40.0", "45.0" }, rows);
    }

    [Fact]
    public void SlidingWindow_Count_1Preceding_1Following()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT COUNT(*) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "2", "3", "3", "3", "2" }, rows);
    }

    [Fact]
    public void SlidingWindow_Sum_CurrentRow_1Following()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN CURRENT ROW AND 1 FOLLOWING) FROM t");
        Assert.Equal(new[] { "30", "50", "70", "90", "50" }, rows);
    }

    [Fact]
    public void SlidingWindow_Sum_Wider_Window()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN 2 PRECEDING AND 2 FOLLOWING) FROM t");
        Assert.Equal(new[] { "60", "100", "150", "140", "120" }, rows);
    }

    [Fact]
    public void SlidingWindow_Sum_WithNulls()
    {
        DbHelper.Exec(_conn, "CREATE TABLE tn (id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO tn VALUES (1, 10)");
        DbHelper.Exec(_conn, "INSERT INTO tn VALUES (2, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO tn VALUES (3, 30)");

        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM tn");
        Assert.Equal(new[] { "10", "40", "30" }, rows);
    }

    [Fact]
    public void SlidingWindow_Count_WithNulls()
    {
        DbHelper.Exec(_conn, "CREATE TABLE cn (id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO cn VALUES (1, 10)");
        DbHelper.Exec(_conn, "INSERT INTO cn VALUES (2, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO cn VALUES (3, 30)");

        var rows = DbHelper.Column(_conn,
            "SELECT COUNT(v) OVER (ORDER BY id ROWS BETWEEN 1 PRECEDING AND 1 FOLLOWING) FROM cn");
        Assert.Equal(new[] { "1", "2", "1" }, rows);
    }

    [Fact]
    public void SlidingWindow_Partitioned_Sum()
    {
        DbHelper.Exec(_conn, "CREATE TABLE pt (id INTEGER, grp INTEGER, v INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO pt VALUES (1,1,10)");
        DbHelper.Exec(_conn, "INSERT INTO pt VALUES (2,1,20)");
        DbHelper.Exec(_conn, "INSERT INTO pt VALUES (3,1,30)");
        DbHelper.Exec(_conn, "INSERT INTO pt VALUES (4,2,100)");
        DbHelper.Exec(_conn, "INSERT INTO pt VALUES (5,2,200)");

        var rows = DbHelper.Column(_conn,
            "SELECT SUM(v) OVER (PARTITION BY grp ORDER BY id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) FROM pt ORDER BY id");
        Assert.Equal(new[] { "10", "30", "50", "100", "300" }, rows);
    }
}
