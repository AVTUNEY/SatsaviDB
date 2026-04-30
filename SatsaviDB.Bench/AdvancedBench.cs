using System.Diagnostics;
using SatsaviDB;

namespace SatsaviDB.Bench;

internal static class AdvancedBench
{
    public static void Run()
    {
        Console.WriteLine($"\n=== Advanced profile (GC gens, per-row throughput) ===");
        Console.WriteLine($"{"bench",-28} {"med ms",10} {"rows",10} {"ns/row",10} {"alloc MB",10} {"B/row",10} {"gen0",6} {"gen1",6} {"gen2",6}");

        Profile("insert_10k_int_pk", 10_000,
            c => Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)"),
            c =>
            {
                Exec(c, "BEGIN");
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO t(id,v) VALUES (?,?)";
                for (int i = 0; i < 10_000; i++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                    cmd.ExecuteNonQuery();
                }
                Exec(c, "COMMIT");
            });

        Profile("select_all_10k_rows", 10_000, c =>
        {
            Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER, s TEXT)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO t(id,v,s) VALUES (?,?,?)";
            for (int i = 0; i < 10_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = "row_" + i });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id, v, s FROM t";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetString(2); }
        });

        Profile("indexed_lookup_10k", 10_000, c =>
        {
            Exec(c, "CREATE TABLE t(k INTEGER, v INTEGER)");
            Exec(c, "CREATE INDEX ix ON t(k)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO t(k,v) VALUES (?,?)";
            for (int i = 0; i < 10_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT v FROM t WHERE k = ?";
            for (int i = 0; i < 10_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                using var r = cmd.ExecuteReader();
                while (r.Read()) { _ = r.GetInt64(0); }
            }
        });

        // join_5k_x_5k - the smell test
        Profile("join_5k_x_5k", 5_000, c =>
        {
            Exec(c, "CREATE TABLE a(id INTEGER PRIMARY KEY, v INTEGER)");
            Exec(c, "CREATE TABLE b(id INTEGER PRIMARY KEY, v INTEGER)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO a(id,v) VALUES (?,?)";
            for (int i = 0; i < 5_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                cmd.ExecuteNonQuery();
            }
            cmd.CommandText = "INSERT INTO b(id,v) VALUES (?,?)";
            for (int i = 0; i < 5_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT a.id, b.v FROM a JOIN b ON a.id = b.id";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); }
        });

        Console.WriteLine();
        Console.WriteLine("=== Large-scale (100k rows) ===");

        Profile("insert_100k_int_pk", 100_000,
            c => Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)"),
            c =>
            {
                Exec(c, "BEGIN");
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO t(id,v) VALUES (?,?)";
                for (int i = 0; i < 100_000; i++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                    cmd.ExecuteNonQuery();
                }
                Exec(c, "COMMIT");
            });

        Profile("select_all_100k_rows", 100_000, c =>
        {
            Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER, s TEXT)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO t(id,v,s) VALUES (?,?,?)";
            for (int i = 0; i < 100_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = "row_" + i });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id, v, s FROM t";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetString(2); }
        });

        Profile("indexed_lookup_100k", 100_000, c =>
        {
            Exec(c, "CREATE TABLE t(k INTEGER, v INTEGER)");
            Exec(c, "CREATE INDEX ix ON t(k)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO t(k,v) VALUES (?,?)";
            for (int i = 0; i < 100_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT v FROM t WHERE k = ?";
            for (int i = 0; i < 100_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                using var r = cmd.ExecuteReader();
                while (r.Read()) { _ = r.GetInt64(0); }
            }
        });

        Profile("order_by_limit_100k", 100_000, c =>
        {
            Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO t(id,v) VALUES (?,?)";
            var rng = new Random(42);
            for (int i = 0; i < 100_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = rng.Next() });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id, v FROM t ORDER BY v LIMIT 100";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); }
        });

        Profile("agg_many_groups_100k", 100_000, c =>
        {
            Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, g INTEGER, v INTEGER)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO t(id,g,v) VALUES (?,?,?)";
            for (int i = 0; i < 100_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i % 1000 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT g, COUNT(*), SUM(v) FROM t GROUP BY g";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2); }
        });

        Profile("delete_100k_rows", 100_000, c =>
        {
            Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO t(id,v) VALUES (?,?)";
            for (int i = 0; i < 100_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            Exec(c, "DELETE FROM t");
        });

        Profile("update_with_index_100k", 100_000, c =>
        {
            Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER, v INTEGER)");
            Exec(c, "CREATE INDEX ix ON t(k)");
            Exec(c, "BEGIN");
            using var cmd = c.CreateCommand();
            cmd.CommandText = "INSERT INTO t(id,k,v) VALUES (?,?,?)";
            for (int i = 0; i < 100_000; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i });
                cmd.ExecuteNonQuery();
            }
            Exec(c, "COMMIT");
        }, c =>
        {
            Exec(c, "UPDATE t SET v = v + 1");
        });

        const int CUST = 1_000;
        const int ORDERS = 10_000;
        Action<SatsaviConnection> setupOrders = c =>
        {
            Exec(c, "CREATE TABLE customers(id INTEGER PRIMARY KEY, name TEXT, region INTEGER)");
            Exec(c, "CREATE TABLE orders(id INTEGER PRIMARY KEY, cust_id INTEGER, amount INTEGER, status INTEGER)");
            Exec(c, "CREATE INDEX ix_orders_cust ON orders(cust_id)");
            Exec(c, "CREATE INDEX ix_orders_status ON orders(status)");
            Exec(c, "BEGIN");
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO customers(id,name,region) VALUES (?,?,?)";
                var pa = new SatsaviParameter { ParameterIndex = 1, Value = 0 };
                var pb = new SatsaviParameter { ParameterIndex = 2, Value = "" };
                var pc = new SatsaviParameter { ParameterIndex = 3, Value = 0 };
                cmd.Parameters.Add(pa); cmd.Parameters.Add(pb); cmd.Parameters.Add(pc);
                for (int i = 0; i < CUST; i++)
                {
                    pa.Value = i; pb.Value = "cust_" + i; pc.Value = i % 10;
                    cmd.ExecuteNonQuery();
                }
            }
            using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "INSERT INTO orders(id,cust_id,amount,status) VALUES (?,?,?,?)";
                var pa = new SatsaviParameter { ParameterIndex = 1, Value = 0 };
                var pb = new SatsaviParameter { ParameterIndex = 2, Value = 0 };
                var pc = new SatsaviParameter { ParameterIndex = 3, Value = 0 };
                var pd = new SatsaviParameter { ParameterIndex = 4, Value = 0 };
                cmd.Parameters.Add(pa); cmd.Parameters.Add(pb); cmd.Parameters.Add(pc); cmd.Parameters.Add(pd);
                for (int i = 0; i < ORDERS; i++)
                {
                    pa.Value = i; pb.Value = i % CUST; pc.Value = (i * 37) % 1000; pd.Value = i % 4;
                    cmd.ExecuteNonQuery();
                }
            }
            Exec(c, "COMMIT");
        };

        Profile("complex_join_3way", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT c.region, COUNT(*), SUM(o.amount) " +
                "FROM orders o " +
                "INNER JOIN customers c ON c.id = o.cust_id " +
                "WHERE o.status = 1 " +
                "GROUP BY c.region";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2); }
        });

        Profile("complex_subquery_in", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT id, name FROM customers " +
                "WHERE id IN (SELECT cust_id FROM orders WHERE amount > 800)";
            using var rdr = cmd.ExecuteReader();
            int n = 0; while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetString(1); n++; }
        });

        Profile("complex_correlated_exists", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT id, name FROM customers c " +
                "WHERE EXISTS (SELECT 1 FROM orders o WHERE o.cust_id = c.id AND o.status = 2)";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetString(1); }
        });

        Profile("complex_groupby_having", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT cust_id, COUNT(*) AS n, SUM(amount) AS total " +
                "FROM orders " +
                "GROUP BY cust_id " +
                "HAVING SUM(amount) > 5000 " +
                "ORDER BY total DESC " +
                "LIMIT 20";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2); }
        });

        Profile("complex_range_scan", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT id, cust_id, amount FROM orders " +
                "WHERE amount BETWEEN 200 AND 800 AND status IN (0,1,2) " +
                "ORDER BY amount DESC LIMIT 100";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2); }
        });

        Profile("complex_nested_subquery", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT region, AVG(per_cust) FROM (" +
                "  SELECT c.region AS region, c.id AS cid, SUM(o.amount) AS per_cust " +
                "  FROM customers c LEFT JOIN orders o ON o.cust_id = c.id " +
                "  GROUP BY c.region, c.id" +
                ") GROUP BY region";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetDouble(1); }
        });

        Profile("complex_string_like", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT COUNT(*) FROM customers WHERE name LIKE 'cust_1%'";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); }
        });

        Profile("complex_distinct_orderby", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT DISTINCT cust_id FROM orders WHERE status = 0 ORDER BY cust_id LIMIT 500";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); }
        });

        Console.WriteLine($"\n=== Heavy / complex query suite ===");

        Profile("heavy_multi_col_groupby", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT c.region, o.status, COUNT(*), SUM(o.amount), AVG(o.amount) " +
                "FROM orders o JOIN customers c ON c.id=o.cust_id " +
                "GROUP BY c.region, o.status " +
                "ORDER BY c.region, o.status";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2); _ = rdr.GetInt64(3); _ = rdr.GetDouble(4); }
        });

        Profile("heavy_count_distinct", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT status, COUNT(DISTINCT cust_id) FROM orders GROUP BY status";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); }
        });

        Profile("heavy_orderby_text", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id, name FROM customers ORDER BY name DESC LIMIT 100";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetString(1); }
        });

        Profile("heavy_like_middle_wildcard", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT id, name FROM customers WHERE name LIKE '%cust_5%'";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetString(1); }
        });

        Profile("heavy_not_in_subquery", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT id, name FROM customers " +
                "WHERE id NOT IN (SELECT cust_id FROM orders WHERE status = 3)";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetString(1); }
        });

        Profile("heavy_left_join_agg", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT c.id, c.name, COUNT(o.id) AS norders, COALESCE(SUM(o.amount),0) AS total " +
                "FROM customers c LEFT JOIN orders o ON o.cust_id = c.id " +
                "GROUP BY c.id, c.name " +
                "ORDER BY total DESC LIMIT 50";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetString(1); _ = rdr.GetInt64(2); _ = rdr.GetInt64(3); }
        });

        Profile("heavy_self_join", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT a.cust_id, COUNT(*) FROM orders a JOIN orders b " +
                "ON a.cust_id = b.cust_id AND a.id < b.id AND a.amount > b.amount " +
                "WHERE a.status = 1 GROUP BY a.cust_id LIMIT 100";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); }
        });

        Profile("heavy_case_expr_sum", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT cust_id, " +
                "  SUM(CASE WHEN status=0 THEN amount ELSE 0 END) AS pending, " +
                "  SUM(CASE WHEN status=1 THEN amount ELSE 0 END) AS shipped, " +
                "  SUM(CASE WHEN status=2 THEN amount ELSE 0 END) AS delivered " +
                "FROM orders GROUP BY cust_id ORDER BY cust_id LIMIT 200";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2); _ = rdr.GetInt64(3); }
        });

        Profile("heavy_union_all", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT cust_id, amount FROM orders WHERE status=0 " +
                "UNION ALL " +
                "SELECT cust_id, amount FROM orders WHERE status=2 " +
                "ORDER BY amount DESC LIMIT 200";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); }
        });

        Profile("heavy_cte_recursive", 1000, c => { }, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM seq WHERE n<1000) " +
                "SELECT SUM(n*n) FROM seq";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); }
        });

        Profile("heavy_group_concat", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT cust_id, GROUP_CONCAT(amount) FROM orders " +
                "WHERE status=1 GROUP BY cust_id ORDER BY cust_id LIMIT 50";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetString(1); }
        });

        Profile("heavy_min_max_per_group", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT status, MIN(amount), MAX(amount), AVG(amount) " +
                "FROM orders GROUP BY status";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2); _ = rdr.GetDouble(3); }
        });

        Profile("heavy_in_large_literal", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT COUNT(*) FROM orders WHERE cust_id IN (" +
                string.Join(",", Enumerable.Range(0, 200)) + ")";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); }
        });

        Profile("heavy_arithmetic_filter", ORDERS, setupOrders, c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText =
                "SELECT id, cust_id, amount FROM orders " +
                "WHERE (amount * 2 + status) > 1500 AND amount % 7 = 0 " +
                "ORDER BY id LIMIT 200";
            using var rdr = cmd.ExecuteReader();
            while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2); }
        });

        Profile("insert_10k_typed_params", 10_000,
            c => Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)"),
            c =>
            {
                Exec(c, "BEGIN");
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO t(id,v) VALUES (?,?)";
                var p1 = new SatsaviParameter { ParameterIndex = 1 };
                var p2 = new SatsaviParameter { ParameterIndex = 2 };
                cmd.Parameters.Add(p1);
                cmd.Parameters.Add(p2);
                for (int i = 0; i < 10_000; i++)
                {
                    p1.SetInt32(i);
                    p2.SetInt32(i);
                    cmd.ExecuteNonQuery();
                }
                Exec(c, "COMMIT");
            });
    }

    private static void Profile(string name, int rows, Action<SatsaviConnection> setup, Action<SatsaviConnection> body)
    {
        // Warmup
        for (int w = 0; w < 2; w++)
        {
            using var c = Open();
            setup(c);
            body(c);
        }

        const int iters = 5;
        var times = new double[iters];
        long allocSum = 0;
        int g0Sum = 0, g1Sum = 0, g2Sum = 0;

        for (int i = 0; i < iters; i++)
        {
            using var c = Open();
            setup(c);

            for (int g = 0; g < 3; g++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            int g0B = GC.CollectionCount(0), g1B = GC.CollectionCount(1), g2B = GC.CollectionCount(2);

            var sw = Stopwatch.StartNew();
            body(c);
            sw.Stop();
            times[i] = sw.Elapsed.TotalMilliseconds;

            allocSum += GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            g0Sum += GC.CollectionCount(0) - g0B;
            g1Sum += GC.CollectionCount(1) - g1B;
            g2Sum += GC.CollectionCount(2) - g2B;
        }

        Array.Sort(times);
        double med = times[iters/2];
        double allocMB = allocSum / (double)iters / (1024.0 * 1024.0);
        double bytesPerRow = allocSum / (double)iters / (double)rows;
        double nsPerRow = med * 1_000_000.0 / rows;
        Console.WriteLine($"{name,-28} {med,10:F2} {rows,10} {nsPerRow,10:F0} {allocMB,10:F2} {bytesPerRow,10:F0} {g0Sum,6} {g1Sum,6} {g2Sum,6}");
    }

    private static SatsaviConnection Open() { var c = new SatsaviConnection(":memory:"); c.Open(); return c; }
    private static void Exec(SatsaviConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
}
