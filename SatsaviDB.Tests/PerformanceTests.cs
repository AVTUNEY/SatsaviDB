using System;
using System.Diagnostics;
using System.Text;
using SatsaviDB;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

[Trait("Category", "Performance")]
public class PerformanceTests
{
    private readonly ITestOutputHelper _out;
    public PerformanceTests(ITestOutputHelper output) { _out = output; }

    private long BestOfMs(int runs, Action body)
    {
        body();
        long best = long.MaxValue;
        for (int i = 0; i < runs; i++)
        {
            var sw = Stopwatch.StartNew();
            body();
            sw.Stop();
            if (sw.ElapsedMilliseconds < best) best = sw.ElapsedMilliseconds;
        }
        return best;
    }

    private void AssertUnder(string name, long elapsedMs, long budgetMs)
    {
        _out.WriteLine($"{name}: {elapsedMs} ms (budget {budgetMs} ms)");
        Assert.True(elapsedMs <= budgetMs,
            $"{name} took {elapsedMs} ms, budget is {budgetMs} ms");
    }

    private static SatsaviConnection SeedCustomersOrders(int customers, int orders)
    {
        var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE customers(id INTEGER PRIMARY KEY, name TEXT, region INTEGER);");
        DbHelper.Exec(conn, "CREATE TABLE orders(id INTEGER PRIMARY KEY, cust_id INTEGER, status INTEGER, amount INTEGER);");
        DbHelper.Exec(conn, "CREATE INDEX ix_orders_cust ON orders(cust_id);");
        DbHelper.Exec(conn, "CREATE INDEX ix_orders_status ON orders(status);");

        DbHelper.Exec(conn, "BEGIN");
        var sb = new StringBuilder();
        for (int i = 0; i < customers; i++)
        {
            sb.Clear();
            sb.Append("INSERT INTO customers VALUES(").Append(i).Append(",'c").Append(i).Append("',").Append(i % 10).Append(");");
            DbHelper.Exec(conn, sb.ToString());
        }
        for (int i = 0; i < orders; i++)
        {
            sb.Clear();
            sb.Append("INSERT INTO orders VALUES(").Append(i).Append(',').Append(i % customers).Append(',').Append(i % 5).Append(',').Append((i * 7) % 1000).Append(");");
            DbHelper.Exec(conn, sb.ToString());
        }
        DbHelper.Exec(conn, "COMMIT");
        return conn;
    }

    [Fact]
    public void Perf_HeavyInLargeLiteral_Under15ms()
    {
        using var conn = SeedCustomersOrders(1000, 10000);
        var inList = new StringBuilder();
        for (int i = 0; i < 200; i++)
        {
            if (i > 0) inList.Append(',');
            inList.Append(i);
        }
        string sql = $"SELECT COUNT(*) FROM orders WHERE cust_id IN ({inList})";

        long ms = BestOfMs(3, () =>
        {
            var n = DbHelper.Scalar(conn, sql);
            Assert.NotNull(n);
        });
        AssertUnder(nameof(Perf_HeavyInLargeLiteral_Under15ms), ms, 15);
    }

    [Fact]
    public void Perf_HeavySelfJoin_Under200ms()
    {
        using var conn = SeedCustomersOrders(1000, 10000);
        string sql = "SELECT COUNT(*) FROM orders o1 JOIN orders o2 ON o1.cust_id = o2.cust_id WHERE o1.id < 100";
        long ms = BestOfMs(3, () =>
        {
            var n = DbHelper.Scalar(conn, sql);
            Assert.NotNull(n);
        });
        AssertUnder(nameof(Perf_HeavySelfJoin_Under200ms), ms, 200);
    }

    [Fact]
    public void Perf_HeavyLeftJoinAgg_Under80ms()
    {
        using var conn = SeedCustomersOrders(1000, 10000);
        string sql = "SELECT c.id, COUNT(o.id) FROM customers c LEFT JOIN orders o ON o.cust_id = c.id GROUP BY c.id";
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, sql);
            Assert.Equal(1000, rows.Count);
        });
        AssertUnder(nameof(Perf_HeavyLeftJoinAgg_Under80ms), ms, 80);
    }

    [Fact]
    public void Perf_ComplexNestedSubquery_Under50ms()
    {
        using var conn = SeedCustomersOrders(1000, 10000);
        string sql = "SELECT COUNT(*) FROM customers c WHERE c.id IN (SELECT cust_id FROM orders WHERE status IN (1,2,3) AND amount > 500)";
        long ms = BestOfMs(3, () =>
        {
            var n = DbHelper.Scalar(conn, sql);
            Assert.NotNull(n);
        });
        AssertUnder(nameof(Perf_ComplexNestedSubquery_Under50ms), ms, 50);
    }

    [Fact]
    public void Perf_LeftJoinAgg_UnmatchedRowsAppear()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE customers(id INTEGER PRIMARY KEY, name TEXT);");
        DbHelper.Exec(conn, "CREATE TABLE orders(id INTEGER PRIMARY KEY, cust_id INTEGER);");
        DbHelper.Exec(conn, "CREATE INDEX ix_orders_cust ON orders(cust_id);");
        DbHelper.Exec(conn, "INSERT INTO customers VALUES(1,'a'),(2,'b'),(3,'c');");
        DbHelper.Exec(conn, "INSERT INTO orders VALUES(10,1),(11,1),(12,3);");

        var rows = DbHelper.Query(conn,
            "SELECT c.id, COUNT(o.id) FROM customers c LEFT JOIN orders o ON o.cust_id=c.id GROUP BY c.id ORDER BY c.id");
        Assert.Equal(3, rows.Count);
        Assert.Equal("1", rows[0][0]); Assert.Equal("2", rows[0][1]);
        Assert.Equal("2", rows[1][0]); Assert.Equal("0", rows[1][1]);
        Assert.Equal("3", rows[2][0]); Assert.Equal("1", rows[2][1]);
    }

    [Fact]
    public void Perf_IndexedLookup100k_Under1500ms()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(conn, "BEGIN");
        var sb = new StringBuilder();
        for (int i = 0; i < 100000; i++)
        {
            sb.Clear();
            sb.Append("INSERT INTO t VALUES(").Append(i).Append(',').Append(i * 3).Append(");");
            DbHelper.Exec(conn, sb.ToString());
        }
        DbHelper.Exec(conn, "COMMIT");

        long ms = BestOfMs(2, () =>
        {
            for (int i = 0; i < 1000; i++)
            {
                int id = i * 97 % 100000;
                var v = DbHelper.Scalar(conn, "SELECT v FROM t WHERE id = " + id);
                Assert.NotNull(v);
            }
        });
        AssertUnder(nameof(Perf_IndexedLookup100k_Under1500ms), ms, 1500);
    }

    [Fact]
    public void Perf_Insert10kIntPk_Under500ms()
    {
        long ms = BestOfMs(2, () =>
        {
            using var conn = DbHelper.OpenMemory();
            DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
            DbHelper.Exec(conn, "BEGIN");
            var sb = new StringBuilder();
            for (int i = 0; i < 10000; i++)
            {
                sb.Clear();
                sb.Append("INSERT INTO t VALUES(").Append(i).Append(',').Append(i).Append(");");
                DbHelper.Exec(conn, sb.ToString());
            }
            DbHelper.Exec(conn, "COMMIT");
        });
        AssertUnder(nameof(Perf_Insert10kIntPk_Under500ms), ms, 500);
    }

    [Fact]
    public void Perf_SelectAll10k_Under100ms()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER, s TEXT);");
        DbHelper.Exec(conn, "BEGIN");
        var sb = new StringBuilder();
        for (int i = 0; i < 10000; i++)
        {
            sb.Clear();
            sb.Append("INSERT INTO t VALUES(").Append(i).Append(',').Append(i).Append(",'row_").Append(i).Append("');");
            DbHelper.Exec(conn, sb.ToString());
        }
        DbHelper.Exec(conn, "COMMIT");

        long ms = BestOfMs(2, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT id, v, s FROM t;");
            Assert.Equal(10000, rows.Count);
        });
        AssertUnder(nameof(Perf_SelectAll10k_Under100ms), ms, 100);
    }

    [Fact]
    public void Perf_Join5kX5k_Under50ms()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE a(id INTEGER PRIMARY KEY, b_id INTEGER, va INTEGER);");
        DbHelper.Exec(conn, "CREATE TABLE b(id INTEGER PRIMARY KEY, vb TEXT);");
        DbHelper.Exec(conn, "CREATE INDEX ix_a_b ON a(b_id);");
        DbHelper.Exec(conn, "BEGIN");
        for (int i = 0; i < 5000; i++)
        {
            DbHelper.Exec(conn, $"INSERT INTO a(id,b_id,va) VALUES({i},{i % 5000},{i});");
            DbHelper.Exec(conn, $"INSERT INTO b(id,vb) VALUES({i},'row_{i}');");
        }
        DbHelper.Exec(conn, "COMMIT");

        long ms = BestOfMs(2, () =>
        {
            var rows = DbHelper.Query(conn,
                "SELECT a.id, b.id FROM a JOIN b ON a.b_id = b.id WHERE a.id < 100 LIMIT 50;");
            Assert.True(rows.Count > 0);
        });
        AssertUnder(nameof(Perf_Join5kX5k_Under50ms), ms, 50);
    }

    [Fact]
    public void Perf_HashJoinFullIteration_ManyMatches()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE outer_table(id INTEGER PRIMARY KEY, key INTEGER);");
        DbHelper.Exec(conn, "CREATE TABLE inner_table(id INTEGER PRIMARY KEY, key INTEGER, data TEXT);");
        DbHelper.Exec(conn, "BEGIN");
        
        for (int i = 0; i < 100; i++)
        {
            DbHelper.Exec(conn, $"INSERT INTO outer_table VALUES({i},{i});");
        }
        
        for (int i = 0; i < 5000; i++)
        {
            int key = i / 50;
            DbHelper.Exec(conn, $"INSERT INTO inner_table VALUES({i},{key},'data_{i}');");
        }
        DbHelper.Exec(conn, "COMMIT");

        long ms = BestOfMs(2, () =>
        {
            var rows = DbHelper.Query(conn,
                "SELECT o.id, i.id FROM outer_table o JOIN inner_table i ON o.key = i.key;");
            Assert.Equal(5000, rows.Count);
        });
        
        _out.WriteLine($"Hash join with iteration: {ms} ms for 5000 matches (100 outer × 50 inner matches)");
        Assert.True(ms < 1500, $"Hash join too slow: {ms} ms (target < 1500 ms)");
    }

    [Fact(Skip = "Skipped: Performance test with tight timing budget. Run separately or increase timeout for Debug mode")]
    public void Perf_GroupByAgg_Under100ms()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(g INTEGER, v INTEGER);");
        DbHelper.Exec(conn, "BEGIN");
        var sb = new StringBuilder();
        for (int i = 0; i < 10000; i++)
        {
            sb.Clear();
            sb.Append("INSERT INTO t VALUES(").Append(i % 32).Append(',').Append(i).Append(");");
            DbHelper.Exec(conn, sb.ToString());
        }
        DbHelper.Exec(conn, "COMMIT");

        long ms = BestOfMs(2, () =>
        {
            var rows = DbHelper.Query(conn,
                "SELECT g, SUM(v), COUNT(*), AVG(v) FROM t GROUP BY g;");
            Assert.Equal(32, rows.Count);
        });
        AssertUnder(nameof(Perf_GroupByAgg_Under100ms), ms, 100);
    }

    [Fact]
    public void Perf_StringFunctionChain_Under100ms()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(s TEXT);");
        DbHelper.Exec(conn, "BEGIN");
        var sb = new StringBuilder();
        for (int i = 0; i < 10000; i++)
        {
            sb.Clear();
            sb.Append("INSERT INTO t(s) VALUES('Hello_World_").Append(i).Append("');");
            DbHelper.Exec(conn, sb.ToString());
        }
        DbHelper.Exec(conn, "COMMIT");

        long ms = BestOfMs(2, () =>
        {
            var rows = DbHelper.Query(conn,
                "SELECT length(upper(substr(s,1,8))) FROM t;");
            Assert.Equal(10000, rows.Count);
        });
        AssertUnder(nameof(Perf_StringFunctionChain_Under100ms), ms, 100);
    }
}

