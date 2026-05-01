using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

[Trait("Category", "Performance")]
public class PerformanceTests
{
    private readonly ITestOutputHelper _output;

    public PerformanceTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private PerformanceResult MeasureQuery(
        SatsaviConnection db,
        string sql,
        string description,
        int iterations = 1)
    {
        var result = new PerformanceResult { Description = description };

        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = sql;
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) { }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var sw = Stopwatch.StartNew();
        var initialMemory = GC.GetTotalMemory(false);

        for (int i = 0; i < iterations; i++)
        {
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = sql;
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) { }
            }
        }

        sw.Stop();
        var finalMemory = GC.GetTotalMemory(false);

        result.ElapsedMs = sw.ElapsedMilliseconds;
        result.AllocatedBytes = Math.Max(0, finalMemory - initialMemory);
        result.IterationCount = iterations;
        result.TimePerIterationMs = (double)result.ElapsedMs / iterations;

        return result;
    }

    [Fact]
    [Trait("Phase", "3.2c")]
    public void OrderByWithLimit_CompareFullSortVsTopK()
    {
        using (var db = DbHelper.OpenMemory())
        {
            DbHelper.Exec(db, "CREATE TABLE products (id INTEGER PRIMARY KEY, price REAL)");

            var values = string.Join(",", Enumerable.Range(0, 5000)
                .Select(i => $"({i}, {100.0 + (i % 1000)})"));
            DbHelper.Exec(db, $"INSERT INTO products VALUES {values}");

            _output.WriteLine("\n=== ORDER BY + LIMIT Performance (5K rows) ===\n");

            var fullSort = MeasureQuery(db,
                "SELECT * FROM products ORDER BY price DESC",
                "FULL SORT",
                iterations: 3);
            _output.WriteLine(fullSort.ToString());

            var topK100 = MeasureQuery(db,
                "SELECT * FROM products ORDER BY price DESC LIMIT 100",
                "TOP-K LIMIT 100",
                iterations: 5);
            _output.WriteLine(topK100.ToString());

            var topK10 = MeasureQuery(db,
                "SELECT * FROM products ORDER BY price DESC LIMIT 10",
                "TOP-K LIMIT 10",
                iterations: 5);
            _output.WriteLine(topK10.ToString());
        }
    }

    [Fact]
    [Trait("Phase", "3.1")]
    public void UnionAll_StreamingVsMaterialized()
    {
        using (var db = DbHelper.OpenMemory())
        {
            DbHelper.Exec(db, "CREATE TABLE sales_a (id INTEGER, amount REAL)");
            DbHelper.Exec(db, "CREATE TABLE sales_b (id INTEGER, amount REAL)");

            var insertA = string.Join(",", Enumerable.Range(0, 2500)
                .Select(i => $"({i}, {50.0 + i})"));
            DbHelper.Exec(db, $"INSERT INTO sales_a VALUES {insertA}");

            var insertB = string.Join(",", Enumerable.Range(2500, 2500)
                .Select(i => $"({i}, {60.0 + i})"));
            DbHelper.Exec(db, $"INSERT INTO sales_b VALUES {insertB}");

            _output.WriteLine("\n=== UNION Streaming (5K rows total) ===\n");

            var result = MeasureQuery(db,
                "SELECT amount FROM sales_a UNION SELECT amount FROM sales_b ORDER BY amount",
                "UNION + ORDER BY",
                iterations: 3);
            _output.WriteLine(result.ToString());
        }
    }

    [Fact]
    [Trait("Phase", "General")]
    public void GroupByAggregation_CardinalityImpact()
    {
        using (var db = DbHelper.OpenMemory())
        {
            DbHelper.Exec(db, "CREATE TABLE events (id INTEGER, category TEXT, amount REAL)");

            var insert = string.Join(",", Enumerable.Range(0, 5000)
                .Select(i => $"({i}, 'cat{i % 100}', {50.0 + (i % 1000)})"));
            DbHelper.Exec(db, $"INSERT INTO events VALUES {insert}");

            _output.WriteLine("\n=== GROUP BY: Cardinality Impact (5K rows) ===\n");

            var lowCard = MeasureQuery(db,
                "SELECT category, COUNT(*) as cnt FROM events GROUP BY category",
                "Low cardinality (100 groups)",
                iterations: 3);
            _output.WriteLine(lowCard.ToString());

            var highCard = MeasureQuery(db,
                "SELECT id, COUNT(*) FROM events GROUP BY id",
                "High cardinality (5K groups)",
                iterations: 2);
            _output.WriteLine(highCard.ToString());
        }
    }

    [Fact]
    [Trait("Phase", "General")]
    public void DistinctVsGroupBy_Performance()
    {
        using (var db = DbHelper.OpenMemory())
        {
            DbHelper.Exec(db, "CREATE TABLE types (id INTEGER, type_name TEXT)");

            var insert = string.Join(",", Enumerable.Range(0, 5000)
                .Select(i => $"({i}, 'type{i % 500}')"));
            DbHelper.Exec(db, $"INSERT INTO types VALUES {insert}");

            _output.WriteLine("\n=== DISTINCT vs GROUP BY (5K rows, 500 distinct) ===\n");

            var distinct = MeasureQuery(db,
                "SELECT DISTINCT type_name FROM types ORDER BY type_name",
                "DISTINCT",
                iterations: 5);
            _output.WriteLine(distinct.ToString());

            var groupBy = MeasureQuery(db,
                "SELECT type_name FROM types GROUP BY type_name ORDER BY type_name",
                "GROUP BY",
                iterations: 5);
            _output.WriteLine(groupBy.ToString());
        }
    }

    [Fact]
    [Trait("Phase", "General")]
    public void SortedQueryBaselines()
    {
        using (var db = DbHelper.OpenMemory())
        {
            DbHelper.Exec(db, "CREATE TABLE baseline (id INTEGER, val1 REAL, val2 REAL)");

            var insert = string.Join(",", Enumerable.Range(0, 3000)
                .Select(i => $"({i}, {100.0 + i}, {50.0 + (i * 0.5)})"));
            DbHelper.Exec(db, $"INSERT INTO baseline VALUES {insert}");

            _output.WriteLine("\n=== Sort Query Baselines (3K rows) ===\n");

            var q1 = MeasureQuery(db,
                "SELECT * FROM baseline ORDER BY val1 DESC LIMIT 100",
                "ORDER BY + LIMIT 100",
                iterations: 3);
            _output.WriteLine(q1.ToString());

            var q2 = MeasureQuery(db,
                "SELECT * FROM baseline WHERE val2 > 1000 ORDER BY val1 LIMIT 50",
                "WHERE + ORDER BY + LIMIT",
                iterations: 3);
            _output.WriteLine(q2.ToString());

            var q3 = MeasureQuery(db,
                "SELECT DISTINCT id % 100 FROM baseline ORDER BY id",
                "DISTINCT + ORDER BY",
                iterations: 3);
            _output.WriteLine(q3.ToString());
        }
    }
}

public class PerformanceResult
{
    public string Description { get; set; } = "";
    public long ElapsedMs { get; set; }
    public long AllocatedBytes { get; set; }
    public int IterationCount { get; set; }
    public double TimePerIterationMs { get; set; }

    public override string ToString()
    {
        var allocMb = AllocatedBytes / 1_000_000.0;
        var allocKb = (AllocatedBytes / 1_000.0) % 1000;
        
        var allocStr = AllocatedBytes > 1_000_000
            ? $"{allocMb:F2}MB"
            : $"{allocKb:F2}KB";

        return $"  {Description,-40} | {TimePerIterationMs,7:F2}ms | {allocStr,10}";
    }
}
