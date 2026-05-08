using System.Diagnostics;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests;

/// <summary>
/// Clause-by-clause performance benchmark: SatsaviDB vs SQLite.
/// Covers every major SQL clause, reports min/avg/max, allocation, and a ratio.
/// Env vars: SATSAVI_CLAUSE_ROWS (default 10_000), SATSAVI_CLAUSE_ITERS (default 5).
/// </summary>
public sealed class ClausePerformanceTests : IDisposable
{
    // ── tuneable knobs ────────────────────────────────────────────────────
    private static readonly int N = ReadEnv("SATSAVI_CLAUSE_ROWS", 10_000);
    private static readonly int Iters = ReadEnv("SATSAVI_CLAUSE_ITERS", 5);

    private readonly ITestOutputHelper _out;

    // SatsaviDB
    private readonly string _satsaviDir;
    private readonly SatsaviConnection _satsavi;

    // SQLite
    private readonly string _sqliteDir;
    private readonly SqliteConnection _sqlite;

    // ── ctor / teardown ───────────────────────────────────────────────────
    public ClausePerformanceTests(ITestOutputHelper output)
    {
        _out = output;

        _satsaviDir = TempDir("Satsavi");
        _satsavi = DbHelper.OpenFile(Path.Combine(_satsaviDir, "bench.db"));

        _sqliteDir = TempDir("SQLite");
        _sqlite = new SqliteConnection($"Data Source={Path.Combine(_sqliteDir, "bench.db")}");
        _sqlite.Open();

        Populate();
    }

    public void Dispose()
    {
        try { _satsavi.Dispose(); } catch { }
        try { _sqlite.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_satsaviDir); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_sqliteDir); } catch { }
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  BENCHMARK GROUPS
    // ═══════════════════════════════════════════════════════════════════════

    [Fact]
    public void Benchmark_SELECT_Clauses()
    {
        Header("SELECT clauses");

        Compare("SELECT *  (full scan)",
            "SELECT * FROM products");

        Compare("SELECT cols  (projection)",
            "SELECT id, name, price FROM products");

        Compare("SELECT DISTINCT category",
            "SELECT DISTINCT category FROM products");

        Compare("SELECT computed expr  (price*1.2)",
            "SELECT id, price * 1.2 AS marked FROM products");

        Compare("SELECT CASE WHEN",
            "SELECT id, CASE WHEN price < 30 THEN 'low' WHEN price < 60 THEN 'mid' ELSE 'high' END grade FROM products");
    }

    [Fact]
    public void Benchmark_WHERE_Clauses()
    {
        Header("WHERE clauses");

        Compare("WHERE equality (indexed)",
            "SELECT id FROM products WHERE category = 'Cat_10'");

        Compare("WHERE equality (non-indexed stock=500)",
            "SELECT id FROM products WHERE stock = 500");

        Compare("WHERE range BETWEEN (indexed price)",
            "SELECT id, price FROM products WHERE price BETWEEN 20 AND 70");

        Compare("WHERE OR  (two categories)",
            "SELECT id FROM products WHERE category = 'Cat_10' OR category = 'Cat_20'");

        Compare("WHERE AND  (multi-predicate)",
            "SELECT id FROM products WHERE category = 'Cat_10' AND price > 30 AND stock < 800");

        Compare("WHERE LIKE  (prefix scan)",
            "SELECT id FROM products WHERE name LIKE 'Prod001%'");

        Compare("WHERE IN (literal list)",
            "SELECT id FROM products WHERE category IN ('Cat_1','Cat_2','Cat_3','Cat_4','Cat_5')");

        Compare("WHERE IS NULL",
            "SELECT id FROM products WHERE category IS NULL");

        Compare("WHERE arithmetic predicate (non-sargable)",
            "SELECT id FROM products WHERE (stock * 2) > 1000");
    }

    [Fact]
    public void Benchmark_ORDER_BY_Clauses()
    {
        Header("ORDER BY clauses");

        Compare("ORDER BY indexed col ASC (price)",
            "SELECT id, price FROM products ORDER BY price ASC LIMIT 1000");

        Compare("ORDER BY indexed col DESC",
            "SELECT id, price FROM products ORDER BY price DESC LIMIT 1000");

        Compare("ORDER BY non-indexed col (name)",
            "SELECT id, name FROM products ORDER BY name ASC LIMIT 1000");

        Compare("ORDER BY multi-col",
            "SELECT id, category, price FROM products ORDER BY category ASC, price DESC LIMIT 2000");

        Compare("ORDER BY computed expression",
            "SELECT id FROM products ORDER BY (price * stock) DESC LIMIT 500");

        Compare("TOP-K  (LIMIT without offset, large N)",
            $"SELECT id, price FROM products ORDER BY price DESC LIMIT {Math.Min(500, N)}");
    }

    [Fact]
    public void Benchmark_GROUP_BY_Clauses()
    {
        Header("GROUP BY / HAVING clauses");

        Compare("GROUP BY single col  COUNT",
            "SELECT category, COUNT(*) FROM products GROUP BY category");

        Compare("GROUP BY single col  multi-agg",
            "SELECT category, COUNT(*), AVG(price), MAX(price), MIN(price), SUM(stock) FROM products GROUP BY category");

        Compare("GROUP BY multi-col",
            "SELECT category, stock % 100 bucket, COUNT(*), SUM(price) FROM products GROUP BY category, stock % 100");

        Compare("HAVING filter on agg",
            "SELECT category, COUNT(*) cnt FROM products GROUP BY category HAVING COUNT(*) > 100");

        Compare("GROUP BY + ORDER BY + LIMIT",
            "SELECT category, COUNT(*) cnt, AVG(price) avg_price FROM products GROUP BY category ORDER BY cnt DESC LIMIT 20");

        Compare("Aggregate no GROUP BY (whole table)",
            "SELECT COUNT(*), AVG(price), MAX(price), MIN(price), SUM(stock) FROM products");
    }

    [Fact]
    public void Benchmark_LIMIT_OFFSET_Clauses()
    {
        Header("LIMIT / OFFSET clauses");

        Compare("LIMIT only (10)",
            "SELECT * FROM products LIMIT 10");

        Compare("LIMIT 100 OFFSET 0",
            "SELECT id, price FROM products ORDER BY price LIMIT 100 OFFSET 0");

        Compare("LIMIT 100 OFFSET 1000  (page 11)",
            "SELECT id, price FROM products ORDER BY price LIMIT 100 OFFSET 1000");

        Compare("LIMIT 100 OFFSET 5000  (deep page)",
            "SELECT id, price FROM products ORDER BY price LIMIT 100 OFFSET 5000");

        Compare("LIMIT 100 OFFSET 9000  (near-end page)",
            $"SELECT id, price FROM products ORDER BY price LIMIT 100 OFFSET {Math.Max(0, N - 1000)}");
    }

    [Fact]
    public void Benchmark_JOIN_Clauses()
    {
        Header("JOIN clauses");

        Compare("INNER JOIN (FK lookup)",
            "SELECT c.name, o.total FROM customers c INNER JOIN orders o ON c.id = o.customer_id LIMIT 2000");

        Compare("LEFT JOIN (NULLs expected)",
            "SELECT p.id, COUNT(o.id) FROM products p LEFT JOIN orders o ON p.id = o.product_id GROUP BY p.id LIMIT 1000");

        Compare("3-way JOIN + agg",
            "SELECT c.region, p.category, COUNT(*) cnt, SUM(o.total) tot " +
            "FROM customers c JOIN orders o ON c.id = o.customer_id JOIN products p ON o.product_id = p.id " +
            "GROUP BY c.region, p.category ORDER BY tot DESC LIMIT 50");

        Compare("CROSS JOIN (cartesian, limited)",
            "SELECT p.category, c.region FROM " +
            "(SELECT DISTINCT category FROM products LIMIT 10) p " +
            "CROSS JOIN (SELECT DISTINCT region FROM customers LIMIT 5) c");
    }

    [Fact]
    public void Benchmark_Subquery_Clauses()
    {
        Header("Subquery clauses");

        Compare("Scalar correlated subquery",
            "SELECT p.id, p.name, (SELECT COUNT(*) FROM orders WHERE product_id = p.id) cnt " +
            "FROM products p WHERE p.price > 40 LIMIT 200");

        Compare("IN subquery",
            "SELECT id, name FROM products WHERE category IN (SELECT DISTINCT category FROM products WHERE price > 60) LIMIT 500");

        Compare("NOT IN subquery",
            "SELECT id, name FROM products WHERE category NOT IN (SELECT DISTINCT category FROM products WHERE price < 20) LIMIT 500");

        Compare("EXISTS subquery",
            "SELECT id, name FROM products p WHERE EXISTS (SELECT 1 FROM orders WHERE product_id = p.id) LIMIT 500");

        Compare("Derived table (inline view)",
            "SELECT category, avg_price FROM " +
            "(SELECT category, AVG(price) avg_price, COUNT(*) cnt FROM products GROUP BY category) sub " +
            "WHERE cnt > 100 ORDER BY avg_price DESC");
    }

    [Fact]
    public void Benchmark_UNION_Clauses()
    {
        Header("UNION / compound clauses");

        Compare("UNION ALL  (same table two halves)",
            "SELECT id, price FROM products WHERE price < 30 " +
            "UNION ALL " +
            "SELECT id, price FROM products WHERE price >= 30 LIMIT 2000");

        Compare("UNION  (dedup)",
            "SELECT category FROM products WHERE price < 30 " +
            "UNION " +
            "SELECT category FROM products WHERE price >= 70");

        Compare("INTERSECT",
            "SELECT category FROM products WHERE price < 50 " +
            "INTERSECT " +
            "SELECT category FROM products WHERE stock > 200");

        Compare("EXCEPT",
            "SELECT category FROM products " +
            "EXCEPT " +
            "SELECT category FROM products WHERE price > 80");
    }

    [Fact]
    public void Benchmark_CTE_Clauses()
    {
        Header("CTE (WITH) clauses");

        Compare("Simple CTE (non-recursive)",
            "WITH cheap AS (SELECT id, name, price FROM products WHERE price < 30) " +
            "SELECT * FROM cheap ORDER BY price LIMIT 500");

        Compare("CTE used twice (materialization check)",
            "WITH stats AS (SELECT category, AVG(price) avg_p FROM products GROUP BY category) " +
            "SELECT p.id, p.price, s.avg_p " +
            "FROM products p JOIN stats s ON p.category = s.category " +
            "WHERE p.price > s.avg_p LIMIT 500");

        Compare("Chained CTEs",
            "WITH cats AS (SELECT DISTINCT category FROM products), " +
            "     cat_stats AS (SELECT p.category, COUNT(*) cnt, AVG(price) avg_p FROM products p GROUP BY p.category) " +
            "SELECT c.category, cs.cnt, cs.avg_p FROM cats c JOIN cat_stats cs ON c.category = cs.category ORDER BY cs.cnt DESC");
    }

    [Fact]
    public void Benchmark_Window_Functions()
    {
        Header("Window functions");

        Compare("ROW_NUMBER() OVER (PARTITION BY ORDER BY)",
            "SELECT id, region, amount, ROW_NUMBER() OVER (PARTITION BY region ORDER BY amount DESC) rn FROM sales LIMIT 2000");

        Compare("RANK() OVER (PARTITION BY ORDER BY)",
            "SELECT id, region, amount, RANK() OVER (PARTITION BY region ORDER BY amount DESC) rnk FROM sales LIMIT 2000");

        Compare("SUM running total OVER (PARTITION BY ORDER BY)",
            "SELECT id, region, amount, SUM(amount) OVER (PARTITION BY region ORDER BY id) running FROM sales LIMIT 2000");

        Compare("LAG() OVER",
            "SELECT id, region, amount, LAG(amount, 1, 0) OVER (PARTITION BY region ORDER BY id) prev FROM sales LIMIT 2000");

        Compare("NTILE(4) OVER (ORDER BY)",
            "SELECT id, amount, NTILE(4) OVER (ORDER BY amount) quartile FROM sales LIMIT 2000");

        Compare("Window no-partition running sum",
            "SELECT id, amount, SUM(amount) OVER (ORDER BY id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) total FROM sales LIMIT 1000");
    }

    [Fact]
    public void Benchmark_DML_Operations()
    {
        Header("DML – INSERT / UPDATE / DELETE");

        // ── INSERT ──────────────────────────────────────────────────────
        var batchSize = Math.Min(N, 5_000);
        int nextId = N + 1;

        MeasureMutation("INSERT single-row (prepared, batched)",
            satsaviAction: () =>
            {
                // Clean up first so re-runs don't hit UNIQUE conflicts
                ExecSatsavi($"DELETE FROM products WHERE id >= {nextId}");
                ExecSatsavi("BEGIN");
                using var cmd = _satsavi.CreateCommand();
                cmd.CommandText = "INSERT OR REPLACE INTO products VALUES (?1, ?2, ?3, ?4, ?5)";
                var p1 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                var p2 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                var p3 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
                var p4 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
                var p5 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 5 });
                cmd.Prepare();
                for (int i = 0; i < batchSize; i++)
                {
                    int id = nextId + i;
                    p1.SetInt64(id); p2.SetText($"Ins_{id}"); p3.SetDouble(id % 100 + 0.5);
                    p4.SetText($"Cat_{id % 50}"); p5.SetInt64(id % 1000);
                    cmd.ExecuteNonQuery();
                }
                ExecSatsavi("COMMIT");
            },
            sqliteAction: () =>
            {
                ExecSqlite($"DELETE FROM products WHERE id >= {nextId}");
                ExecSqlite("BEGIN");
                using var cmd = _sqlite.CreateCommand();
                cmd.CommandText = "INSERT OR REPLACE INTO products VALUES (@id, @name, @price, @cat, @stock)";
                var p1 = cmd.Parameters.AddWithValue("@id", 0L);
                var p2 = cmd.Parameters.AddWithValue("@name", "");
                var p3 = cmd.Parameters.AddWithValue("@price", 0.0);
                var p4 = cmd.Parameters.AddWithValue("@cat", "");
                var p5 = cmd.Parameters.AddWithValue("@stock", 0L);
                cmd.Prepare();
                for (int i = 0; i < batchSize; i++)
                {
                    int id = nextId + i;
                    p1.Value = (long)id; p2.Value = $"Ins_{id}"; p3.Value = id % 100 + 0.5;
                    p4.Value = $"Cat_{id % 50}"; p5.Value = (long)(id % 1000);
                    cmd.ExecuteNonQuery();
                }
                ExecSqlite("COMMIT");
            });

        // ── UPDATE ──────────────────────────────────────────────────────
        MeasureMutation("UPDATE  indexed WHERE  (category = 'Cat_10')",
            satsaviAction: () =>
            {
                ExecSatsavi("UPDATE products SET stock = stock + 1 WHERE category = 'Cat_10'");
                ExecSatsavi("UPDATE products SET stock = stock - 1 WHERE category = 'Cat_10'");
            },
            sqliteAction: () =>
            {
                ExecSqlite("UPDATE products SET stock = stock + 1 WHERE category = 'Cat_10'");
                ExecSqlite("UPDATE products SET stock = stock - 1 WHERE category = 'Cat_10'");
            });

        MeasureMutation("UPDATE  full table scan",
            satsaviAction: () =>
            {
                ExecSatsavi("UPDATE products SET stock = stock + 0");
            },
            sqliteAction: () =>
            {
                ExecSqlite("UPDATE products SET stock = stock + 0");
            });

        // ── DELETE ──────────────────────────────────────────────────────
        int ordHighId = N * 2 + 10_000; // safely above the seeded order IDs
        MeasureMutation("DELETE  indexed WHERE",
            satsaviAction: () =>
            {
                ExecSatsavi($"DELETE FROM orders WHERE id > {ordHighId}");
                ExecSatsavi("BEGIN");
                ExecSatsavi($"INSERT INTO orders SELECT id + {ordHighId}, id % 1000 + 1, id % 500 + 1, 50.0 FROM products WHERE id <= 1000");
                ExecSatsavi("COMMIT");
                ExecSatsavi($"DELETE FROM orders WHERE id > {ordHighId}");
            },
            sqliteAction: () =>
            {
                ExecSqlite($"DELETE FROM orders WHERE id > {ordHighId}");
                ExecSqlite("BEGIN");
                ExecSqlite($"INSERT INTO orders SELECT id + {ordHighId}, id % 1000 + 1, id % 500 + 1, 50.0 FROM products WHERE id <= 1000");
                ExecSqlite("COMMIT");
                ExecSqlite($"DELETE FROM orders WHERE id > {ordHighId}");
            });
    }

    [Fact]
    public void Benchmark_Transaction_Patterns()
    {
        Header("Transaction patterns");

        var smallBatch = 100;
        var txCount = 10;

        // Single large transaction
        MeasureMutation("Single large txn  (1000 prepared INSERTs)",
            satsaviAction: () =>
            {
                ExecSatsavi("DELETE FROM tx_log");
                ExecSatsavi("BEGIN");
                using var cmd = _satsavi.CreateCommand();
                cmd.CommandText = "INSERT INTO tx_log VALUES (?1, ?2)";
                var p1 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                var p2 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                cmd.Prepare();
                for (int i = 1; i <= 1000; i++) { p1.SetInt64(i); p2.SetDouble(i * 1.5); cmd.ExecuteNonQuery(); }
                ExecSatsavi("COMMIT");
                ExecSatsavi("DELETE FROM tx_log");
            },
            sqliteAction: () =>
            {
                ExecSqlite("DELETE FROM tx_log");
                ExecSqlite("BEGIN");
                using var cmd = _sqlite.CreateCommand();
                cmd.CommandText = "INSERT INTO tx_log VALUES (@id, @v)";
                var p1 = cmd.Parameters.AddWithValue("@id", 0L);
                var p2 = cmd.Parameters.AddWithValue("@v", 0.0);
                cmd.Prepare();
                for (int i = 1; i <= 1000; i++) { p1.Value = (long)i; p2.Value = i * 1.5; cmd.ExecuteNonQuery(); }
                ExecSqlite("COMMIT");
                ExecSqlite("DELETE FROM tx_log");
            });

        // Many small transactions
        MeasureMutation($"{txCount} small txns  ({smallBatch} INSERTs each)",
            satsaviAction: () =>
            {
                ExecSatsavi("DELETE FROM tx_log");
                for (int tx = 0; tx < txCount; tx++)
                {
                    ExecSatsavi("BEGIN");
                    using var cmd = _satsavi.CreateCommand();
                    cmd.CommandText = "INSERT INTO tx_log VALUES (?1, ?2)";
                    var p1 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                    var p2 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                    cmd.Prepare();
                    for (int i = 0; i < smallBatch; i++) { p1.SetInt64(tx * 10000L + i + 1); p2.SetDouble(i); cmd.ExecuteNonQuery(); }
                    ExecSatsavi("COMMIT");
                }
                ExecSatsavi("DELETE FROM tx_log");
            },
            sqliteAction: () =>
            {
                ExecSqlite("DELETE FROM tx_log");
                for (int tx = 0; tx < txCount; tx++)
                {
                    ExecSqlite("BEGIN");
                    using var cmd = _sqlite.CreateCommand();
                    cmd.CommandText = "INSERT INTO tx_log VALUES (@id, @v)";
                    var p1 = cmd.Parameters.AddWithValue("@id", 0L);
                    var p2 = cmd.Parameters.AddWithValue("@v", 0.0);
                    cmd.Prepare();
                    for (int i = 0; i < smallBatch; i++) { p1.Value = (long)(tx * 10000L + i + 1); p2.Value = (double)i; cmd.ExecuteNonQuery(); }
                    ExecSqlite("COMMIT");
                }
                ExecSqlite("DELETE FROM tx_log");
            });

        // ROLLBACK cost
        MeasureMutation("ROLLBACK  (insert + rollback)",
            satsaviAction: () =>
            {
                ExecSatsavi("BEGIN");
                using var cmd = _satsavi.CreateCommand();
                cmd.CommandText = "INSERT INTO tx_log VALUES (?1, ?2)";
                var p1 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                var p2 = cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                cmd.Prepare();
                for (int i = 1; i <= 500; i++) { p1.SetInt64(i); p2.SetDouble(i); cmd.ExecuteNonQuery(); }
                ExecSatsavi("ROLLBACK");
            },
            sqliteAction: () =>
            {
                ExecSqlite("BEGIN");
                using var cmd = _sqlite.CreateCommand();
                cmd.CommandText = "INSERT INTO tx_log VALUES (@id, @v)";
                var p1 = cmd.Parameters.AddWithValue("@id", 0L);
                var p2 = cmd.Parameters.AddWithValue("@v", 0.0);
                cmd.Prepare();
                for (int i = 1; i <= 500; i++) { p1.Value = (long)i; p2.Value = (double)i; cmd.ExecuteNonQuery(); }
                ExecSqlite("ROLLBACK");
            });
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  DATA SETUP
    // ═══════════════════════════════════════════════════════════════════════

    private void Populate()
    {
        // ── schema ──────────────────────────────────────────────────────
        var ddl = new[]
        {
            "CREATE TABLE products (id INTEGER PRIMARY KEY, name TEXT, price REAL, category TEXT, stock INTEGER)",
            "CREATE INDEX idx_prod_cat          ON products(category)",
            "CREATE INDEX idx_prod_price        ON products(price)",
            "CREATE INDEX idx_prod_name         ON products(name)",
            "CREATE INDEX idx_prod_cat_price    ON products(category ASC, price DESC)",

            "CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT, region TEXT)",

            "CREATE TABLE orders (id INTEGER PRIMARY KEY, product_id INTEGER, customer_id INTEGER, total REAL)",
            "CREATE INDEX idx_ord_prod ON orders(product_id)",
            "CREATE INDEX idx_ord_cust ON orders(customer_id)",

            "CREATE TABLE sales (id INTEGER PRIMARY KEY, region TEXT, amount REAL)",
            "CREATE INDEX idx_sales_region ON sales(region)",

            "CREATE TABLE tx_log (id INTEGER, value REAL)",
        };

        foreach (var sql in ddl) { ExecSatsavi(sql); ExecSqlite(sql); }

        // ── products ────────────────────────────────────────────────────
        _out.WriteLine($"Seeding {N:N0} products …");
        BulkInsert(
            satsaviCmd: () =>
            {
                var cmd = _satsavi.CreateCommand();
                cmd.CommandText = "INSERT INTO products VALUES (?1, ?2, ?3, ?4, ?5)";
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 5 });
                cmd.Prepare();
                return cmd;
            },
            satsaviSetRow: (cmd, i) =>
            {
                var p = cmd.Parameters;
                ((SatsaviParameter)p[0]).SetInt64(i);
                ((SatsaviParameter)p[1]).SetText($"Prod{i:D5}");
                ((SatsaviParameter)p[2]).SetDouble(10.0 + (i % 200) * 0.5);
                ((SatsaviParameter)p[3]).SetText($"Cat_{i % 50}");
                ((SatsaviParameter)p[4]).SetInt64(i % 1000);
            },
            sqliteCmd: () =>
            {
                var cmd = _sqlite.CreateCommand();
                cmd.CommandText = "INSERT INTO products VALUES (@id,@name,@price,@cat,@stock)";
                cmd.Parameters.AddWithValue("@id", 0L);
                cmd.Parameters.AddWithValue("@name", "");
                cmd.Parameters.AddWithValue("@price", 0.0);
                cmd.Parameters.AddWithValue("@cat", "");
                cmd.Parameters.AddWithValue("@stock", 0L);
                cmd.Prepare();
                return cmd;
            },
            sqliteSetRow: (cmd, i) =>
            {
                cmd.Parameters["@id"].Value = (long)i;
                cmd.Parameters["@name"].Value = $"Prod{i:D5}";
                cmd.Parameters["@price"].Value = 10.0 + (i % 200) * 0.5;
                cmd.Parameters["@cat"].Value = $"Cat_{i % 50}";
                cmd.Parameters["@stock"].Value = (long)(i % 1000);
            },
            count: N);

        // ── customers (10k) ─────────────────────────────────────────────
        int custN = Math.Min(10_000, N);
        BulkInsert(
            satsaviCmd: () =>
            {
                var cmd = _satsavi.CreateCommand();
                cmd.CommandText = "INSERT INTO customers VALUES (?1, ?2, ?3)";
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
                cmd.Prepare();
                return cmd;
            },
            satsaviSetRow: (cmd, i) =>
            {
                var p = cmd.Parameters;
                ((SatsaviParameter)p[0]).SetInt64(i);
                ((SatsaviParameter)p[1]).SetText($"Customer_{i}");
                ((SatsaviParameter)p[2]).SetText($"Region_{i % 10}");
            },
            sqliteCmd: () =>
            {
                var cmd = _sqlite.CreateCommand();
                cmd.CommandText = "INSERT INTO customers VALUES (@id,@name,@region)";
                cmd.Parameters.AddWithValue("@id", 0L);
                cmd.Parameters.AddWithValue("@name", "");
                cmd.Parameters.AddWithValue("@region", "");
                cmd.Prepare();
                return cmd;
            },
            sqliteSetRow: (cmd, i) =>
            {
                cmd.Parameters["@id"].Value = (long)i;
                cmd.Parameters["@name"].Value = $"Customer_{i}";
                cmd.Parameters["@region"].Value = $"Region_{i % 10}";
            },
            count: custN);

        // ── orders (N*2) ────────────────────────────────────────────────
        int ordN = N * 2;
        BulkInsert(
            satsaviCmd: () =>
            {
                var cmd = _satsavi.CreateCommand();
                cmd.CommandText = "INSERT INTO orders VALUES (?1, ?2, ?3, ?4)";
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 4 });
                cmd.Prepare();
                return cmd;
            },
            satsaviSetRow: (cmd, i) =>
            {
                var p = cmd.Parameters;
                ((SatsaviParameter)p[0]).SetInt64(i);
                ((SatsaviParameter)p[1]).SetInt64(i % N + 1);
                ((SatsaviParameter)p[2]).SetInt64(i % custN + 1);
                ((SatsaviParameter)p[3]).SetDouble(15.0 + (i % 300) * 2.5);
            },
            sqliteCmd: () =>
            {
                var cmd = _sqlite.CreateCommand();
                cmd.CommandText = "INSERT INTO orders VALUES (@id,@pid,@cid,@tot)";
                cmd.Parameters.AddWithValue("@id", 0L);
                cmd.Parameters.AddWithValue("@pid", 0L);
                cmd.Parameters.AddWithValue("@cid", 0L);
                cmd.Parameters.AddWithValue("@tot", 0.0);
                cmd.Prepare();
                return cmd;
            },
            sqliteSetRow: (cmd, i) =>
            {
                cmd.Parameters["@id"].Value = (long)i;
                cmd.Parameters["@pid"].Value = (long)(i % N + 1);
                cmd.Parameters["@cid"].Value = (long)(i % custN + 1);
                cmd.Parameters["@tot"].Value = 15.0 + (i % 300) * 2.5;
            },
            count: ordN);

        // ── sales (for window functions) ─────────────────────────────────
        int salesN = Math.Min(N, 20_000);
        BulkInsert(
            satsaviCmd: () =>
            {
                var cmd = _satsavi.CreateCommand();
                cmd.CommandText = "INSERT INTO sales VALUES (?1, ?2, ?3)";
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3 });
                cmd.Prepare();
                return cmd;
            },
            satsaviSetRow: (cmd, i) =>
            {
                var p = cmd.Parameters;
                ((SatsaviParameter)p[0]).SetInt64(i);
                ((SatsaviParameter)p[1]).SetText($"Region_{i % 10}");
                ((SatsaviParameter)p[2]).SetDouble(50.0 + (i % 500) * 1.5);
            },
            sqliteCmd: () =>
            {
                var cmd = _sqlite.CreateCommand();
                cmd.CommandText = "INSERT INTO sales VALUES (@id,@region,@amount)";
                cmd.Parameters.AddWithValue("@id", 0L);
                cmd.Parameters.AddWithValue("@region", "");
                cmd.Parameters.AddWithValue("@amount", 0.0);
                cmd.Prepare();
                return cmd;
            },
            sqliteSetRow: (cmd, i) =>
            {
                cmd.Parameters["@id"].Value = (long)i;
                cmd.Parameters["@region"].Value = $"Region_{i % 10}";
                cmd.Parameters["@amount"].Value = 50.0 + (i % 500) * 1.5;
            },
            count: salesN);

        _out.WriteLine("Data seeding complete.");
    }

    // ═══════════════════════════════════════════════════════════════════════
    //  MEASUREMENT HELPERS
    // ═══════════════════════════════════════════════════════════════════════

    private void Compare(string label, string sql)
    {
        // warm-up (one unmetered run each)
        try { RunSatsavi(sql); } catch { }
        try { RunSqlite(sql); } catch { }

        var sr = MeasureRuns(() => RunSatsavi(sql));
        var lr = MeasureRuns(() => RunSqlite(sql));

        PrintRow(label, sr, lr);
    }

    private void MeasureMutation(string label,
        Action satsaviAction, Action sqliteAction)
    {
        // warm-up
        try { satsaviAction(); } catch { }
        try { sqliteAction(); } catch { }

        var sr = MeasureRuns(satsaviAction);
        var lr = MeasureRuns(sqliteAction);

        PrintRow(label, sr, lr);
    }

    private RunStats MeasureRuns(Action action)
    {
        var times = new double[Iters];
        long allocSum = 0;
        int gen0Sum = 0;
        for (int i = 0; i < Iters; i++)
        {
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced);

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            int gen0Before = GC.CollectionCount(0);
            var sw = Stopwatch.StartNew();
            action();
            sw.Stop();
            allocSum += Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
            gen0Sum += GC.CollectionCount(0) - gen0Before;
            times[i] = sw.Elapsed.TotalMilliseconds;
        }
        Array.Sort(times);
        return new RunStats(times[0], times.Average(), times[^1], allocSum / Iters, gen0Sum / Iters);
    }

    private void Header(string title)
    {
        _out.WriteLine("");
        _out.WriteLine(new string('═', 140));
        _out.WriteLine($"  {title}   [N={N:N0}  iters={Iters}]");
        _out.WriteLine(new string('═', 140));
        _out.WriteLine($"{"Clause",-52}  {"Satsavi min/avg/max ms",26}  {"SQLite min/avg/max ms",26}  {"ratio",7}  {"Satsavi alloc KB",16}  {"SQLite alloc KB",15}  Pitfall?");
        _out.WriteLine(new string('─', 140));
    }

    private void PrintRow(string label, RunStats sat, RunStats lite)
    {
        double ratio = lite.Avg > 0 ? sat.Avg / lite.Avg : double.NaN;
        string ratioStr = double.IsNaN(ratio) ? "  N/A" : $"{ratio,5:F2}x";
        string pitfall = ratio > 3.0 ? "  ⚠ SLOW" : ratio > 1.5 ? "  △" : "";

        _out.WriteLine(
            $"{label,-52}  " +
            $"{sat.Min,6:F1}/{sat.Avg,6:F1}/{sat.Max,6:F1}          " +
            $"{lite.Min,6:F1}/{lite.Avg,6:F1}/{lite.Max,6:F1}          " +
            $"{ratioStr}  " +
            $"{sat.AllocKB,12:N1} KB      " +
            $"{lite.AllocKB,11:N1} KB  " +
            $"{pitfall}");
    }

    // ── execute helpers ──────────────────────────────────────────────────

    private int RunSatsavi(string sql)
    {
        int rows = 0;
        using var cmd = _satsavi.CreateCommand();
        cmd.CommandText = sql;
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read())
        {
            for (int c = 0; c < rdr.FieldCount; c++) _ = rdr.GetValue(c);
            rows++;
        }
        return rows;
    }

    private int RunSqlite(string sql)
    {
        int rows = 0;
        using var cmd = _sqlite.CreateCommand();
        cmd.CommandText = sql;
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read())
        {
            for (int c = 0; c < rdr.FieldCount; c++) _ = rdr.GetValue(c);
            rows++;
        }
        return rows;
    }

    private void ExecSatsavi(string sql)
    {
        using var cmd = _satsavi.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private void ExecSqlite(string sql)
    {
        using var cmd = _sqlite.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // ── bulk insert helper ────────────────────────────────────────────────

    private void BulkInsert(
        Func<SatsaviCommand> satsaviCmd,
        Action<SatsaviCommand, int> satsaviSetRow,
        Func<SqliteCommand> sqliteCmd,
        Action<SqliteCommand, int> sqliteSetRow,
        int count)
    {
        // Satsavi
        ExecSatsavi("BEGIN");
        using (var cmd = satsaviCmd())
        {
            for (int i = 1; i <= count; i++) { satsaviSetRow(cmd, i); cmd.ExecuteNonQuery(); }
        }
        ExecSatsavi("COMMIT");

        // SQLite
        ExecSqlite("BEGIN");
        using (var cmd = sqliteCmd())
        {
            for (int i = 1; i <= count; i++) { sqliteSetRow(cmd, i); cmd.ExecuteNonQuery(); }
        }
        ExecSqlite("COMMIT");
    }

    // ── misc ──────────────────────────────────────────────────────────────

    private static string TempDir(string tag)
    {
        var d = Path.Combine(Path.GetTempPath(), $"SatsaviClauseBench_{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(d);
        return d;
    }

    private static int ReadEnv(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    private readonly record struct RunStats(double Min, double Avg, double Max, long AllocBytes, int Gen0)
    {
        public double AllocKB => AllocBytes / 1024.0;
    }
}
