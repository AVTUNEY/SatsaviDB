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

    [Fact]
    public void Measure_InsertPathProfiles()
    {
        var insertCount = Math.Min(RowCount, 2_000);

        DbHelper.Exec(_connection, "CREATE TABLE literal_insert (id INTEGER PRIMARY KEY, name TEXT, price REAL)");
        MeasureSetup($"literal-inserts-{insertCount}", () =>
        {
            DbHelper.Exec(_connection, "BEGIN");
            for (int id = 1; id <= insertCount; id++)
                DbHelper.Exec(_connection, $"INSERT INTO literal_insert VALUES ({id}, 'Product_{id}', {10.0 + id * 0.01})");
            DbHelper.Exec(_connection, "COMMIT");
        });
        Assert.Equal(insertCount.ToString(), DbHelper.Scalar(_connection, "SELECT COUNT(*) FROM literal_insert"));

        DbHelper.Exec(_connection, "CREATE TABLE prepared_insert (id INTEGER PRIMARY KEY, name TEXT, price REAL)");
        using var command = _connection.CreateCommand();
        command.CommandText = "INSERT INTO prepared_insert VALUES (?1, ?2, ?3)";
        var idParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var nameParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var priceParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        command.Prepare();

        MeasureSetup($"prepared-inserts-{insertCount}", () =>
        {
            DbHelper.Exec(_connection, "BEGIN");
            for (int id = 1; id <= insertCount; id++)
            {
                idParam.SetInt64(id);
                nameParam.SetText($"Product_{id}");
                priceParam.SetDouble(10.0 + id * 0.01);
                command.ExecuteNonQuery();
            }
            DbHelper.Exec(_connection, "COMMIT");
        });
        Assert.Equal(insertCount.ToString(), DbHelper.Scalar(_connection, "SELECT COUNT(*) FROM prepared_insert"));
    }

    [Fact]
    public void Measure_ResultMaterializationProfiles()
    {
        CreateProductData();
        const string sql = "SELECT id, name, price FROM products WHERE price BETWEEN 20 AND 70 ORDER BY price DESC LIMIT 100";

        MeasureQuery("helper-query-materialized-strings", sql, expectedRows: 100);
        MeasureReaderLoop("reader-loop-values-only", sql, expectedRows: 100);
    }

    private void CreateProductData()
    {
        DbHelper.Exec(_connection, "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT, price REAL, category TEXT, stock INTEGER)");
        DbHelper.Exec(_connection, "CREATE INDEX idx_products_category ON products(category)");
        DbHelper.Exec(_connection, "CREATE INDEX idx_products_price ON products(price)");

        using var command = _connection.CreateCommand();
        command.CommandText = "INSERT INTO products VALUES (?1, ?2, ?3, ?4, ?5)";
        var idParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var nameParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var priceParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        var categoryParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
        var stockParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 5 });
        command.Prepare();

        DbHelper.Exec(_connection, "BEGIN");
        for (int id = 1; id <= RowCount; id++)
        {
            var price = 10.0 + (id % 200) * 0.25;
            idParam.SetInt64(id);
            nameParam.SetText($"Product_{id}");
            priceParam.SetDouble(price);
            categoryParam.SetText($"Cat_{id % 50}");
            stockParam.SetInt64(id % 1000);
            command.ExecuteNonQuery();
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

        using var customerCommand = _connection.CreateCommand();
        customerCommand.CommandText = "INSERT INTO customers VALUES (?1, ?2, ?3)";
        var customerIdParam = customerCommand.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var customerNameParam = customerCommand.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var customerRegionParam = customerCommand.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        customerCommand.Prepare();

        using var orderCommand = _connection.CreateCommand();
        orderCommand.CommandText = "INSERT INTO orders VALUES (?1, ?2, ?3)";
        var orderIdParam = orderCommand.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var orderCustomerIdParam = orderCommand.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var orderTotalParam = orderCommand.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        orderCommand.Prepare();

        DbHelper.Exec(_connection, "BEGIN");
        for (int id = 1; id <= customerCount; id++)
        {
            customerIdParam.SetInt64(id);
            customerNameParam.SetText($"Customer_{id}");
            customerRegionParam.SetText($"Region_{id % 10}");
            customerCommand.ExecuteNonQuery();
        }

        for (int id = 1; id <= orderCount; id++)
        {
            var customerId = (id % customerCount) + 1;
            var total = 15.0 + (id % 250) * 1.25;
            orderIdParam.SetInt64(id);
            orderCustomerIdParam.SetInt64(customerId);
            orderTotalParam.SetDouble(total);
            orderCommand.ExecuteNonQuery();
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

    private void MeasureReaderLoop(string name, string sql, int? expectedRows = null)
    {
        CountRowsWithReader(sql);

        var runs = new List<QueryRun>(Iterations);
        for (int iteration = 0; iteration < Iterations; iteration++)
        {
            ForceCollection();
            var before = SnapshotGc();
            var stopwatch = Stopwatch.StartNew();
            var rows = CountRowsWithReader(sql);
            stopwatch.Stop();
            var after = SnapshotGc();

            if (expectedRows.HasValue)
                Assert.Equal(expectedRows.Value, rows);
            else
                Assert.True(rows >= 0);

            runs.Add(new QueryRun(
                stopwatch.Elapsed.TotalMilliseconds,
                rows,
                Math.Max(0, after.AllocatedBytes - before.AllocatedBytes),
                after.Gen0 - before.Gen0));
        }

        _output.WriteLine(
            $"{name}: rows {runs[^1].Rows} | min/avg/max {runs.Min(x => x.ElapsedMs):N2}/{runs.Average(x => x.ElapsedMs):N2}/{runs.Max(x => x.ElapsedMs):N2} ms | alloc/op {FormatKb((long)runs.Average(x => x.AllocatedBytes))} | gen0/op {runs.Average(x => x.Gen0):N1}");
    }

    private int CountRowsWithReader(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = 0;
        while (reader.Read())
        {
            for (var column = 0; column < reader.FieldCount; column++)
                _ = reader.GetValue(column);
            rows++;
        }
        return rows;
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
