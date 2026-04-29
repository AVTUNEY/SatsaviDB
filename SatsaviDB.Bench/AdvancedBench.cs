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
        long allocBefore;
        int g0Before, g1Before, g2Before;
        for (int i = 0; i < 3; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }
        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        g0Before = GC.CollectionCount(0);
        g1Before = GC.CollectionCount(1);
        g2Before = GC.CollectionCount(2);

        for (int i = 0; i < iters; i++)
        {
            using var c = Open();
            setup(c);
            var sw = Stopwatch.StartNew();
            body(c);
            sw.Stop();
            times[i] = sw.Elapsed.TotalMilliseconds;
        }

        long allocAfter = GC.GetAllocatedBytesForCurrentThread();
        int g0 = GC.CollectionCount(0) - g0Before;
        int g1 = GC.CollectionCount(1) - g1Before;
        int g2 = GC.CollectionCount(2) - g2Before;
        Array.Sort(times);
        double med = times[iters/2];
        double allocMB = (allocAfter - allocBefore) / (double)iters / (1024.0 * 1024.0);
        double bytesPerRow = (allocAfter - allocBefore) / (double)iters / (double)rows;
        double nsPerRow = med * 1_000_000.0 / rows;
        Console.WriteLine($"{name,-28} {med,10:F2} {rows,10} {nsPerRow,10:F0} {allocMB,10:F2} {bytesPerRow,10:F0} {g0,6} {g1,6} {g2,6}");
    }

    private static SatsaviConnection Open() { var c = new SatsaviConnection(":memory:"); c.Open(); return c; }
    private static void Exec(SatsaviConnection c, string sql) { using var cmd = c.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
}
