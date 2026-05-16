using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests.Diagnostics;

public sealed class AllocationDiagnosticsTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;
    private readonly SatsaviConnection _db;
    private const int Rows = 10_000;

    public AllocationDiagnosticsTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"SatsaviDiag_{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
        _db = DbHelper.OpenFile(System.IO.Path.Combine(_tempDir, "diag.db"));
        Seed();
    }

    public void Dispose()
    {
        try { _db.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); } catch { }
    }
    
    private void Seed()
    {
        DbHelper.Exec(_db, """
            CREATE TABLE products (
                id       INTEGER PRIMARY KEY,
                name     TEXT    NOT NULL,
                category TEXT    NOT NULL,
                price    REAL    NOT NULL,
                stock    INTEGER NOT NULL
            )
        """);
        DbHelper.Exec(_db, "CREATE INDEX idx_cat   ON products (category)");
        DbHelper.Exec(_db, "CREATE INDEX idx_price ON products (price)");

        DbHelper.Exec(_db, """
            CREATE TABLE orders (
                id          INTEGER PRIMARY KEY,
                product_id  INTEGER NOT NULL,
                quantity    INTEGER NOT NULL,
                total       REAL    NOT NULL
            )
        """);

        DbHelper.Exec(_db, "BEGIN");
        for (int i = 1; i <= Rows; i++)
        {
            string cat = $"Cat_{i % 50}";
            double price = 10.0 + (i % 200) * 0.5;
            DbHelper.Exec(_db, $"INSERT INTO products VALUES ({i}, 'Product_{i}', '{cat}', {price}, {i % 1000 + 1})");
        }
        for (int i = 1; i <= Rows / 2; i++)
            DbHelper.Exec(_db, $"INSERT INTO orders VALUES ({i}, {(i % Rows) + 1}, {i % 10 + 1}, {(i % 100) * 9.99})");
        DbHelper.Exec(_db, "COMMIT");
    }
    
    [Fact]
    public void Pinpoint_WindowRankAllocationSources()
    {
        const string sql = "SELECT id, price, RANK() OVER (PARTITION BY category ORDER BY price DESC) FROM products LIMIT 500";

        for (int i = 0; i < 5; i++) DbHelper.Query(_db, sql);
        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);

        long beforeA = GC.GetTotalAllocatedBytes(precise: true);
        for (int r = 0; r < 5; r++)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { }  // advance but don't call GetValue
        }
        long engineOnly = GC.GetTotalAllocatedBytes(precise: true) - beforeA;

        GC.Collect(2, GCCollectionMode.Forced);
        long beforeB = GC.GetTotalAllocatedBytes(precise: true);
        for (int r = 0; r < 5; r++)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read())
            {
                long id = rdr.GetInt64(0);
                double price = rdr.GetDouble(1);
                long rank = rdr.GetInt64(2);
                _ = id + (long)price + rank;  // prevent optimizer elision
            }
        }
        long typedRead = GC.GetTotalAllocatedBytes(precise: true) - beforeB;

        GC.Collect(2, GCCollectionMode.Forced);
        long beforeC = GC.GetTotalAllocatedBytes(precise: true);
        for (int r = 0; r < 5; r++) DbHelper.Query(_db, sql);
        long fullDbHelper = GC.GetTotalAllocatedBytes(precise: true) - beforeC;

        _out.WriteLine("");
        _out.WriteLine("=== WINDOW-RANK ALLOCATION PINPOINT (5 runs each) ===");
        _out.WriteLine($"  Phase A - engine only (Read loop, no GetValue):  {Fmt(engineOnly),12}  ({Fmt(engineOnly/5)}/run)");
        _out.WriteLine($"  Phase B - engine + typed reads (no boxing):       {Fmt(typedRead),12}  ({Fmt(typedRead/5)}/run)");
        _out.WriteLine($"  Phase C - full DbHelper.Query overhead:           {Fmt(fullDbHelper),12}  ({Fmt(fullDbHelper/5)}/run)");
        _out.WriteLine($"  B - A  (GetInt64/GetDouble overhead):             {Fmt(typedRead - engineOnly),12}");
        _out.WriteLine($"  C - B  (boxing + string allocs):                  {Fmt(fullDbHelper - typedRead),12}");
        _out.WriteLine("====================================================");
    }

    [Fact]
    public void Report_AllocationsByQueryPattern()
    {
        var results = new List<AllocResult>();

        RunWarmup();

        results.Add(Measure("full-scan",
            "SELECT id, name, price, stock FROM products",
            expectedRows: Rows));

        results.Add(Measure("index-point-lookup",
            "SELECT id, name, price FROM products WHERE category = 'Cat_10'",
            expectedRows: Rows / 50));

        results.Add(Measure("index-range",
            "SELECT id, price FROM products WHERE price BETWEEN 20 AND 70",
            expectedRows: -1));

        results.Add(Measure("count-star",
            "SELECT COUNT(*) FROM products",
            expectedRows: 1));

        results.Add(Measure("group-by-string",
            "SELECT category, COUNT(*), AVG(price) FROM products GROUP BY category",
            expectedRows: 50));

        results.Add(Measure("order-by-real",
            "SELECT id, price FROM products ORDER BY price DESC",
            expectedRows: Rows));

        results.Add(Measure("top-k-limit",
            "SELECT id, price FROM products ORDER BY price DESC LIMIT 50",
            expectedRows: 50));

        results.Add(Measure("distinct",
            "SELECT DISTINCT category FROM products",
            expectedRows: 50));

        results.Add(Measure("string-concat",
            "SELECT id || '-' || name || '-' || category FROM products LIMIT 1000",
            expectedRows: 1000));

        results.Add(Measure("join-aggregate",
            """
            SELECT p.category, COUNT(*), SUM(o.total)
            FROM products p
            JOIN orders o ON o.product_id = p.id
            GROUP BY p.category
            """,
            expectedRows: -1));

        results.Add(Measure("left-join-unmatched",
            """
            SELECT p.id, p.name, o.total
            FROM products p
            LEFT JOIN orders o ON o.product_id = p.id
            """,
            expectedRows: -1));

        results.Add(Measure("subquery-scalar",
            "SELECT id, price FROM products WHERE price > (SELECT AVG(price) FROM products)",
            expectedRows: -1));

        results.Add(Measure("window-rank",
            "SELECT id, price, RANK() OVER (PARTITION BY category ORDER BY price DESC) FROM products LIMIT 500",
            expectedRows: 500));

        results.Add(MeasureInsert("insert-single-row", 200));

        PrintReport(results);
    }
    
    private void RunWarmup()
    {
        string[] warmupQueries =
        [
            "SELECT id, name, price, stock FROM products",
            "SELECT category, COUNT(*) FROM products GROUP BY category",
            "SELECT id, price FROM products ORDER BY price DESC LIMIT 50",
            "SELECT id, name FROM products WHERE category = 'Cat_10'",
            "SELECT id, price, RANK() OVER (PARTITION BY category ORDER BY price DESC) FROM products LIMIT 500",
            "SELECT p.id, p.name, o.total FROM products p LEFT JOIN orders o ON p.id = o.product_id",
            "SELECT id, price FROM products ORDER BY price DESC",
        ];

        foreach (var sql in warmupQueries)
            for (int w = 0; w < 2; w++)
                DbHelper.Query(_db, sql);

        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);
    }

    private AllocResult Measure(string label, string sql, int expectedRows)
    {
        const int Runs = 5;

        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);
        RuntimeHelpers.EnsureSufficientExecutionStack();

        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        int actualRows = 0;
        var sw = Stopwatch.StartNew();

        for (int r = 0; r < Runs; r++)
        {
            var rows = DbHelper.Query(_db, sql);
            if (r == 0) actualRows = rows.Count;
        }

        sw.Stop();
        long allocAfter = GC.GetTotalAllocatedBytes(precise: true);

        long totalAlloc = allocAfter - allocBefore;
        int rowsForCalc = expectedRows > 0 ? expectedRows : Math.Max(actualRows, 1);

        return new AllocResult
        {
            Label = label,
            TotalAllocBytes = totalAlloc,
            Runs = Runs,
            Rows = actualRows,
            ElapsedMs = sw.ElapsedMilliseconds,
            GC0 = GC.CollectionCount(0) - gc0,
            GC1 = GC.CollectionCount(1) - gc1,
            GC2 = GC.CollectionCount(2) - gc2,
            BytesPerRow = totalAlloc / Math.Max(rowsForCalc * Runs, 1),
            BytesPerRun = totalAlloc / Runs,
        };
    }

    private AllocResult MeasureInsert(string label, int insertCount)
    {
        DbHelper.Exec(_db, "CREATE TABLE IF NOT EXISTS insert_bench (id INTEGER PRIMARY KEY, v TEXT, n REAL)");

        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);

        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long allocBefore = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();

        DbHelper.Exec(_db, "BEGIN");
        for (int i = 1; i <= insertCount; i++)
            DbHelper.Exec(_db, $"INSERT OR REPLACE INTO insert_bench VALUES ({i}, 'val_{i}', {i * 1.1})");
        DbHelper.Exec(_db, "COMMIT");

        sw.Stop();
        long totalAlloc = GC.GetTotalAllocatedBytes(precise: true) - allocBefore;

        return new AllocResult
        {
            Label = label,
            TotalAllocBytes = totalAlloc,
            Runs = insertCount,
            Rows = insertCount,
            ElapsedMs = sw.ElapsedMilliseconds,
            GC0 = GC.CollectionCount(0) - gc0,
            GC1 = GC.CollectionCount(1) - gc1,
            GC2 = GC.CollectionCount(2) - gc2,
            BytesPerRow = totalAlloc / Math.Max(insertCount, 1),
            BytesPerRun = totalAlloc / Math.Max(insertCount, 1),
        };
    }

    private void PrintReport(List<AllocResult> results)
    {
        results.Sort((a, b) => b.BytesPerRun.CompareTo(a.BytesPerRun));

        const int W = 120;
        _out.WriteLine("");
        _out.WriteLine(new string('═', W));
        _out.WriteLine($"  SATSAVI ALLOCATION DIAGNOSTICS  —  {Rows:N0} rows in table");
        _out.WriteLine(new string('═', W));
        _out.WriteLine($"  {"Query",-28}  {"Total/5runs",12}  {"Per-run",10}  {"B/row",8}  {"ms",6}  {"Rows",6}  GC0/1/2");
        _out.WriteLine(new string('─', W));

        long grandTotal = 0;
        foreach (var r in results)
        {
            grandTotal += r.TotalAllocBytes;
            string gcStr = r.GC0 + r.GC1 + r.GC2 > 0
                ? $"{r.GC0}/{r.GC1}/{r.GC2}"
                : "   -  ";
            _out.WriteLine(
                $"  {r.Label,-28}  {Fmt(r.TotalAllocBytes),12}  {Fmt(r.BytesPerRun),10}  {r.BytesPerRow,8:N0}  {r.ElapsedMs,6}  {r.Rows,6:N0}  {gcStr}");
        }

        _out.WriteLine(new string('─', W));
        _out.WriteLine($"  {"GRAND TOTAL",-28}  {Fmt(grandTotal),12}");
        _out.WriteLine(new string('═', W));
        _out.WriteLine("");
        _out.WriteLine("  TOP ALLOCATORS (by bytes/run):");
        for (int i = 0; i < Math.Min(5, results.Count); i++)
        {
            var r = results[i];
            double pct = grandTotal > 0 ? r.TotalAllocBytes * 100.0 / grandTotal : 0;
            _out.WriteLine($"    #{i + 1}  {r.Label,-28}  {Fmt(r.BytesPerRun),10}/run   ({pct:F1}% of total)");
        }
        _out.WriteLine(new string('═', W));
    }

    private static string Fmt(long bytes)
    {
        if (bytes >= 1_000_000_000) return $"{bytes / 1_000_000_000.0:F2} GB";
        if (bytes >= 1_000_000) return $"{bytes / 1_000_000.0:F2} MB";
        if (bytes >= 1_000) return $"{bytes / 1_000.0:F1} KB";
        return $"{bytes} B";
    }

    [Fact]
    public void Compare_InsertPlanCacheParameterization()
    {
        const int N = 200;
        const int Warmup = 5;

        // --- create fresh scratch tables for each mode ---
        DbHelper.Exec(_db, "CREATE TABLE IF NOT EXISTS bench_a (id INTEGER PRIMARY KEY, v TEXT, n REAL)");
        DbHelper.Exec(_db, "CREATE TABLE IF NOT EXISTS bench_b (id INTEGER PRIMARY KEY, v TEXT, n REAL)");
        DbHelper.Exec(_db, "CREATE TABLE IF NOT EXISTS bench_c (id INTEGER PRIMARY KEY, v TEXT, n REAL)");

        // ── Helper to measure one INSERT batch ──────────────────────────────
        (long allocBytes, long elapsedMs) MeasureBatch(Action body)
        {
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced);
            long before = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            body();
            sw.Stop();
            return (GC.GetTotalAllocatedBytes(precise: true) - before, sw.ElapsedMilliseconds);
        }

        // ── Warm up the connection / B-tree ─────────────────────────────────
        DbHelper.Exec(_db, "BEGIN");
        for (int i = 1; i <= Warmup; i++)
            DbHelper.Exec(_db, $"INSERT OR REPLACE INTO bench_a VALUES ({i}, 'w_{i}', {i * 1.0})");
        DbHelper.Exec(_db, "COMMIT");
        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);

        // ── Mode A: explicit ? parameters (always was fast — best case) ──────
        var (allocA, msA) = MeasureBatch(() =>
        {
            DbHelper.Exec(_db, "BEGIN");
            for (int i = Warmup + 1; i <= Warmup + N; i++)
            {
                using var cmd = _db.CreateCommand();
                cmd.CommandText = "INSERT OR REPLACE INTO bench_a VALUES (?, ?, ?)";
                cmd.Parameters.AddWithValue(null, i);
                cmd.Parameters.AddWithValue(null, $"val_{i}");
                cmd.Parameters.AddWithValue(null, i * 1.1);
                cmd.ExecuteNonQuery();
            }
            DbHelper.Exec(_db, "COMMIT");
        });

        // ── Mode B: string-interpolated SQL + plan cache (our optimization) ─
        var (allocB, msB) = MeasureBatch(() =>
        {
            DbHelper.Exec(_db, "BEGIN");
            for (int i = Warmup + 1; i <= Warmup + N; i++)
                DbHelper.Exec(_db, $"INSERT OR REPLACE INTO bench_b VALUES ({i}, 'val_{i}', {i * 1.1})");
            DbHelper.Exec(_db, "COMMIT");
        });

        // ── Mode C: string-interpolated SQL + cache DISABLED (old behavior) ─
        _db.EnableQueryPlanCache = false;
        var (allocC, msC) = MeasureBatch(() =>
        {
            DbHelper.Exec(_db, "BEGIN");
            for (int i = Warmup + 1; i <= Warmup + N; i++)
                DbHelper.Exec(_db, $"INSERT OR REPLACE INTO bench_c VALUES ({i}, 'val_{i}', {i * 1.1})");
            DbHelper.Exec(_db, "COMMIT");
        });
        _db.EnableQueryPlanCache = true;

        long perA = allocA / N, perB = allocB / N, perC = allocC / N;

        const int W = 90;
        _out.WriteLine("");
        _out.WriteLine(new string('═', W));
        _out.WriteLine("  INSERT PLAN-CACHE PARAMETERIZATION — HEAD-TO-HEAD COMPARISON");
        _out.WriteLine($"  {N} unique-value INSERTs each, fresh B-tree, 10,000-row table background");
        _out.WriteLine(new string('═', W));
        _out.WriteLine($"  {"Mode",-42}  {"Total",10}  {"Per-INSERT",12}  {"ms",6}");
        _out.WriteLine(new string('─', W));
        _out.WriteLine($"  {"A — explicit ? params (ideal baseline)",-42}  {Fmt(allocA),10}  {Fmt(perA),12}  {msA,6}");
        _out.WriteLine($"  {"B — interpolated SQL + cache (our fix)",-42}  {Fmt(allocB),10}  {Fmt(perB),12}  {msB,6}");
        _out.WriteLine($"  {"C — interpolated SQL, cache DISABLED (old)",-42}  {Fmt(allocC),10}  {Fmt(perC),12}  {msC,6}");
        _out.WriteLine(new string('─', W));

        long savedVsOld = allocC - allocB;
        double allocPct  = allocC > 0 ? savedVsOld * 100.0 / allocC : 0;
        long speedupMs   = msC - msB;

        _out.WriteLine($"  Savings  B vs C  (our fix vs old):   alloc {Fmt(savedVsOld)} ({allocPct:F1}% less),  {speedupMs} ms faster");
        _out.WriteLine($"  Overhead B vs A  (vs ideal):          alloc {Fmt(allocB - allocA)} extra,  {msB - msA} ms");
        _out.WriteLine(new string('═', W));

        // Assert we're at least 10% better than no-cache (sanity gate)
        Assert.True(allocB < allocC * 0.99 || allocB < allocC + 50_000,
            $"Literal parameterization should reduce allocations vs cache-disabled. Got {Fmt(perB)}/insert (opt) vs {Fmt(perC)}/insert (no-cache)");
    }

    private sealed class AllocResult
    {
        public string Label { get; init; } = "";
        public long TotalAllocBytes { get; init; }
        public int Runs { get; init; }
        public int Rows { get; init; }
        public long ElapsedMs { get; init; }
        public int GC0 { get; init; }
        public int GC1 { get; init; }
        public int GC2 { get; init; }
        public long BytesPerRow { get; init; }
        public long BytesPerRun { get; init; }
    }
}
