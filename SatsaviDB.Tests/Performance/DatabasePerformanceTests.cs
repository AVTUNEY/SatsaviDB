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

    [Fact]
    public void Measure_ComplexJoinProfiles()
    {
        _output.WriteLine("=== Complex Multi-Table Joins (Big Data) ===");
        CreateLargeProductData();
        CreateLargeOrderData();
        CreateCustomerData();

        // 3-table join with aggregation
        MeasureQuery("3way-join-aggregate", @"
            SELECT c.region, p.category, COUNT(*) as order_count, SUM(o.total) as total_sales
            FROM customers c
            JOIN orders o ON c.id = o.customer_id
            JOIN products p ON o.product_id = p.id
            WHERE o.total > 50
            GROUP BY c.region, p.category
            ORDER BY total_sales DESC", expectedRows: null);

        // Self-join for product comparison
        MeasureQuery("self-join-products", @"
            SELECT p1.id as product_id1, p2.id as product_id2, p1.category
            FROM products p1
            JOIN products p2 ON p1.category = p2.category AND p1.id < p2.id
            WHERE p1.price BETWEEN 20 AND 80 AND p2.price BETWEEN 20 AND 80
            LIMIT 1000", expectedRows: 1000);

        // Left join with null handling
        MeasureQuery("left-join-aggregation", @"
            SELECT p.id, p.name, COUNT(o.id) as order_count, AVG(o.total) as avg_order
            FROM products p
            LEFT JOIN orders o ON p.id = o.product_id
            GROUP BY p.id
            HAVING COUNT(o.id) > 0
            ORDER BY order_count DESC
            LIMIT 500", expectedRows: null);

        // Cartesian product (dangerous but revealing) - intentionally small subset
        MeasureQuery("cartesian-limited", @"
            SELECT p.category, c.region
            FROM (SELECT DISTINCT category FROM products LIMIT 50) p
            CROSS JOIN (SELECT DISTINCT region FROM customers LIMIT 10) c
            ORDER BY p.category, c.region", expectedRows: 500);
    }

    [Fact]
    public void Measure_AggregationProfiles()
    {
        _output.WriteLine("=== Aggregations at Scale (Big Data) ===");
        CreateLargeProductData();
        CreateLargeOrderData();

        // GROUP BY with many groups
        MeasureQuery("group-many-categories", @"
            SELECT category, COUNT(*) as count, AVG(price) as avg_price, MAX(price) as max_price
            FROM products
            GROUP BY category
            ORDER BY count DESC", expectedRows: Math.Min(50, Math.Max(10, RowCount / 1000)));

        // GROUP BY with HAVING filter
        MeasureQuery("group-having-filter", @"
            SELECT category, COUNT(*) as count
            FROM products
            GROUP BY category
            HAVING COUNT(*) > 100
            ORDER BY count DESC", expectedRows: null);

        // Multi-column GROUP BY
        MeasureQuery("group-multi-column", @"
            SELECT category, stock % 100 as stock_bucket, COUNT(*) as count, SUM(price) as total_price
            FROM products
            GROUP BY category, stock % 100
            ORDER BY category, stock_bucket", expectedRows: null);

        // Aggregation without GROUP BY (full scan)
        MeasureQuery("aggregate-full-table", @"
            SELECT COUNT(*) as total_products, AVG(price) as avg_price, MAX(price) as max_price, MIN(price) as min_price
            FROM products", expectedRows: 1);

        // Multiple aggregates on ordered result
        MeasureQuery("aggregate-ordered", @"
            SELECT category, COUNT(*) as cnt, SUM(stock) as total_stock, AVG(price) as avg_price
            FROM products
            GROUP BY category
            ORDER BY cnt DESC, avg_price DESC
            LIMIT 100", expectedRows: null);
    }

    [Fact]
    public void Measure_SortingIndexingProfiles()
    {
        _output.WriteLine("=== Sorting & Indexing Strategies (Big Data) ===");
        CreateLargeProductData();
        CreateLargeOrderData();

        // Indexed column sort
        MeasureQuery("sort-indexed-price", @"
            SELECT id, name, price FROM products
            WHERE price > 30
            ORDER BY price DESC
            LIMIT 1000", expectedRows: 1000);

        // Multi-column sort
        MeasureQuery("sort-multi-column", @"
            SELECT id, category, price, stock FROM products
            ORDER BY category ASC, price DESC
            LIMIT 5000", expectedRows: 5000);

        // Sort non-indexed column (forces sorter)
        MeasureQuery("sort-non-indexed-name", @"
            SELECT id, name, price FROM products
            ORDER BY name ASC
            LIMIT 2000", expectedRows: 2000);

        // Sort DESC on indexed column
        MeasureQuery("sort-desc-indexed", @"
            SELECT id, price FROM products
            ORDER BY price DESC
            LIMIT 500", expectedRows: 500);

        // Complex sort with expressions
        MeasureQuery("sort-computed-expression", @"
            SELECT id, category, price, stock FROM products
            ORDER BY (price * stock) DESC
            LIMIT 1000", expectedRows: 1000);

        // TOP-K without ORDER BY on all rows
        MeasureQuery("top-k-limit", @"
            SELECT id, price FROM products
            WHERE category IN ('Cat_10', 'Cat_20', 'Cat_30')
            ORDER BY price DESC
            LIMIT 100", expectedRows: 100);
    }

    [Fact]
    public void Measure_SubqueryProfiles()
    {
        _output.WriteLine("=== Subqueries & Derived Tables (Big Data) ===");
        CreateLargeProductData();
        CreateLargeOrderData();
        CreateCustomerData();

        // Correlated subquery - risky at scale
        MeasureQuery("correlated-subquery", @"
            SELECT p.id, p.name, p.price,
                   (SELECT COUNT(*) FROM orders WHERE product_id = p.id) as order_count
            FROM products p
            WHERE p.price > 40
            LIMIT 500", expectedRows: 500);

        // IN clause with subquery
        MeasureQuery("in-subquery", @"
            SELECT id, name, price FROM products
            WHERE category IN (SELECT DISTINCT category FROM products WHERE price > 60)
            LIMIT 1000", expectedRows: 1000);

        // Derived table with aggregation
        MeasureQuery("derived-table-aggregate", @"
            SELECT category, avg_price, product_count
            FROM (SELECT category, AVG(price) as avg_price, COUNT(*) as product_count
                  FROM products GROUP BY category) sub
            WHERE product_count > 50
            ORDER BY avg_price DESC", expectedRows: null);

        // Derived table join
        MeasureQuery("derived-join", @"
            SELECT c.id, c.region, s.order_total
            FROM customers c
            JOIN (SELECT customer_id, SUM(total) as order_total FROM orders GROUP BY customer_id) s
                 ON c.id = s.customer_id
            WHERE s.order_total > 1000
            LIMIT 500", expectedRows: null);

        // NOT IN subquery
        MeasureQuery("not-in-subquery", @"
            SELECT id, name FROM products
            WHERE category NOT IN (SELECT DISTINCT category FROM products WHERE price < 20)
            LIMIT 1000", expectedRows: null);
    }

    [Fact]
    public void Measure_FullTableScanProfiles()
    {
        _output.WriteLine("=== Full Table Scan vs Selectivity (Big Data) ===");
        CreateLargeProductData();

        // Very selective query (should use index)
        MeasureQuery("high-selectivity-indexed", @"
            SELECT id, name FROM products
            WHERE category = 'Cat_42'
            LIMIT 100", expectedRows: 100);

        // Low selectivity query (full scan may be better)
        MeasureQuery("low-selectivity-scan", @"
            SELECT id, price FROM products
            WHERE price > 20
            LIMIT 1000", expectedRows: 1000);

        // Full table scan with filter
        MeasureQuery("full-scan-complex-filter", @"
            SELECT id, name, price, stock FROM products
            WHERE (category = 'Cat_10' OR category = 'Cat_20' OR category = 'Cat_30')
              AND price > 30 AND stock < 800
            LIMIT 2000", expectedRows: 2000);

        // COUNT(*) full scan
        MeasureQuery("count-full-table", @"
            SELECT COUNT(*) FROM products WHERE stock > 100", expectedRows: 1);

        // Scan with arithmetic predicate
        MeasureQuery("scan-arithmetic-predicate", @"
            SELECT id FROM products
            WHERE (stock * 2) > 1000
            LIMIT 1000", expectedRows: 1000);
    }

    [Fact]
    public void Measure_TransactionProfiles()
    {
        _output.WriteLine("=== Transaction Patterns (Big Data) ===");

        // Setup test tables
        DbHelper.Exec(_connection, "CREATE TABLE transaction_log (id INTEGER PRIMARY KEY, amount REAL, description TEXT)");
        DbHelper.Exec(_connection, "CREATE TABLE accounts (id INTEGER PRIMARY KEY, balance REAL)");

        var setupCount = Math.Min(1000, RowCount);
        MeasureSetup("transaction-setup", () =>
        {
            DbHelper.Exec(_connection, "BEGIN");
            using var command = _connection.CreateCommand();
            command.CommandText = "INSERT INTO accounts VALUES (?1, ?2)";
            var idParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
            var balanceParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
            command.Prepare();

            for (int i = 1; i <= setupCount; i++)
            {
                idParam.SetInt64(i);
                balanceParam.SetDouble(1000.0 + i);
                command.ExecuteNonQuery();
            }
            DbHelper.Exec(_connection, "COMMIT");
        });

        // Large batch transaction
        MeasureMutation("large-batch-insert-txn", $@"
            BEGIN;
            INSERT INTO transaction_log SELECT id, {12.50}, 'batch_' || id FROM accounts;
            COMMIT;");

        // Rollback performance
        MeasureMutation("large-rollback", $@"
            BEGIN;
            INSERT INTO transaction_log SELECT id, {-5.00}, 'rollback_' || id FROM accounts;
            ROLLBACK;");

        // Nested-like pattern (multiple commits)
        MeasureSetup("multiple-small-commits", () =>
        {
            for (int batch = 0; batch < 10; batch++)
            {
                DbHelper.Exec(_connection, "BEGIN");
                using var cmd = _connection.CreateCommand();
                cmd.CommandText = "INSERT INTO transaction_log VALUES (?1, ?2, ?3)";
                var idParam = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                var amountParam = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                var descParam = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
                cmd.Prepare();

                for (int i = 0; i < 100; i++)
                {
                    idParam.SetInt64(batch * 1000 + i);
                    amountParam.SetDouble(10.0 + i);
                    descParam.SetText($"batch_{batch}_{i}");
                    cmd.ExecuteNonQuery();
                }
                DbHelper.Exec(_connection, "COMMIT");
            }
        });
    }

    [Fact]
    public void Measure_LargeResultSetProfiles()
    {
        _output.WriteLine("=== Large Result Set Materialization (Big Data) ===");
        CreateLargeProductData();

        // Large result set materialization
        const string largeSql = "SELECT id, name, price, category, stock FROM products ORDER BY id";
        MeasureQuery("materialize-all-rows", largeSql, expectedRows: null);
        MeasureReaderLoop("reader-stream-all-rows", largeSql, expectedRows: null);

        // Large result with projection
        const string projectionSql = "SELECT id, category, price FROM products WHERE price > 25 ORDER BY price";
        MeasureQuery("materialize-projected-rows", projectionSql, expectedRows: null);
        MeasureReaderLoop("reader-stream-projected-rows", projectionSql, expectedRows: null);

        // Result set with computed columns
        const string computedSql = "SELECT id, name, price * 1.1 as marked_up_price, stock FROM products ORDER BY id LIMIT 10000";
        MeasureQuery("materialize-computed-cols", computedSql, expectedRows: 10000);

        // Pagination pattern
        MeasureSetup("pagination-simulation", () =>
        {
            for (int page = 0; page < 5; page++)
            {
                var offset = page * 1000;
                var sql = $"SELECT id, name, price FROM products ORDER BY id LIMIT 1000 OFFSET {offset}";
                DbHelper.Query(_connection, sql);
            }
        });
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

    private void CreateLargeProductData()
    {
        // Create products table with indices for comprehensive testing
        DbHelper.Exec(_connection, "CREATE TABLE IF NOT EXISTS products (id INTEGER PRIMARY KEY, name TEXT, price REAL, category TEXT, stock INTEGER)");
        DbHelper.Exec(_connection, "CREATE INDEX IF NOT EXISTS idx_products_category ON products(category)");
        DbHelper.Exec(_connection, "CREATE INDEX IF NOT EXISTS idx_products_price ON products(price)");

        // Check if already populated
        var count = DbHelper.Scalar(_connection, "SELECT COUNT(*) FROM products");
        if (count != "0")
            return;

        var largeRowCount = Math.Min(RowCount, 100_000); // Cap at 100K for performance
        using var command = _connection.CreateCommand();
        command.CommandText = "INSERT INTO products VALUES (?1, ?2, ?3, ?4, ?5)";
        var idParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var nameParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var priceParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        var categoryParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
        var stockParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 5 });
        command.Prepare();

        _output.WriteLine($"Populating {largeRowCount:N0} products...");
        DbHelper.Exec(_connection, "BEGIN");
        for (int id = 1; id <= largeRowCount; id++)
        {
            var price = 10.0 + (id % 500) * 0.5; // Wider price range for selectivity testing
            idParam.SetInt64(id);
            nameParam.SetText($"Product_{id}");
            priceParam.SetDouble(price);
            categoryParam.SetText($"Cat_{id % 50}"); // 50 categories
            stockParam.SetInt64(id % 1500); // Stock range 0-1499
            command.ExecuteNonQuery();

            if (id % 10000 == 0)
                _output.WriteLine($"  Inserted {id:N0} products...");
        }
        DbHelper.Exec(_connection, "COMMIT");
    }

    private void CreateLargeOrderData()
    {
        // Create orders table linked to products
        DbHelper.Exec(_connection, "CREATE TABLE IF NOT EXISTS orders (id INTEGER PRIMARY KEY, product_id INTEGER, customer_id INTEGER, total REAL)");
        DbHelper.Exec(_connection, "CREATE INDEX IF NOT EXISTS idx_orders_product ON orders(product_id)");
        DbHelper.Exec(_connection, "CREATE INDEX IF NOT EXISTS idx_orders_customer ON orders(customer_id)");

        // Check if already populated
        var count = DbHelper.Scalar(_connection, "SELECT COUNT(*) FROM orders");
        if (count != "0")
            return;

        var largeOrderCount = Math.Min(RowCount * 2, 200_000); // 2x products or cap at 200K
        var productCount = int.Parse(DbHelper.Scalar(_connection, "SELECT COUNT(*) FROM products"));
        
        using var command = _connection.CreateCommand();
        command.CommandText = "INSERT INTO orders VALUES (?1, ?2, ?3, ?4)";
        var orderIdParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var productIdParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var customerIdParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        var totalParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
        command.Prepare();

        _output.WriteLine($"Populating {largeOrderCount:N0} orders...");
        DbHelper.Exec(_connection, "BEGIN");
        for (int id = 1; id <= largeOrderCount; id++)
        {
            var productId = (id % productCount) + 1;
            var customerId = (id % 10000) + 1; // Distribute across 10K customers
            var total = 15.0 + (id % 500) * 2.5;
            
            orderIdParam.SetInt64(id);
            productIdParam.SetInt64(productId);
            customerIdParam.SetInt64(customerId);
            totalParam.SetDouble(total);
            command.ExecuteNonQuery();

            if (id % 25000 == 0)
                _output.WriteLine($"  Inserted {id:N0} orders...");
        }
        DbHelper.Exec(_connection, "COMMIT");
    }

    private void CreateCustomerData()
    {
        // Create customers table for join testing
        DbHelper.Exec(_connection, "CREATE TABLE IF NOT EXISTS customers (id INTEGER PRIMARY KEY, name TEXT, region TEXT)");

        // Check if already populated
        var count = DbHelper.Scalar(_connection, "SELECT COUNT(*) FROM customers");
        if (count != "0")
            return;

        const int customerCount = 10_000;
        using var command = _connection.CreateCommand();
        command.CommandText = "INSERT INTO customers VALUES (?1, ?2, ?3)";
        var idParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var nameParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var regionParam = command.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        command.Prepare();

        _output.WriteLine($"Populating {customerCount:N0} customers...");
        DbHelper.Exec(_connection, "BEGIN");
        for (int id = 1; id <= customerCount; id++)
        {
            idParam.SetInt64(id);
            nameParam.SetText($"Customer_{id}");
            regionParam.SetText($"Region_{id % 10}"); // 10 regions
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
