using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

public sealed class Phase1OptimizationMeasurement : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly SatsaviConnection _connection;

    public Phase1OptimizationMeasurement(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Opt_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _connection = DbHelper.OpenFile(Path.Combine(_tempDir, "opt.db"));
    }

    public void Dispose()
    {
        try { _connection.Dispose(); }
        catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Measure_Phase1_GroupByPerformance()
    {
        _output.WriteLine("\n╔════════════════════════════════════════════════════════════════╗");
        _output.WriteLine("║  OPTIMIZATION 1.1: DJB2 Hash (GROUP BY with Strings)           ║");
        _output.WriteLine("╚════════════════════════════════════════════════════════════════╝");

        // Create test data: 10K products with string categories
        DbHelper.Exec(_connection, @"
            CREATE TABLE test_products (
                id INTEGER PRIMARY KEY,
                name TEXT,
                category TEXT,
                price REAL
            )
        ");

        using var profiler = PerformanceProfiler.Start("GROUP BY 10K rows, 50 categories");
        {
            DbHelper.Exec(_connection, "BEGIN");
            for (int i = 1; i <= 10000; i++)
            {
                int catId = (i % 50) + 1;
                DbHelper.Exec(_connection, $@"
                    INSERT INTO test_products VALUES (
                        {i}, 
                        'Product_{i}', 
                        'Cat_{catId:D2}', 
                        {10.0 + i * 0.01}
                    )
                ");
            }
            DbHelper.Exec(_connection, "COMMIT");
        }

        var rows = DbHelper.Query(_connection, @"
            SELECT category, COUNT(*) as cnt, AVG(price) as avg_price, SUM(price) as total
            FROM test_products
            GROUP BY category
            ORDER BY cnt DESC
        ");

        var metrics = profiler.Stop(rows.Count);
        _output.WriteLine(metrics.ToString());
        _output.WriteLine($"Groups returned: {rows.Count}");
        Assert.Equal(50, rows.Count);
    }

    [Fact]
    public void Measure_Phase1_OrderByPerformance()
    {
        _output.WriteLine("\n╔════════════════════════════════════════════════════════════════╗");
        _output.WriteLine("║  OPTIMIZATION 1.2: Remove Bounds Checking (ORDER BY Large)     ║");
        _output.WriteLine("╚════════════════════════════════════════════════════════════════╝");

        DbHelper.Exec(_connection, @"
            CREATE TABLE order_test (
                id INTEGER PRIMARY KEY,
                value1 REAL,
                value2 INTEGER,
                value3 TEXT
            )
        ");

        using var profiler = PerformanceProfiler.Start("ORDER BY 100K rows, multi-column");
        {
            DbHelper.Exec(_connection, "BEGIN");
            for (int i = 1; i <= 100000; i++)
            {
                DbHelper.Exec(_connection, $@"
                    INSERT INTO order_test VALUES (
                        {i},
                        {Math.Sin(i * 0.01)},
                        {i % 1000},
                        'Val_{i % 500}'
                    )
                ");
            }
            DbHelper.Exec(_connection, "COMMIT");
        }

        var rows = DbHelper.Query(_connection, @"
            SELECT id, value1, value2 FROM order_test
            ORDER BY value2 DESC, value1 ASC
            LIMIT 1000
        ");

        var metrics = profiler.Stop(rows.Count);
        _output.WriteLine(metrics.ToString());
        Assert.Equal(1000, rows.Count);
    }

    [Fact]
    public void Measure_Phase1_JoinPerformance()
    {
        _output.WriteLine("\n╔════════════════════════════════════════════════════════════════╗");
        _output.WriteLine("║  OPTIMIZATION 1.3: Remove Modulo (Hash Join Build)             ║");
        _output.WriteLine("╚════════════════════════════════════════════════════════════════╝");

        DbHelper.Exec(_connection, @"
            CREATE TABLE customers (
                id INTEGER PRIMARY KEY,
                name TEXT,
                region TEXT
            )
        ");

        DbHelper.Exec(_connection, @"
            CREATE TABLE orders (
                id INTEGER PRIMARY KEY,
                customer_id INTEGER,
                total REAL
            )
        ");

        using var profiler = PerformanceProfiler.Start("3-way JOIN, 50K rows");
        var random = new Random(42);
        {
            // Insert customers
            DbHelper.Exec(_connection, "BEGIN");
            for (int i = 1; i <= 500; i++)
            {
                DbHelper.Exec(_connection, $@"
                    INSERT INTO customers VALUES ({i}, 'Cust_{i}', 'Region_{i % 10}')
                ");
            }

            // Insert orders
            for (int i = 1; i <= 50000; i++)
            {
                int custId = (i % 500) + 1;
                double total = random.NextDouble() * 1000;
                DbHelper.Exec(_connection, $@"
                    INSERT INTO orders VALUES ({i}, {custId}, {total})
                ");
            }
            DbHelper.Exec(_connection, "COMMIT");
        }

        var rows = DbHelper.Query(_connection, @"
            SELECT c.region, COUNT(*) as order_count, SUM(o.total) as total_sales
            FROM customers c
            JOIN orders o ON c.id = o.customer_id
            GROUP BY c.region
            ORDER BY total_sales DESC
        ");

        var metrics = profiler.Stop(rows.Count);
        _output.WriteLine(metrics.ToString());
        _output.WriteLine($"Groups returned: {rows.Count}");
        Assert.Equal(10, rows.Count); // customers have 10 regions (i % 10)
    }
}
