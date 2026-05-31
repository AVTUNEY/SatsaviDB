using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.Sqlite;
using SatsaviDB.Vdbe;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

public sealed class SqliteVsSatsaviTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;

    // SatsaviDB connection
    private readonly SatsaviConnection _satsavi;

    // SQLite connection
    private readonly SqliteConnection _sqlite;

    private static readonly int RowCount = ReadPositiveInt("SATSAVI_BENCH_ROWS", 10_000);
    private static readonly int Iterations = ReadPositiveInt("SATSAVI_BENCH_ITER", 5);

    public SqliteVsSatsaviTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviVsSqlite_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);

        _satsavi = DbHelper.OpenFile(Path.Combine(_tempDir, "satsavi.db"));

        var sqlitePath = Path.Combine(_tempDir, "sqlite.db");
        _sqlite = new SqliteConnection($"Data Source={sqlitePath}");
        _sqlite.Open();
    }

    public void Dispose()
    {
        try { _satsavi.Dispose(); } catch { }
        try { _sqlite.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); } catch { }
    }

    [Fact]
    public void Compare_BulkInsert()
    {
        PrintHeader("Bulk INSERT (single transaction)");

        const string ddl = "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT, price REAL, category TEXT, stock INTEGER)";
        SqliteExec(ddl);
        SatsaviExec(ddl);

        SqliteExec("CREATE INDEX idx_cat  ON products(category)");
        SqliteExec("CREATE INDEX idx_price ON products(price)");
        SatsaviExec("CREATE INDEX idx_cat  ON products(category)");
        SatsaviExec("CREATE INDEX idx_price ON products(price)");

        var sqliteMs = MeasureSetupSqlite("bulk-insert", () => BulkInsertSqlite(RowCount));
        var satsaviMs = MeasureSetupSatsavi("bulk-insert", () => BulkInsertSatsavi(RowCount));

        PrintComparison("bulk-insert", sqliteMs, satsaviMs, unit: "ms (setup)");
    }

    [Fact]
    public void Compare_ReadQueries()
    {
        PrintHeader($"READ queries – {RowCount:N0} rows");
        SeedProducts();

        CompareQuery("count(*)",
            "SELECT COUNT(*) FROM products");

        CompareQuery("indexed equality",
            "SELECT id, name, price FROM products WHERE category = 'Cat_10'");

        CompareQuery("indexed range + ORDER + LIMIT",
            "SELECT id, name, price FROM products WHERE price BETWEEN 20 AND 70 ORDER BY price DESC LIMIT 100");

        CompareQuery("full-scan filter",
            "SELECT id, stock FROM products WHERE stock = 500");

        CompareQuery("top-k ORDER LIMIT 50",
            "SELECT id, price FROM products ORDER BY price DESC LIMIT 50");

        CompareQuery("GROUP BY category",
            "SELECT category, COUNT(*) as cnt FROM products GROUP BY category ORDER BY cnt DESC");

        CompareQuery("complex WHERE + ORDER",
            "SELECT * FROM products WHERE category = 'Cat_10' AND price > 30 AND stock < 800 ORDER BY price");
    }

    [Fact]
    public void Compare_JoinAggregate()
    {
        PrintHeader($"JOIN + aggregate – {RowCount:N0} product rows");
        SeedProducts();
        SeedOrders();
        SeedCustomers();

        CompareQuery("2-way JOIN aggregate",
            @"SELECT c.region, COUNT(*) as orders, SUM(o.total) as revenue
              FROM customers c
              JOIN orders o ON o.customer_id = c.id
              GROUP BY c.region
              ORDER BY revenue DESC");

        CompareQuery("3-way JOIN aggregate",
            @"SELECT c.region, p.category, COUNT(*) as cnt, SUM(o.total) as total
              FROM customers c
              JOIN orders o ON c.id = o.customer_id
              JOIN products p ON o.product_id = p.id
              WHERE o.total > 50
              GROUP BY c.region, p.category
              ORDER BY total DESC");

        CompareQuery("LEFT JOIN + HAVING",
            @"SELECT p.id, p.name, COUNT(o.id) as order_count
              FROM products p
              LEFT JOIN orders o ON p.id = o.product_id
              GROUP BY p.id
              HAVING COUNT(o.id) > 0
              ORDER BY order_count DESC
              LIMIT 500");
    }

    [Fact]
    public void Compare_DML()
    {
        PrintHeader($"DML – {RowCount:N0} rows");
        SeedProducts();
        SeedOrders();

        CompareMutation("UPDATE indexed",
            "UPDATE products SET stock = stock + 1 WHERE category = 'Cat_10'");

        CompareMutation("DELETE by index",
            "DELETE FROM orders WHERE customer_id = 1");
    }

    [Fact]
    public void Compare_SubqueriesAndCTE()
    {
        PrintHeader($"Subqueries – {RowCount:N0} rows");
        SeedProducts();
        SeedOrders();
        SeedCustomers();

        CompareQuery("IN subquery",
            @"SELECT id, name, price FROM products
              WHERE category IN (SELECT DISTINCT category FROM products WHERE price > 60)
              LIMIT 1000");

        CompareQuery("correlated subquery",
            @"SELECT p.id, p.name,
                     (SELECT COUNT(*) FROM orders WHERE product_id = p.id) as cnt
              FROM products p
              WHERE p.price > 40
              LIMIT 500");

        CompareQuery("derived table join",
            @"SELECT c.id, c.region, s.order_total
              FROM customers c
              JOIN (SELECT customer_id, SUM(total) as order_total
                    FROM orders GROUP BY customer_id) s
                ON c.id = s.customer_id
              WHERE s.order_total > 1000
              LIMIT 500");
    }

    [Fact]
    public void Compare_Sorting()
    {
        PrintHeader($"Sorting – {RowCount:N0} rows");
        SeedProducts();

        CompareQuery("ORDER by indexed col DESC LIMIT 500",
            "SELECT id, price FROM products ORDER BY price DESC LIMIT 500");

        CompareQuery("ORDER multi-column LIMIT 5000",
            "SELECT id, category, price, stock FROM products ORDER BY category ASC, price DESC LIMIT 5000");

        CompareQuery("ORDER computed expr LIMIT 1000",
            "SELECT id, category, price, stock FROM products ORDER BY (price * stock) DESC LIMIT 1000");
    }

    [Fact]
    public void Compare_ClauseMatrix()
    {
        PrintHeader($"Clause matrix – {RowCount:N0} product rows");
        SeedProducts();
        SeedOrders();
        SeedCustomers();

        CompareQuery("WHERE indexed + residual",
            "SELECT id, name, price FROM products WHERE category = 'Cat_10' AND stock BETWEEN 100 AND 700 AND price > 30 ORDER BY id LIMIT 250");

        CompareQuery("WHERE OR disjunction",
            "SELECT id, category, stock FROM products WHERE category = 'Cat_10' OR category = 'Cat_20' OR stock = 777 ORDER BY id LIMIT 500");

        CompareQuery("WHERE IN literal list",
            "SELECT id, category, price FROM products WHERE category IN ('Cat_3','Cat_7','Cat_11','Cat_19') ORDER BY category, id LIMIT 500");

        CompareQuery("WHERE expression predicate",
            "SELECT id, price, stock FROM products WHERE (stock + id) % 97 = 0 ORDER BY id LIMIT 500");

        CompareQuery("DISTINCT single column",
            "SELECT DISTINCT category FROM products ORDER BY category");

        CompareQuery("GROUP BY + HAVING",
            @"SELECT category, COUNT(*) cnt, AVG(price) avg_price
              FROM products
              GROUP BY category
              HAVING COUNT(*) > 50 AND AVG(price) > 25
              ORDER BY avg_price DESC");

        CompareQuery("GROUP BY computed bucket",
            @"SELECT (stock / 100) bucket, COUNT(*) cnt, SUM(price) total_price
              FROM products
              GROUP BY (stock / 100)
              ORDER BY bucket");

        CompareQuery("ORDER range LIMIT OFFSET",
            "SELECT id, name, price FROM products WHERE price BETWEEN 15 AND 55 ORDER BY price DESC, id ASC LIMIT 200 OFFSET 100");

        CompareQuery("JOIN WHERE before aggregate",
            @"SELECT c.region, COUNT(*) cnt, SUM(o.total) total
              FROM orders o
              JOIN customers c ON c.id = o.customer_id
              WHERE o.total BETWEEN 100 AND 800
              GROUP BY c.region
              HAVING SUM(o.total) > 10000
              ORDER BY total DESC");

        CompareQuery("JOIN ORDER LIMIT",
            @"SELECT o.id, c.region, p.category, o.total
              FROM orders o
              JOIN customers c ON c.id = o.customer_id
              JOIN products p ON p.id = o.product_id
              WHERE o.total > 500
              ORDER BY o.total DESC, o.id ASC
              LIMIT 500");

        CompareQuery("EXISTS correlated",
            @"SELECT p.id, p.category
              FROM products p
              WHERE EXISTS (SELECT 1 FROM orders o WHERE o.product_id = p.id AND o.total > 900)
              ORDER BY p.id
              LIMIT 500");

        CompareQuery("scalar correlated subquery",
            @"SELECT p.id,
                     (SELECT SUM(o.total) FROM orders o WHERE o.product_id = p.id) total
              FROM products p
              WHERE p.category = 'Cat_10'
              ORDER BY total DESC
              LIMIT 250");
    }

    [Fact]
    public void Diagnose_ComplexQueryBreakdown()
    {
        PrintHeader($"Complex query breakdown – {RowCount:N0} product rows");
        SeedProducts();
        SeedOrders();
        SeedCustomers();

        DiagnoseQuery("full-scan filter",
            "SELECT id, stock FROM products WHERE stock = 500");

        DiagnoseQuery("ORDER multi-column LIMIT 5000",
            "SELECT id, category, price, stock FROM products ORDER BY category ASC, price DESC LIMIT 5000");

        DiagnoseQuery("2-way JOIN aggregate",
            @"SELECT c.region, COUNT(*) as orders, SUM(o.total) as revenue
              FROM customers c
              JOIN orders o ON o.customer_id = c.id
              GROUP BY c.region
              ORDER BY revenue DESC");

        DiagnoseQuery("derived table join",
            @"SELECT c.id, c.region, s.order_total
              FROM customers c
              JOIN (SELECT customer_id, SUM(total) as order_total
                    FROM orders GROUP BY customer_id) s
                ON c.id = s.customer_id
              WHERE s.order_total > 1000
              LIMIT 500");
    }

    // ── Seeding helpers ───────────────────────────────────────────────────────

    private bool _productsSeeded;
    private bool _ordersSeeded;
    private bool _customersSeeded;

    private void SeedProducts()
    {
        if (_productsSeeded) return;
        _productsSeeded = true;

        const string ddl = "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT, price REAL, category TEXT, stock INTEGER)";
        SqliteExec(ddl);
        SatsaviExec(ddl);
        SqliteExec("CREATE INDEX idx_cat   ON products(category)");
        SqliteExec("CREATE INDEX idx_price ON products(price)");
        SatsaviExec("CREATE INDEX idx_cat   ON products(category)");
        SatsaviExec("CREATE INDEX idx_price ON products(price)");

        BulkInsertSqlite(RowCount);
        BulkInsertSatsavi(RowCount);
    }

    private void SeedOrders()
    {
        if (_ordersSeeded) return;
        _ordersSeeded = true;

        const string ddl = "CREATE TABLE orders (id INTEGER PRIMARY KEY, product_id INTEGER, customer_id INTEGER, total REAL)";
        SqliteExec(ddl);
        SatsaviExec(ddl);
        SqliteExec("CREATE INDEX idx_ord_prod ON orders(product_id)");
        SqliteExec("CREATE INDEX idx_ord_cust ON orders(customer_id)");
        SatsaviExec("CREATE INDEX idx_ord_prod ON orders(product_id)");
        SatsaviExec("CREATE INDEX idx_ord_cust ON orders(customer_id)");

        var orderCount = Math.Min(RowCount * 2, 200_000);

        // SQLite
        using (var tx = _sqlite.BeginTransaction())
        {
            using var cmd = _sqlite.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO orders VALUES ($id,$pid,$cid,$tot)";
            var pId  = cmd.Parameters.Add("$id",  SqliteType.Integer);
            var pPid = cmd.Parameters.Add("$pid", SqliteType.Integer);
            var pCid = cmd.Parameters.Add("$cid", SqliteType.Integer);
            var pTot = cmd.Parameters.Add("$tot", SqliteType.Real);
            for (int i = 1; i <= orderCount; i++)
            {
                pId.Value  = i;
                pPid.Value = (i % RowCount) + 1;
                pCid.Value = (i % 10_000) + 1;
                pTot.Value = 15.0 + (i % 500) * 2.5;
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        // SatsaviDB
        SatsaviExec("BEGIN");
        using (var cmd = _satsavi.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO orders VALUES (?1,?2,?3,?4)";
            var pId  = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
            var pPid = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
            var pCid = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
            var pTot = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
            cmd.Prepare();
            for (int i = 1; i <= orderCount; i++)
            {
                pId.SetInt64(i);
                pPid.SetInt64((i % RowCount) + 1);
                pCid.SetInt64((i % 10_000) + 1);
                pTot.SetDouble(15.0 + (i % 500) * 2.5);
                cmd.ExecuteNonQuery();
            }
        }
        SatsaviExec("COMMIT");
    }

    private void SeedCustomers()
    {
        if (_customersSeeded) return;
        _customersSeeded = true;

        const string ddl = "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT, region TEXT)";
        SqliteExec(ddl);
        SatsaviExec(ddl);

        const int n = 10_000;

        using (var tx = _sqlite.BeginTransaction())
        {
            using var cmd = _sqlite.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO customers VALUES ($id,$name,$region)";
            var pId  = cmd.Parameters.Add("$id",     SqliteType.Integer);
            var pNm  = cmd.Parameters.Add("$name",   SqliteType.Text);
            var pReg = cmd.Parameters.Add("$region", SqliteType.Text);
            for (int i = 1; i <= n; i++)
            {
                pId.Value  = i;
                pNm.Value  = $"Customer_{i}";
                pReg.Value = $"Region_{i % 10}";
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }

        SatsaviExec("BEGIN");
        using (var cmd = _satsavi.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO customers VALUES (?1,?2,?3)";
            var pId  = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
            var pNm  = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
            var pReg = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
            cmd.Prepare();
            for (int i = 1; i <= n; i++)
            {
                pId.SetInt64(i);
                pNm.SetText($"Customer_{i}");
                pReg.SetText($"Region_{i % 10}");
                cmd.ExecuteNonQuery();
            }
        }
        SatsaviExec("COMMIT");
    }

    private void BulkInsertSqlite(int count)
    {
        using var tx = _sqlite.BeginTransaction();
        using var cmd = _sqlite.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO products VALUES ($id,$name,$price,$cat,$stock)";
        var pId    = cmd.Parameters.Add("$id",    SqliteType.Integer);
        var pName  = cmd.Parameters.Add("$name",  SqliteType.Text);
        var pPrice = cmd.Parameters.Add("$price", SqliteType.Real);
        var pCat   = cmd.Parameters.Add("$cat",   SqliteType.Text);
        var pStock = cmd.Parameters.Add("$stock", SqliteType.Integer);
        for (int id = 1; id <= count; id++)
        {
            pId.Value    = id;
            pName.Value  = $"Product_{id}";
            pPrice.Value = 10.0 + (id % 200) * 0.25;
            pCat.Value   = $"Cat_{id % 50}";
            pStock.Value = id % 1000;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    private void BulkInsertSatsavi(int count)
    {
        SatsaviExec("BEGIN");
        using var cmd = _satsavi.CreateCommand();
        cmd.CommandText = "INSERT INTO products VALUES (?1,?2,?3,?4,?5)";
        var pId    = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
        var pName  = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
        var pPrice = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
        var pCat   = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
        var pStock = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 5 });
        cmd.Prepare();
        for (int id = 1; id <= count; id++)
        {
            pId.SetInt64(id);
            pName.SetText($"Product_{id}");
            pPrice.SetDouble(10.0 + (id % 200) * 0.25);
            pCat.SetText($"Cat_{id % 50}");
            pStock.SetInt64(id % 1000);
            cmd.ExecuteNonQuery();
        }
        SatsaviExec("COMMIT");
    }

    // ── Measurement helpers ───────────────────────────────────────────────────

    private record BenchResult(double MinMs, double AvgMs, double MaxMs, int Rows, long AvgAllocBytes, double AvgGen0);

    private BenchResult BenchmarkSqlite(string sql)
    {
        // warm-up
        SqliteQueryRows(sql);

        var runs = new List<(double ms, int rows, long alloc, int gen0)>(Iterations);
        for (int i = 0; i < Iterations; i++)
        {
            ForceGc();
            var before = GcSnap();
            var sw = Stopwatch.StartNew();
            int rows = SqliteQueryRows(sql);
            sw.Stop();
            var after = GcSnap();
            runs.Add((sw.Elapsed.TotalMilliseconds, rows,
                      Math.Max(0L, after.alloc - before.alloc),
                      after.gen0 - before.gen0));
        }
        return new BenchResult(
            runs.Min(r => r.ms), runs.Average(r => r.ms), runs.Max(r => r.ms),
            runs[^1].rows, (long)runs.Average(r => r.alloc), runs.Average(r => r.gen0));
    }

    private BenchResult BenchmarkSatsavi(string sql)
    {
        SatsaviQueryRows(sql); // warm-up

        var runs = new List<(double ms, int rows, long alloc, int gen0)>(Iterations);
        for (int i = 0; i < Iterations; i++)
        {
            ForceGc();
            var before = GcSnap();
            var sw = Stopwatch.StartNew();
            int rows = SatsaviQueryRows(sql);
            sw.Stop();
            var after = GcSnap();
            runs.Add((sw.Elapsed.TotalMilliseconds, rows,
                      Math.Max(0L, after.alloc - before.alloc),
                      after.gen0 - before.gen0));
        }
        return new BenchResult(
            runs.Min(r => r.ms), runs.Average(r => r.ms), runs.Max(r => r.ms),
            runs[^1].rows, (long)runs.Average(r => r.alloc), runs.Average(r => r.gen0));
    }

    private double MeasureSetupSqlite(string label, Action action)
    {
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        _out.WriteLine($"  [SQLite]   {label}: {sw.ElapsedMilliseconds} ms");
        return sw.Elapsed.TotalMilliseconds;
    }

    private double MeasureSetupSatsavi(string label, Action action)
    {
        var sw = Stopwatch.StartNew();
        action();
        sw.Stop();
        _out.WriteLine($"  [SatsaviDB] {label}: {sw.ElapsedMilliseconds} ms");
        return sw.Elapsed.TotalMilliseconds;
    }

    private void CompareQuery(string label, string sql)
    {
        var sq = BenchmarkSqlite(sql);
        var sa = BenchmarkSatsavi(sql);
        PrintRow(label, sq, sa);
    }

    private void DiagnoseQuery(string label, string sql)
    {
        SqliteQueryRows(sql);
        SatsaviQueryRows(sql);

        var sqlite = DiagnoseSqlite(sql);
        var satsavi = DiagnoseSatsavi(sql);
        var ratio = sqlite.TotalMs > 0 ? satsavi.TotalMs / sqlite.TotalMs : double.NaN;

        _out.WriteLine(
            $"  {label,-32} | rows {sqlite.Rows,6} | ratio {ratio,6:N2}x | " +
            $"SQLite total {sqlite.TotalMs,7:N2} ms alloc {sqlite.AllocBytes / 1024.0,7:N1}KB | " +
            $"Satsavi total {satsavi.TotalMs,7:N2} ms prep {satsavi.PrepareMs,6:N2} ms " +
            $"first {satsavi.FirstRowMs,6:N2} ms read {satsavi.ReadMs,7:N2} ms " +
            $"ops {satsavi.OpCount,4} alloc {satsavi.AllocBytes / 1024.0,7:N1}KB");
    }

    private void CompareMutation(string label, string sql)
    {
        ForceGc();
        var sqBefore = GcSnap();
        var sqSw = Stopwatch.StartNew();
        SqliteExec(sql);
        sqSw.Stop();
        var sqAfter = GcSnap();

        ForceGc();
        var saBefore = GcSnap();
        var saSw = Stopwatch.StartNew();
        SatsaviExec(sql);
        saSw.Stop();
        var saAfter = GcSnap();

        var sqliteMs  = sqSw.Elapsed.TotalMilliseconds;
        var satsaviMs = saSw.Elapsed.TotalMilliseconds;
        var ratio = sqliteMs > 0 ? satsaviMs / sqliteMs : double.NaN;
        var winner = ratio < 1.0 ? "SatsaviDB faster" : ratio > 1.0 ? "SQLite faster" : "tie";
        _out.WriteLine(
            $"  {label,-40} | SQLite {sqliteMs,7:N1} ms  SatsaviDB {satsaviMs,7:N1} ms  ratio {ratio:N2}x  [{winner}]  " +
            $"alloc SQLite {sqAfter.alloc - sqBefore.alloc,8:N0} B  SatsaviDB {saAfter.alloc - saBefore.alloc,8:N0} B");
    }

    private static void PrintComparison(string label, double sqliteMs, double satsaviMs, string unit)
    {
        var ratio = sqliteMs > 0 ? satsaviMs / sqliteMs : double.NaN;
        var winner = ratio < 1.0 ? "SatsaviDB faster" : ratio > 1.0 ? "SQLite faster" : "tie";
        Console.WriteLine($"  {label,-40} | SQLite {sqliteMs,7:N1} {unit}  SatsaviDB {satsaviMs,7:N1} {unit}  ratio {ratio:N2}x  [{winner}]");
    }

    private void PrintRow(string label, BenchResult sq, BenchResult sa)
    {
        var ratio = sq.AvgMs > 0 ? sa.AvgMs / sq.AvgMs : double.NaN;
        var winner = ratio < 0.95 ? "✓ SatsaviDB" : ratio > 1.05 ? "✓ SQLite" : "≈ tie";
        _out.WriteLine(
            $"  {label,-42} | rows {sq.Rows,6} " +
            $"| SQLite avg {sq.AvgMs,7:N2} ms (min {sq.MinMs:N2} max {sq.MaxMs:N2}) " +
            $"| SatsaviDB avg {sa.AvgMs,7:N2} ms (min {sa.MinMs:N2} max {sa.MaxMs:N2}) " +
            $"| ratio {ratio:N2}x  [{winner}]" +
            $"  alloc SQLite {sq.AvgAllocBytes / 1024.0:N1}KB  SatsaviDB {sa.AvgAllocBytes / 1024.0:N1}KB");
    }

    private void PrintHeader(string title)
    {
        _out.WriteLine("");
        _out.WriteLine($"══════════════════════════════════════════════════════════");
        _out.WriteLine($"  {title}");
        _out.WriteLine($"  {Iterations} iterations × {RowCount:N0} rows  (env: SATSAVI_BENCH_ROWS / SATSAVI_BENCH_ITER)");
        _out.WriteLine($"══════════════════════════════════════════════════════════");
    }

    // ── Low-level helpers ─────────────────────────────────────────────────────

    private void SqliteExec(string sql)
    {
        using var cmd = _sqlite.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void SatsaviExec(string sql) => DbHelper.Exec(_satsavi, sql);

    private int SqliteQueryRows(string sql)
    {
        using var cmd = _sqlite.CreateCommand();
        cmd.CommandText = sql;
        using var rdr = cmd.ExecuteReader();
        int rows = 0;
        while (rdr.Read())
        {
            for (int c = 0; c < rdr.FieldCount; c++) _ = rdr.GetValue(c);
            rows++;
        }
        return rows;
    }

    private int SatsaviQueryRows(string sql)
    {
        using var cmd = _satsavi.CreateCommand();
        cmd.CommandText = sql;
        using var rdr = cmd.ExecuteReader();
        int rows = 0;
        while (rdr.Read())
        {
            for (int c = 0; c < rdr.FieldCount; c++) _ = rdr.GetValue(c);
            rows++;
        }
        return rows;
    }

    private record PhaseResult(
        double PrepareMs,
        double FirstRowMs,
        double ReadMs,
        double TotalMs,
        int Rows,
        long AllocBytes,
        int OpCount);

    private PhaseResult DiagnoseSqlite(string sql)
    {
        ForceGc();
        var before = GcSnap();
        var totalSw = Stopwatch.StartNew();
        var prepSw = Stopwatch.StartNew();
        using var cmd = _sqlite.CreateCommand();
        cmd.CommandText = sql;
        cmd.Prepare();
        prepSw.Stop();

        using var rdr = cmd.ExecuteReader();
        var firstSw = Stopwatch.StartNew();
        bool hasRow = rdr.Read();
        firstSw.Stop();

        int rows = 0;
        var readSw = Stopwatch.StartNew();
        if (hasRow)
        {
            ConsumeSqliteRow(rdr);
            rows = 1;
            while (rdr.Read())
            {
                ConsumeSqliteRow(rdr);
                rows++;
            }
        }
        readSw.Stop();
        totalSw.Stop();
        var after = GcSnap();
        return new PhaseResult(prepSw.Elapsed.TotalMilliseconds, firstSw.Elapsed.TotalMilliseconds,
            readSw.Elapsed.TotalMilliseconds, totalSw.Elapsed.TotalMilliseconds, rows,
            Math.Max(0L, after.alloc - before.alloc), 0);
    }

    private PhaseResult DiagnoseSatsavi(string sql)
    {
        ForceGc();
        var before = GcSnap();
        var totalSw = Stopwatch.StartNew();
        var prepSw = Stopwatch.StartNew();
        using var stmt = _satsavi.Prepare(sql);
        prepSw.Stop();

        var firstSw = Stopwatch.StartNew();
        var first = stmt.Step();
        firstSw.Stop();

        int rows = 0;
        var readSw = Stopwatch.StartNew();
        if (first == StepResult.Row)
        {
            ConsumeSatsaviRow(stmt);
            rows = 1;
            while (stmt.Step() == StepResult.Row)
            {
                ConsumeSatsaviRow(stmt);
                rows++;
            }
        }
        readSw.Stop();
        totalSw.Stop();
        var after = GcSnap();
        return new PhaseResult(prepSw.Elapsed.TotalMilliseconds, firstSw.Elapsed.TotalMilliseconds,
            readSw.Elapsed.TotalMilliseconds, totalSw.Elapsed.TotalMilliseconds, rows,
            Math.Max(0L, after.alloc - before.alloc), GetVdbeOpCount(stmt));
    }

    private static void ConsumeSqliteRow(SqliteDataReader rdr)
    {
        for (int c = 0; c < rdr.FieldCount; c++) _ = rdr.GetValue(c);
    }

    private static void ConsumeSatsaviRow(SatsaviStatement stmt)
    {
        for (int c = 0; c < stmt.ColumnCount; c++) _ = stmt.ColumnValue(c);
    }

    private static int GetVdbeOpCount(SatsaviStatement stmt)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var vdbe = typeof(SatsaviStatement).GetField("_v", flags)?.GetValue(stmt);
        return vdbe is Vdbe.Vdbe v ? v.NOp : 0;
    }

    private static (long alloc, int gen0) GcSnap() =>
        (GC.GetAllocatedBytesForCurrentThread(), GC.CollectionCount(0));

    private static void ForceGc()
    {
        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);
    }

    private static int ReadPositiveInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;
}
