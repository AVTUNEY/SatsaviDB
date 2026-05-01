using System;
using System.Diagnostics;
using System.Text;
using System.Collections.Generic;
using SatsaviDB;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

[Trait("Category", "ComprehensiveBenchmark")]
public class ComprehensiveSqlBenchmarks
{
    private readonly ITestOutputHelper _out;
    public ComprehensiveSqlBenchmarks(ITestOutputHelper output) { _out = output; }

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

    private void LogBench(string name, long ms, string dataSize)
    {
        _out.WriteLine($"✓ {name,-50} {ms,6}ms ({dataSize})");
    }

    private static SatsaviConnection Seed(int rows)
    {
        var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(id INT PRIMARY KEY, val INT, cat TEXT, score REAL);");
        DbHelper.Exec(conn, "CREATE INDEX ix_val ON t(val);");
        DbHelper.Exec(conn, "CREATE INDEX ix_cat ON t(cat);");
        
        DbHelper.Exec(conn, "BEGIN");
        for (int i = 0; i < rows; i++)
        {
            var cat = (i % 10) == 0 ? "A" : (i % 10) == 1 ? "B" : "C";
            DbHelper.Exec(conn, 
                $"INSERT INTO t VALUES({i}, {i * 7 % rows}, '{cat}', {(i * 13.7) % 100.0});");
        }
        DbHelper.Exec(conn, "COMMIT");
        return conn;
    }

    private static SatsaviConnection SeedJoin(int rows)
    {
        var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT, data TEXT);");
        DbHelper.Exec(conn, "CREATE TABLE t2(id INT PRIMARY KEY, t1_id INT, amount INT);");
        DbHelper.Exec(conn, "CREATE INDEX ix_t2_t1 ON t2(t1_id);");
        
        DbHelper.Exec(conn, "BEGIN");
        for (int i = 0; i < rows; i++)
        {
            DbHelper.Exec(conn, $"INSERT INTO t1 VALUES({i}, {i * 3}, 'data{i}');");
            DbHelper.Exec(conn, $"INSERT INTO t2 VALUES({i * 2}, {i}, {i * 5});");
            DbHelper.Exec(conn, $"INSERT INTO t2 VALUES({i * 2 + 1}, {i}, {i * 7});");
        }
        DbHelper.Exec(conn, "COMMIT");
        return conn;
    }
    
    [Fact]
    public void Bench_SelectSimple_1M()
    {
        using var conn = Seed(1000000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t;");
            Assert.NotNull(result);
        });
        LogBench("SELECT COUNT(*) - 1M rows", ms, "1M");
    }

    [Fact]
    public void Bench_SelectStar_10K()
    {
        using var conn = Seed(10000);
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT * FROM t LIMIT 100;");
            Assert.NotEmpty(rows);
        });
        LogBench("SELECT * LIMIT 100 - 10K rows", ms, "10K");
    }

    [Fact]
    public void Bench_SelectWithWhere_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t WHERE val > 50000;");
            Assert.NotNull(result);
        });
        LogBench("SELECT WHERE val > 50000 - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_SelectWhereComplex_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t WHERE val > 30000 AND cat = 'A' AND score < 50.0;");
            Assert.NotNull(result);
        });
        LogBench("SELECT WHERE (complex AND conditions) - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_SelectDistinct_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(DISTINCT cat) FROM t;");
            Assert.NotNull(result);
        });
        LogBench("SELECT DISTINCT cat - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_SelectOrderBy_10K()
    {
        using var conn = Seed(10000);
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT * FROM t ORDER BY score DESC LIMIT 50;");
            Assert.NotEmpty(rows);
        });
        LogBench("SELECT ORDER BY score DESC LIMIT 50 - 10K rows", ms, "10K");
    }

    [Fact]
    public void Bench_SelectOrderByMultiple_10K()
    {
        using var conn = Seed(10000);
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT * FROM t ORDER BY cat, score DESC LIMIT 100;");
            Assert.NotEmpty(rows);
        });
        LogBench("SELECT ORDER BY (cat, score DESC) LIMIT 100 - 10K", ms, "10K");
    }

    [Fact]
    public void Bench_SelectLimit_1M()
    {
        using var conn = Seed(1000000);
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT * FROM t LIMIT 1000 OFFSET 100000;");
            Assert.Equal(1000, rows.Count);
        });
        LogBench("SELECT LIMIT 1000 OFFSET 100000 - 1M rows", ms, "1M");
    }

    // ============ GROUP BY & AGGREGATION ============

    [Fact]
    public void Bench_GroupByCount_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM (SELECT cat, COUNT(*) cnt FROM t GROUP BY cat);");
            Assert.NotNull(result);
        });
        LogBench("GROUP BY cat + COUNT - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_GroupByMultiKey_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT cat, score > 50 as high, COUNT(*) cnt FROM t GROUP BY cat, score > 50;");
            Assert.NotEmpty(rows);
        });
        LogBench("GROUP BY (cat, score > 50) - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_AggregateSum_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT SUM(val) FROM t;");
            Assert.NotNull(result);
        });
        LogBench("SELECT SUM(val) - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_AggregateAvg_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT AVG(score) FROM t;");
            Assert.NotNull(result);
        });
        LogBench("SELECT AVG(score) - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_AggregateMultiple_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*), SUM(val), AVG(score), MIN(val), MAX(score) FROM t;");
            Assert.NotNull(result);
        });
        LogBench("SELECT COUNT/SUM/AVG/MIN/MAX - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_GroupByHaving_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT cat, COUNT(*) cnt FROM t GROUP BY cat HAVING COUNT(*) > 1000;");
            Assert.NotEmpty(rows);
        });
        LogBench("GROUP BY + HAVING COUNT > 1000 - 100K rows", ms, "100K");
    }

    // ============ JOIN BENCHMARKS ============

    [Fact]
    public void Bench_JoinInner_50Kx50K()
    {
        using var conn = SeedJoin(50000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.t1_id;");
            Assert.NotNull(result);
        });
        LogBench("INNER JOIN - 50K×100K rows", ms, "50K×100K");
    }

    [Fact]
    public void Bench_JoinInnerSmall_100Kx100K()
    {
        using var conn = SeedJoin(100000);
        long ms = BestOfMs(2, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.t1_id WHERE t1.val > 100000;");
            Assert.NotNull(result);
        });
        LogBench("INNER JOIN with WHERE - 100K×200K rows", ms, "100K×200K");
    }

    [Fact]
    public void Bench_LeftJoin_50Kx50K()
    {
        using var conn = SeedJoin(50000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t1 LEFT JOIN t2 ON t1.id = t2.t1_id;");
            Assert.NotNull(result);
        });
        LogBench("LEFT JOIN - 50K×100K rows", ms, "50K×100K");
    }

    [Fact]
    public void Bench_JoinWithGroupBy_50Kx50K()
    {
        using var conn = SeedJoin(50000);
        long ms = BestOfMs(2, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT t1.id, COUNT(t2.id) cnt FROM t1 LEFT JOIN t2 ON t1.id = t2.t1_id GROUP BY t1.id LIMIT 100;");
            Assert.NotEmpty(rows);
        });
        LogBench("LEFT JOIN + GROUP BY (limit 100) - 50K×100K rows", ms, "50K×100K");
    }

    [Fact]
    public void Bench_SelfJoin_10K()
    {
        using var conn = Seed(10000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t t1 JOIN t t2 ON t1.cat = t2.cat WHERE t1.id < 1000;");
            Assert.NotNull(result);
        });
        LogBench("SELF JOIN (t JOIN t) - 10K rows", ms, "10K");
    }

    // ============ SUBQUERIES ============

    [Fact]
    public void Bench_SubqueryIn_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t WHERE id IN (SELECT id FROM t WHERE val > 50000);");
            Assert.NotNull(result);
        });
        LogBench("WHERE id IN (SELECT...) - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_SubqueryExists_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t t1 WHERE EXISTS (SELECT 1 FROM t t2 WHERE t2.cat = t1.cat AND t2.val > 50000);");
            Assert.NotNull(result);
        });
        LogBench("WHERE EXISTS (SELECT...) - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_SubqueryScalar_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT id, (SELECT COUNT(*) FROM t t2 WHERE t2.cat = t1.cat) cat_count FROM t t1 LIMIT 100;");
            Assert.Equal(100, rows.Count);
        });
        LogBench("SELECT with scalar subquery (limit 100) - 100K rows", ms, "100K");
    }

    // ============ INSERT/UPDATE/DELETE ============

    [Fact]
    public void Bench_InsertBulk_100K()
    {
        long ms = BestOfMs(1, () =>
        {
            using var conn = DbHelper.OpenMemory();
            DbHelper.Exec(conn, "CREATE TABLE t(id INT PRIMARY KEY, val INT);");
            DbHelper.Exec(conn, "BEGIN");
            for (int i = 0; i < 100000; i++)
            {
                DbHelper.Exec(conn, $"INSERT INTO t VALUES({i}, {i * 7});");
            }
            DbHelper.Exec(conn, "COMMIT");
        });
        LogBench("INSERT 100K rows (individual) - 100K total", ms, "100K");
    }

    [Fact]
    public void Bench_UpdateWhere_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(2, () =>
        {
            DbHelper.Exec(conn, "BEGIN");
            DbHelper.Exec(conn, "UPDATE t SET score = score + 1.0 WHERE cat = 'A';");
            DbHelper.Exec(conn, "COMMIT");
        });
        LogBench("UPDATE SET WHERE cat = 'A' - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_DeleteWhere_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(2, () =>
        {
            DbHelper.Exec(conn, "DELETE FROM t WHERE val > 90000;");
        });
        LogBench("DELETE WHERE val > 90000 - 100K rows", ms, "100K");
    }

    // ============ FILTER CLAUSE ============

    [Fact]
    public void Bench_FilterClause_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FILTER (WHERE score > 50.0) FROM t;");
            Assert.NotNull(result);
        });
        LogBench("SELECT COUNT(*) FILTER (WHERE score > 50) - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_FilterWithGroupBy_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var rows = DbHelper.Query(conn, "SELECT cat, COUNT(*) total, COUNT(*) FILTER (WHERE score > 50) high FROM t GROUP BY cat;");
            Assert.NotEmpty(rows);
        });
        LogBench("GROUP BY with COUNT FILTER - 100K rows", ms, "100K");
    }

    // ============ IN CLAUSE ============

    [Fact]
    public void Bench_InWithSmallList_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t WHERE cat IN ('A', 'B', 'C');");
            Assert.NotNull(result);
        });
        LogBench("WHERE IN ('A','B','C') - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_InWithLargeList_100K()
    {
        using var conn = Seed(100000);
        var sb = new StringBuilder("SELECT COUNT(*) FROM t WHERE id IN (");
        for (int i = 0; i < 500; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(i);
        }
        sb.Append(");");
        string sql = sb.ToString();
        
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, sql);
            Assert.NotNull(result);
        });
        LogBench("WHERE IN (500 values) - 100K rows", ms, "100K");
    }

    // ============ INDEX USAGE ============

    [Fact]
    public void Bench_IndexedLookup_1M()
    {
        using var conn = Seed(1000000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t WHERE id = 500000;");
            Assert.NotNull(result);
        });
        LogBench("INDEX lookup (id = 500000) - 1M rows", ms, "1M");
    }

    [Fact]
    public void Bench_IndexedRange_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM t WHERE val BETWEEN 40000 AND 60000;");
            Assert.NotNull(result);
        });
        LogBench("INDEX range (BETWEEN) - 100K rows", ms, "100K");
    }

    // ============ PARAMETERS ============

    [Fact]
    public void Bench_ParameterizedQuery_100K()
    {
        using var conn = Seed(100000);
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM t WHERE val > ? AND cat = ?";
        cmd.Parameters.Add(new SatsaviParameter { Value = 50000 });
        cmd.Parameters.Add(new SatsaviParameter { Value = "A" });
        
        long ms = BestOfMs(3, () =>
        {
            var result = cmd.ExecuteScalar();
            Assert.NotNull(result);
        });
        LogBench("Parameterized query (WHERE val > ? AND cat = ?) - 100K", ms, "100K");
    }

    // ============ UNION ============

    [Fact]
    public void Bench_UnionAll_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(3, () =>
        {
            var result = DbHelper.Scalar(conn, 
                "SELECT COUNT(*) FROM (SELECT id FROM t WHERE val > 50000 UNION ALL SELECT id FROM t WHERE score < 25.0);");
            Assert.NotNull(result);
        });
        LogBench("UNION ALL query - 100K rows", ms, "100K");
    }

    [Fact]
    public void Bench_UnionDistinct_100K()
    {
        using var conn = Seed(100000);
        long ms = BestOfMs(2, () =>
        {
            var result = DbHelper.Scalar(conn,
                "SELECT COUNT(*) FROM (SELECT cat FROM t WHERE val > 50000 UNION SELECT cat FROM t WHERE score < 25.0);");
            Assert.NotNull(result);
        });
        LogBench("UNION (distinct) query - 100K rows", ms, "100K");
    }
}
