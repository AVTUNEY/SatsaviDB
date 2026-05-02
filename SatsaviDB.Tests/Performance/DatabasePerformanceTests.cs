using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

public sealed class DatabasePerformanceTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly SatsaviConnection _connection;

    private static readonly int RowCount = ReadPositiveInt("SATSAVI_PERF_ROWS", 2_000);
    private static readonly int Iterations = ReadPositiveInt("SATSAVI_PERF_ITERATIONS", 3);

    public DatabasePerformanceTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Perf_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _connection = DbHelper.OpenFile(Path.Combine(_tempDir, "perf.db"));
    }

    public void Dispose()
    {
        try { _connection.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Measure_ReadQueryProfiles()
    {
        CreateProductData();

        MeasureQuery("count-all", "SELECT COUNT(*) FROM products", expectedRows: 1);
        MeasureQuery("indexed-equality", "SELECT id, name, price FROM products WHERE category = 'Cat_10'");
        MeasureQuery("indexed-range-order-limit", "SELECT id, name, price FROM products WHERE price BETWEEN 20 AND 70 ORDER BY price DESC LIMIT 100");
        MeasureQuery("scan-filter", "SELECT id, stock FROM products WHERE stock = 500");
        MeasureQuery("top-k-order", "SELECT id, price FROM products ORDER BY price DESC LIMIT 50", expectedRows: Math.Min(50, RowCount));
        MeasureQuery("group-by-category", "SELECT category, COUNT(*) FROM products GROUP BY category", expectedRows: Math.Min(50, RowCount));
        MeasureQuery("complex-where-order", "SELECT * FROM products WHERE category = 'Cat_10' AND price > 30 AND stock < 800 ORDER BY price");
    }

    [Fact]
    public void Measure_WriteAndJoinProfiles()
    {
        MeasureSetup("schema-and-products", CreateProductData);
        MeasureSetup("customers-and-orders", CreateCustomerOrderData);

        MeasureQuery("join-aggregate", @"
            SELECT customers.region, COUNT(*), SUM(orders.total)
            FROM customers
            JOIN orders ON orders.customer_id = customers.id
            GROUP BY customers.region
            ORDER BY customers.region", expectedRows: 10);

        MeasureMutation("indexed-update", "UPDATE products SET stock = stock + 1 WHERE category = 'Cat_10'");
        MeasureMutation("indexed-delete", "DELETE FROM orders WHERE customer_id = 1");
    }

    private void CreateProductData()
    {
        DbHelper.Exec(_connection, "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT, price REAL, category TEXT, stock INTEGER)");
        DbHelper.Exec(_connection, "CREATE INDEX idx_products_category ON products(category)");
        DbHelper.Exec(_connection, "CREATE INDEX idx_products_price ON products(price)");

        DbHelper.Exec(_connection, "BEGIN");
        for (int id = 1; id <= RowCount; id++)
        {
            var price = 10.0 + (id % 200) * 0.25;
            DbHelper.Exec(_connection, $"INSERT INTO products VALUES ({id}, 'Product_{id}', {price}, 'Cat_{id % 50}', {id % 1000})");
        }
        DbHelper.Exec(_connection, "COMMIT");
    }

    private void CreateCustomerOrderData()
    {
        var customerCount = Math.Max(100, RowCount / 10);
        var orderCount = Math.Max(500, RowCount);

        DbHelper.Exec(_connection, "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT, region TEXT)");
        DbHelper.Exec(_connection, "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER, total REAL)");
        DbHelper.Exec(_connection, "CREATE INDEX idx_orders_customer ON orders(customer_id)");

        DbHelper.Exec(_connection, "BEGIN");
        for (int id = 1; id <= customerCount; id++)
            DbHelper.Exec(_connection, $"INSERT INTO customers VALUES ({id}, 'Customer_{id}', 'Region_{id % 10}')");

        for (int id = 1; id <= orderCount; id++)
        {
            var customerId = (id % customerCount) + 1;
            var total = 15.0 + (id % 250) * 1.25;
            DbHelper.Exec(_connection, $"INSERT INTO orders VALUES ({id}, {customerId}, {total})");
        }
        DbHelper.Exec(_connection, "COMMIT");
    }

    private void MeasureSetup(string name, Action setup)
    {
        var before = SnapshotGc();
        var stopwatch = Stopwatch.StartNew();
        setup();
        stopwatch.Stop();
        var after = SnapshotGc();

        _output.WriteLine($"{name}: setup {stopwatch.ElapsedMilliseconds} ms | alloc {FormatKb(after.AllocatedBytes - before.AllocatedBytes)} | gen0 {after.Gen0 - before.Gen0}");
    }

    private void MeasureMutation(string name, string sql)
    {
        var before = SnapshotGc();
        var stopwatch = Stopwatch.StartNew();
        DbHelper.Exec(_connection, sql);
        stopwatch.Stop();
        var after = SnapshotGc();

        _output.WriteLine($"{name}: mutation {stopwatch.ElapsedMilliseconds} ms | alloc {FormatKb(after.AllocatedBytes - before.AllocatedBytes)} | gen0 {after.Gen0 - before.Gen0}");
    }

    private void MeasureQuery(string name, string sql, int? expectedRows = null)
    {
        DbHelper.Query(_connection, sql);

        var runs = new List<QueryRun>(Iterations);
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            ForceCollection();
            var before = SnapshotGc();
            var stopwatch = Stopwatch.StartNew();
            var rows = DbHelper.Query(_connection, sql);
            stopwatch.Stop();
            var after = SnapshotGc();

            if (expectedRows.HasValue)
                Assert.Equal(expectedRows.Value, rows.Count);
            else
                Assert.True(rows.Count >= 0);

            runs.Add(new QueryRun(
                stopwatch.Elapsed.TotalMilliseconds,
                rows.Count,
                Math.Max(0, after.AllocatedBytes - before.AllocatedBytes),
                after.Gen0 - before.Gen0));
        }

        var rowCount = runs[^1].Rows;
        _output.WriteLine(
            $"{name}: rows {rowCount} | min/avg/max {runs.Min(x => x.ElapsedMs):N2}/{runs.Average(x => x.ElapsedMs):N2}/{runs.Max(x => x.ElapsedMs):N2} ms | alloc/op {FormatKb((long)runs.Average(x => x.AllocatedBytes))} | gen0/op {runs.Average(x => x.Gen0):N1}");
    }

    private static GcSnapshot SnapshotGc() =>
        new(GC.GetAllocatedBytesForCurrentThread(), GC.CollectionCount(0));

    private static void ForceCollection()
    {
        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);
    }

    private static int ReadPositiveInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var value) && value > 0 ? value : fallback;

    private static string FormatKb(long bytes) => $"{bytes / 1024.0:N1} KB";

    private readonly record struct QueryRun(double ElapsedMs, int Rows, long AllocatedBytes, int Gen0);
    private readonly record struct GcSnapshot(long AllocatedBytes, int Gen0);
}
