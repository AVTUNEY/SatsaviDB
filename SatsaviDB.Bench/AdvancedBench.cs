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
