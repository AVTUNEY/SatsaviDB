using System.Diagnostics;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

public sealed class BigDataAllocationTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _tempDir;
    private readonly SatsaviConnection _connection;

    private static readonly int RowCount = ReadPositiveInt("SATSAVI_BIG_ROWS", 50_000);
    private static readonly int Iterations = ReadPositiveInt("SATSAVI_BIG_ITERATIONS", 3);

    public BigDataAllocationTests(ITestOutputHelper output)
    {
        _output = output;
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Big_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _connection = DbHelper.OpenFile(Path.Combine(_tempDir, "big.db"));
    }

    public void Dispose()
    {
        try { _connection.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); } catch { }
    }

    [Fact]
    public void Measure_WindowFunctionProfiles()
    {
        _output.WriteLine($"=== Window Functions ({RowCount:N0} rows) ===");
        CreateSalesData();

        MeasureQuery("window-row-number",
            "SELECT id, region, amount, ROW_NUMBER() OVER (PARTITION BY region ORDER BY amount DESC) rn " +
            "FROM sales LIMIT 5000", expectedRows: null);

        MeasureQuery("window-rank",
            "SELECT id, region, amount, RANK() OVER (PARTITION BY region ORDER BY amount DESC) rnk " +
            "FROM sales LIMIT 5000", expectedRows: null);

        MeasureQuery("window-running-sum",
            "SELECT id, region, amount, SUM(amount) OVER (PARTITION BY region ORDER BY id) running_total " +
            "FROM sales LIMIT 5000", expectedRows: null);

        MeasureQuery("window-lag",
            "SELECT id, region, amount, LAG(amount, 1, 0) OVER (PARTITION BY region ORDER BY id) prev " +
            "FROM sales LIMIT 5000", expectedRows: null);

        MeasureQuery("window-ntile",
            "SELECT id, amount, NTILE(4) OVER (ORDER BY amount) quartile " +
            "FROM sales LIMIT 5000", expectedRows: null);

        MeasureQuery("window-no-partition-running",
            "SELECT id, amount, SUM(amount) OVER (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) total " +
            "FROM sales LIMIT 2000", expectedRows: null);
    }

    [Fact]
    public void Measure_CteProfiles()
    {
        _output.WriteLine($"=== Common Table Expressions ({RowCount:N0} rows) ===");
        CreateSalesData();

        MeasureQuery("cte-simple",
            "WITH top_regions AS (SELECT region, SUM(amount) total FROM sales GROUP BY region ORDER BY total DESC LIMIT 5) " +
            "SELECT s.id, s.region, s.amount FROM sales s JOIN top_regions t ON s.region = t.region LIMIT 2000",
            expectedRows: 2000);

        MeasureQuery("cte-multi-level",
            "WITH " +
            "  region_totals AS (SELECT region, SUM(amount) total, COUNT(*) cnt FROM sales GROUP BY region), " +
            "  top_regions AS (SELECT region FROM region_totals ORDER BY total DESC LIMIT 5) " +
            "SELECT s.id, s.region, s.amount FROM sales s JOIN top_regions t ON s.region = t.region LIMIT 2000",
            expectedRows: null);

        MeasureQuery("cte-self-join",
            "WITH ranked AS (SELECT id, region, amount, ROW_NUMBER() OVER (PARTITION BY region ORDER BY amount DESC) rn FROM sales) " +
            "SELECT id, region, amount FROM ranked WHERE rn <= 3", expectedRows: null);

        MeasureQuery("cte-recursive-sequence",
            "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<2000) " +
            "SELECT SUM(n) FROM cnt", expectedRows: 1);
    }

    [Fact]
    public void Measure_WithTiesProfiles()
    {
        _output.WriteLine($"=== WITH TIES ({RowCount:N0} rows) ===");
        CreateSalesData();

        MeasureQuery("with-ties-amount",
            "SELECT id, region, amount FROM sales ORDER BY amount DESC LIMIT 100 WITH TIES",
            expectedRows: null);

        MeasureQuery("with-ties-region-amount",
            "SELECT id, region, amount FROM sales ORDER BY region ASC, amount DESC LIMIT 500 WITH TIES",
            expectedRows: null);
    }

    [Fact]
    public void Measure_DistinctProfiles()
    {
        _output.WriteLine($"=== DISTINCT ({RowCount:N0} rows) ===");
        CreateSalesData();

        MeasureQuery("distinct-single-col",
            "SELECT DISTINCT region FROM sales", expectedRows: 10);

        MeasureQuery("distinct-multi-col",
            "SELECT DISTINCT region, product_id % 100 as bucket FROM sales ORDER BY region LIMIT 1000",
            expectedRows: null);

        MeasureQuery("count-distinct",
            "SELECT COUNT(DISTINCT product_id) FROM sales", expectedRows: 1);
    }

    [Fact]
    public void Measure_FtsProfiles()
    {
        _output.WriteLine("=== Full-Text Search ===");
        CreateFtsData();

        MeasureQuery("fts-single-term",
            "SELECT rowid, content FROM docs WHERE docs MATCH 'database'", expectedRows: null);

        MeasureQuery("fts-and-terms",
            "SELECT rowid, content FROM docs WHERE docs MATCH 'database AND engine'", expectedRows: null);

        MeasureQuery("fts-or-terms",
            "SELECT rowid, content FROM docs WHERE docs MATCH 'database OR storage'", expectedRows: null);

        MeasureQuery("fts-prefix",
            "SELECT rowid, content FROM docs WHERE docs MATCH 'data*'", expectedRows: null);

        MeasureQuery("fts-bm25-ranked",
            "SELECT rowid, content, bm25(docs) score FROM docs WHERE docs MATCH 'database' ORDER BY score LIMIT 50",
            expectedRows: null);
    }


    [Fact]
    public void Measure_CacheHitVsColdProfiles()
    {
        _output.WriteLine($"=== Cache Hit vs Cold Compile ({RowCount:N0} rows) ===");
        CreateSalesData();

        const string sql = "SELECT region, SUM(amount) total, AVG(amount) avg, COUNT(*) cnt FROM sales WHERE amount > 50 GROUP BY region ORDER BY total DESC";

        DbHelper.Query(_connection, sql);
        _output.WriteLine("--- cold compile ---");
        for (int i = 0; i < 3; i++)
        {
            ForceCollection();
            var before = SnapshotGc();
            var sw = Stopwatch.StartNew();
            var rows = DbHelper.Query(_connection, sql);
            sw.Stop();
            var after = SnapshotGc();
            _output.WriteLine($"  cold[{i}]: rows={rows.Count} time={sw.ElapsedMilliseconds}ms alloc={FormatKb(after.AllocatedBytes - before.AllocatedBytes)} gen0={after.Gen0 - before.Gen0}");
        }

        _output.WriteLine("--- warm cache ---");
        MeasureQuery("cached-aggregate-query", sql, expectedRows: 10);
    }


    [Fact]
    public void Measure_PointLookupThroughput()
    {
        _output.WriteLine($"=== Point Lookup Throughput ({RowCount:N0} rows) ===");
        CreateSalesData();

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "SELECT id, region, amount, product_id FROM sales WHERE id = ?1";
        var idParam = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        cmd.Prepare();

        const int lookups = 1000;
        var rng = new Random(42);

        for (int iter = 0; iter < Iterations; iter++)
        {
            ForceCollection();
            var before = SnapshotGc();
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < lookups; i++)
            {
                idParam.SetInt64(rng.Next(1, RowCount + 1));
                using var reader = cmd.ExecuteReader();
                while (reader.Read()) { }
            }
            sw.Stop();
            var after = SnapshotGc();
            var nsPerLookup = sw.Elapsed.TotalMilliseconds * 1_000_000 / lookups;
            _output.WriteLine($"point-lookups[{iter}]: {lookups} lookups in {sw.ElapsedMilliseconds}ms ({nsPerLookup:N0} ns/lookup) alloc={FormatKb(after.AllocatedBytes - before.AllocatedBytes)} gen0={after.Gen0 - before.Gen0}");
        }
    }

    [Fact]
    public void Measure_DmlAtScaleProfiles()
    {
        _output.WriteLine($"=== DML at Scale ({RowCount:N0} rows) ===");
        CreateSalesData();

        MeasureAlloc("update-bulk-price",
            () => DbHelper.Exec(_connection, "UPDATE sales SET amount = amount * 1.1 WHERE region = 'Region_0'"));

        MeasureAlloc("delete-filtered",
            () => DbHelper.Exec(_connection, "DELETE FROM sales WHERE amount < 10"));

        MeasureAlloc("insert-select",
            () =>
            {
                DbHelper.Exec(_connection, "CREATE TABLE IF NOT EXISTS sales_archive (id INTEGER, region TEXT, amount REAL, product_id INTEGER)");
                DbHelper.Exec(_connection, "INSERT INTO sales_archive SELECT id, region, amount, product_id FROM sales WHERE amount > 150 LIMIT 5000");
                DbHelper.Exec(_connection, "DELETE FROM sales_archive");
            });
    }

    [Fact]
    public void Measure_InsertBatchThroughput()
    {
        _output.WriteLine("=== INSERT Batch Throughput ===");
        DbHelper.Exec(_connection, "CREATE TABLE batch_target (id INTEGER PRIMARY KEY, val REAL, tag TEXT)");

        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "INSERT INTO batch_target VALUES (?1, ?2, ?3)";
        var p1 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var p2 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var p3 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        cmd.Prepare();

        long nextId = 1;
        foreach (int batchSize in new[] { 1_000, 10_000, 50_000 })
        {
            ForceCollection();
            var before = SnapshotGc();
            var sw = Stopwatch.StartNew();

            DbHelper.Exec(_connection, "BEGIN");
            for (int i = 0; i < batchSize; i++)
            {
                p1.SetInt64(nextId++);
                p2.SetDouble(nextId * 0.5);
                p3.SetText($"tag_{nextId % 100}");
                cmd.ExecuteNonQuery();
            }
            DbHelper.Exec(_connection, "COMMIT");
            sw.Stop();
            var after = SnapshotGc();

            var rowsPerSec = (long)(batchSize / sw.Elapsed.TotalSeconds);
            _output.WriteLine($"insert-batch-{batchSize:N0}: {sw.ElapsedMilliseconds}ms ({rowsPerSec:N0} rows/s) alloc={FormatKb(after.AllocatedBytes - before.AllocatedBytes)} gen0={after.Gen0 - before.Gen0}");
        }
    }

    [Fact]
    public void Measure_AllocPerRowBreakdown()
    {
        _output.WriteLine($"=== Allocation Per Row ({RowCount:N0} rows) ===");
        CreateSalesData();

        var queries = new (string name, string sql)[]
        {
            ("scan-all-cols",    "SELECT id, region, amount, product_id FROM sales"),
            ("scan-one-col",     "SELECT amount FROM sales"),
            ("indexed-lookup",   "SELECT id, region, amount FROM sales WHERE region = 'Region_3'"),
            ("order-limit-1k",   "SELECT id, amount FROM sales ORDER BY amount DESC LIMIT 1000"),
            ("group-by",         "SELECT region, COUNT(*), SUM(amount) FROM sales GROUP BY region"),
            ("join-two-tables",  "SELECT s.id, s.amount, p.name FROM sales s JOIN products p ON s.product_id = p.id LIMIT 2000"),
        };

        foreach (var (name, sql) in queries)
        {
            ForceCollection();
            var before = SnapshotGc();
            var sw = Stopwatch.StartNew();
            var rows = DbHelper.Query(_connection, sql);
            sw.Stop();
            var after = SnapshotGc();

            var allocBytes = after.AllocatedBytes - before.AllocatedBytes;
            var rowCount = rows.Count;
            var bytesPerRow = rowCount > 0 ? allocBytes / rowCount : 0;
            _output.WriteLine($"{name}: rows={rowCount} time={sw.ElapsedMilliseconds}ms alloc={FormatKb(allocBytes)} ({bytesPerRow} B/row) gen0={after.Gen0 - before.Gen0}");
        }
    }

    private void CreateSalesData()
    {
        DbHelper.Exec(_connection, "CREATE TABLE IF NOT EXISTS sales (id INTEGER PRIMARY KEY, region TEXT, amount REAL, product_id INTEGER)");
        DbHelper.Exec(_connection, "CREATE INDEX IF NOT EXISTS idx_sales_region ON sales(region)");
        DbHelper.Exec(_connection, "CREATE INDEX IF NOT EXISTS idx_sales_amount ON sales(amount)");
        DbHelper.Exec(_connection, "CREATE INDEX IF NOT EXISTS idx_sales_product ON sales(product_id)");
        DbHelper.Exec(_connection, "CREATE TABLE IF NOT EXISTS products (id INTEGER PRIMARY KEY, name TEXT, price REAL)");

        if (DbHelper.Scalar(_connection, "SELECT COUNT(*) FROM sales") != "0") return;

        using var saleCmd = _connection.CreateCommand();
        saleCmd.CommandText = "INSERT INTO sales VALUES (?1, ?2, ?3, ?4)";
        var sp1 = saleCmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var sp2 = saleCmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var sp3 = saleCmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        var sp4 = saleCmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
        saleCmd.Prepare();

        using var prodCmd = _connection.CreateCommand();
        prodCmd.CommandText = "INSERT INTO products VALUES (?1, ?2, ?3)";
        var pp1 = prodCmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var pp2 = prodCmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var pp3 = prodCmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        prodCmd.Prepare();

        var productCount = Math.Min(1000, RowCount / 10);
        _output.WriteLine($"Inserting {RowCount:N0} sales rows and {productCount:N0} products...");
        DbHelper.Exec(_connection, "BEGIN");

        for (int i = 1; i <= productCount; i++)
        {
            pp1.SetInt64(i);
            pp2.SetText($"Product_{i}");
            pp3.SetDouble(10.0 + (i % 200) * 0.5);
            prodCmd.ExecuteNonQuery();
        }

        for (int id = 1; id <= RowCount; id++)
        {
            sp1.SetInt64(id);
            sp2.SetText($"Region_{id % 10}");
            sp3.SetDouble(5.0 + (id % 300) * 0.75);
            sp4.SetInt64((id % productCount) + 1);
            saleCmd.ExecuteNonQuery();

            if (id % 10_000 == 0)
                _output.WriteLine($"  Inserted {id:N0} rows...");
        }

        DbHelper.Exec(_connection, "COMMIT");
    }

    private void CreateFtsData()
    {
        try
        {
            DbHelper.Exec(_connection, "CREATE VIRTUAL TABLE IF NOT EXISTS docs USING fts5(content)");
        }
        catch
        {
            return;
        }

        if (DbHelper.Scalar(_connection, "SELECT COUNT(*) FROM docs") != "0") return;

        var words = new[] { "database", "engine", "storage", "query", "index", "transaction", "btree", "data", "record", "cursor" };
        using var cmd = _connection.CreateCommand();
        cmd.CommandText = "INSERT INTO docs VALUES (?1)";
        var p1 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        cmd.Prepare();

        var rng = new Random(123);
        const int docCount = 5_000;
        _output.WriteLine($"Inserting {docCount:N0} FTS documents...");
        DbHelper.Exec(_connection, "BEGIN");
        for (int i = 0; i < docCount; i++)
        {
            var wc = rng.Next(5, 20);
            var parts = new string[wc];
            for (int j = 0; j < wc; j++)
                parts[j] = words[rng.Next(words.Length)];
            p1.SetText(string.Join(" ", parts));
            cmd.ExecuteNonQuery();
        }
        DbHelper.Exec(_connection, "COMMIT");
    }

    private void MeasureQuery(string name, string sql, int? expectedRows = null)
    {
        DbHelper.Query(_connection, sql); // warm-up

        var runs = new List<(double ms, int rows, long alloc, int gen0)>(Iterations);
        for (int iter = 0; iter < Iterations; iter++)
        {
            ForceCollection();
            var before = SnapshotGc();
            var sw = Stopwatch.StartNew();
            var rows = DbHelper.Query(_connection, sql);
            sw.Stop();
            var after = SnapshotGc();

            if (expectedRows.HasValue)
                Assert.Equal(expectedRows.Value, rows.Count);
            else
                Assert.True(rows.Count >= 0);

            runs.Add((sw.Elapsed.TotalMilliseconds, rows.Count, Math.Max(0, after.AllocatedBytes - before.AllocatedBytes), after.Gen0 - before.Gen0));
        }

        var r = runs[^1];
        var avgMs = runs.Average(x => x.ms);
        var avgAlloc = (long)runs.Average(x => x.alloc);
        var bytesPerRow = r.rows > 0 ? avgAlloc / r.rows : 0;
        _output.WriteLine($"{name}: rows={r.rows} avg={avgMs:N2}ms alloc/op={FormatKb(avgAlloc)} ({bytesPerRow} B/row) gen0/op={runs.Average(x => x.gen0):N1}");
    }

    private void MeasureAlloc(string name, Action action)
    {
        action();

        ForceCollection();
        var before = SnapshotGc();
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        var after = SnapshotGc();
        _output.WriteLine($"{name}: {sw.ElapsedMilliseconds}ms alloc={FormatKb(after.AllocatedBytes - before.AllocatedBytes)} gen0={after.Gen0 - before.Gen0}");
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
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    private static string FormatKb(long bytes) => $"{bytes / 1024.0:N1} KB";

    private readonly record struct GcSnapshot(long AllocatedBytes, int Gen0);
}
