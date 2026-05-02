using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

[Trait("Category", "Performance")]
[Trait("Database", "File")]
public class PerformanceTests_FileBased : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public PerformanceTests_FileBased(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _db = DbHelper.OpenFile(dbPath);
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
    public void OrderByWithLimit_CompareFullSortVsTopK_FileDb()
    {
        DbHelper.Exec(_db, "CREATE TABLE products (id INTEGER PRIMARY KEY, price REAL)");

        var values = string.Join(",", Enumerable.Range(0, 5000)
            .Select(i => $"({i}, {100.0 + (i % 1000)})"));
        DbHelper.Exec(_db, $"INSERT INTO products VALUES {values}");

        _output.WriteLine("\n=== ORDER BY + LIMIT Performance (5K rows, FILE-BASED) ===\n");

        var fullSort = MeasureQuery(_db,
            "SELECT * FROM products ORDER BY price DESC",
            "FULL SORT",
            iterations: 3);
        _output.WriteLine(fullSort.ToString());

        var topK100 = MeasureQuery(_db,
            "SELECT * FROM products ORDER BY price DESC LIMIT 100",
            "TOP-K LIMIT 100",
            iterations: 5);
        _output.WriteLine(topK100.ToString());

        var topK10 = MeasureQuery(_db,
            "SELECT * FROM products ORDER BY price DESC LIMIT 10",
            "TOP-K LIMIT 10",
            iterations: 5);
        _output.WriteLine(topK10.ToString());
    }

    [Fact]
    [Trait("Phase", "3.1")]
    public void UnionAll_StreamingVsMaterialized_FileDb()
    {
        DbHelper.Exec(_db, "CREATE TABLE sales_a (id INTEGER, amount REAL)");
        DbHelper.Exec(_db, "CREATE TABLE sales_b (id INTEGER, amount REAL)");

        var insertA = string.Join(",", Enumerable.Range(0, 2500)
            .Select(i => $"({i}, {50.0 + i})"));
        DbHelper.Exec(_db, $"INSERT INTO sales_a VALUES {insertA}");

        var insertB = string.Join(",", Enumerable.Range(2500, 2500)
            .Select(i => $"({i}, {60.0 + i})"));
        DbHelper.Exec(_db, $"INSERT INTO sales_b VALUES {insertB}");

        _output.WriteLine("\n=== UNION Streaming (5K rows total, FILE-BASED) ===\n");

        var result = MeasureQuery(_db,
            "SELECT amount FROM sales_a UNION SELECT amount FROM sales_b ORDER BY amount",
            "UNION + ORDER BY",
            iterations: 3);
        _output.WriteLine(result.ToString());
    }

    [Fact]
    [Trait("Phase", "General")]
    public void GroupByAggregation_CardinalityImpact_FileDb()
    {
        DbHelper.Exec(_db, "CREATE TABLE events (id INTEGER, category TEXT, amount REAL)");

        var insert = string.Join(",", Enumerable.Range(0, 5000)
            .Select(i => $"({i}, 'cat{i % 100}', {50.0 + (i % 1000)})"));
        DbHelper.Exec(_db, $"INSERT INTO events VALUES {insert}");

        _output.WriteLine("\n=== GROUP BY: Cardinality Impact (5K rows, FILE-BASED) ===\n");

        var lowCard = MeasureQuery(_db,
            "SELECT category, COUNT(*) as cnt FROM events GROUP BY category",
            "Low cardinality (100 groups)",
            iterations: 3);
        _output.WriteLine(lowCard.ToString());

        var highCard = MeasureQuery(_db,
            "SELECT id, COUNT(*) FROM events GROUP BY id",
            "High cardinality (5K groups)",
            iterations: 2);
        _output.WriteLine(highCard.ToString());
    }

    [Fact]
    [Trait("Phase", "3.4")]
    public void IndexUtilization_FileDb()
    {
        DbHelper.Exec(_db, "CREATE TABLE products_idx (id INTEGER PRIMARY KEY, category TEXT, price REAL)");
        DbHelper.Exec(_db, "CREATE INDEX idx_category ON products_idx(category)");

        var insert = string.Join(",", Enumerable.Range(0, 5000)
            .Select(i => $"({i}, 'cat{i % 50}', {50.0 + (i % 200)})"));
        DbHelper.Exec(_db, $"INSERT INTO products_idx VALUES {insert}");

        _output.WriteLine("\n=== Index Utilization (5K rows, FILE-BASED) ===\n");

        var indexLookup = MeasureQuery(_db,
            "SELECT * FROM products_idx WHERE category = 'cat10'",
            "Index lookup (category)",
            iterations: 3);
        _output.WriteLine(indexLookup.ToString());

        var rangeQuery = MeasureQuery(_db,
            "SELECT * FROM products_idx WHERE price > 100 AND price < 150",
            "Range query",
            iterations: 3);
        _output.WriteLine(rangeQuery.ToString());
    }

    public void Dispose()
    {
        try { _db?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }
}
