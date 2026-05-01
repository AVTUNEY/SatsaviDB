using System.Diagnostics;
using SatsaviDB;
using SatsaviDB.Bench.Memory;

namespace SatsaviDB.Bench;

internal static class Program
{
    private const int WarmupIters = 2;
    private const int MeasureIters = 5;

    private static List<Bench> BuildBenches()
    {
        var list = new List<Bench>();

        list.Add(new Bench("insert_10k_int_pk",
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
            }));

        list.Add(new Bench("select_all_10k_rows",
            c =>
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
            },
            c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT id, v, s FROM t";
                using var rdr = cmd.ExecuteReader();
                long sum = 0;
                int rows = 0;
                while (rdr.Read())
                {
                    sum += rdr.GetInt64(0);
                    sum += rdr.GetInt64(1);
                    _ = rdr.GetString(2);
                    rows++;
                }
                if (rows != 10_000) throw new Exception($"select_all_10k_rows expected 10000 rows, got {rows}");
            }));

        list.Add(new Bench("sum_group_by_10k",
            c =>
            {
                Exec(c, "CREATE TABLE t(g INTEGER, v INTEGER)");
                Exec(c, "BEGIN");
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO t(g,v) VALUES (?,?)";
                for (int i = 0; i < 10_000; i++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i % 32 });
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                    cmd.ExecuteNonQuery();
                }
                Exec(c, "COMMIT");
            },
            c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT g, SUM(v), COUNT(*), AVG(v) FROM t GROUP BY g";
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); }
            }));

        list.Add(new Bench("scalar_func_chain_10k",
            c =>
            {
                Exec(c, "CREATE TABLE t(s TEXT)");
                Exec(c, "BEGIN");
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO t(s) VALUES (?)";
                for (int i = 0; i < 10_000; i++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = "Hello_World_" + i });
                    cmd.ExecuteNonQuery();
                }
                Exec(c, "COMMIT");
            },
            c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT length(upper(substr(s,1,8))) FROM t";
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read()) { _ = rdr.GetInt64(0); }
            }));

        list.Add(new Bench("indexed_lookup_10k",
            c =>
            {
                Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, k INTEGER, v TEXT)");
                Exec(c, "CREATE INDEX ix_k ON t(k)");
                Exec(c, "BEGIN");
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO t(id,k,v) VALUES (?,?,?)";
                for (int i = 0; i < 10_000; i++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = "v_" + i });
                    cmd.ExecuteNonQuery();
                }
                Exec(c, "COMMIT");
            },
            c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT v FROM t WHERE k = ?";
                for (int i = 0; i < 10_000; i++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                    using var rdr = cmd.ExecuteReader();
                    if (rdr.Read()) { _ = rdr.GetString(0); }
                }
            }));

        list.Add(new Bench("join_5k_x_5k",
            c =>
            {
                Exec(c, "CREATE TABLE a(id INTEGER PRIMARY KEY, b_id INTEGER, va INTEGER)");
                Exec(c, "CREATE TABLE b(id INTEGER PRIMARY KEY, vb TEXT)");
                Exec(c, "CREATE INDEX ix_a_b ON a(b_id)");
                Exec(c, "BEGIN");
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO b(id,vb) VALUES (?,?)";
                    for (int i = 0; i < 5_000; i++)
                    {
                        cmd.Parameters.Clear();
                        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = "b_" + i });
                        cmd.ExecuteNonQuery();
                    }
                }
                using (var cmd = c.CreateCommand())
                {
                    cmd.CommandText = "INSERT INTO a(id,b_id,va) VALUES (?,?,?)";
                    for (int i = 0; i < 5_000; i++)
                    {
                        cmd.Parameters.Clear();
                        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i });
                        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i });
                        cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i * 2 });
                        cmd.ExecuteNonQuery();
                    }
                }
                Exec(c, "COMMIT");
            },
            c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT a.va, b.vb FROM a JOIN b ON a.b_id = b.id";
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read()) { _ = rdr.GetInt64(0); _ = rdr.GetString(1); }
            }));

        list.Add(new Bench("order_by_limit_top10",
            c =>
            {
                Exec(c, "CREATE TABLE t(v INTEGER)");
                Exec(c, "BEGIN");
                using var cmd = c.CreateCommand();
                cmd.CommandText = "INSERT INTO t(v) VALUES (?)";
                var rng = new Random(42);
                for (int i = 0; i < 10_000; i++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = rng.Next() });
                    cmd.ExecuteNonQuery();
                }
                Exec(c, "COMMIT");
            },
            c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT v FROM t ORDER BY v DESC LIMIT 10";
                using var rdr = cmd.ExecuteReader();
                while (rdr.Read()) { _ = rdr.GetInt64(0); }
            }));

        list.Add(new Bench("update_10k_rows",
            c =>
            {
                Exec(c, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER)");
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
            },
            c =>
            {
                Exec(c, "BEGIN");
                Exec(c, "UPDATE t SET v = v + 1");
                Exec(c, "COMMIT");
            }));

        return list;
    }

    public static int Main(string[] args)
    {
        bool fast = args.Contains("--fast");
        int iters = fast ? 1 : MeasureIters;
        int warmup = fast ? 1 : WarmupIters;
        var filter = args.FirstOrDefault(a => !a.StartsWith("--"));

        Console.WriteLine($"SatsaviDB Bench  iters={iters} warmup={warmup}  ServerGC={System.Runtime.GCSettings.IsServerGC}");
        Console.WriteLine(new string('-', 78));
        Console.WriteLine($"{"bench",-28} {"min ms",10} {"med ms",10} {"max ms",10} {"alloc MB",12}");
        Console.WriteLine(new string('-', 78));

        var results = new List<BenchResult>();

        foreach (var b in BuildBenches())
        {
            if (filter != null && !b.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)) continue;
            var times = new double[iters];

            for (int w = 0; w < warmup; w++)
            {
                using var c = OpenConn();
                b.Setup(c);
                b.Body(c);
            }

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iters; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();

                using var c = OpenConn();
                b.Setup(c);

                var sw = Stopwatch.StartNew();
                b.Body(c);
                sw.Stop();
                times[i] = sw.Elapsed.TotalMilliseconds;
            }
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            double allocMB = (allocAfter - allocBefore) / (double)iters / (1024.0 * 1024.0);

            Array.Sort(times);
            double min = times[0];
            double max = times[^1];
            double med = times[times.Length / 2];

            results.Add(new BenchResult(b.Name, min, med, max, allocMB));
            Console.WriteLine($"{b.Name,-28} {min,10:F2} {med,10:F2} {max,10:F2} {allocMB,12:F2}");
        }

        Console.WriteLine(new string('-', 78));

        var label = Environment.GetEnvironmentVariable("BENCH_LABEL") ?? "current";
        var outFile = Environment.GetEnvironmentVariable("BENCH_OUT");
        if (!string.IsNullOrEmpty(outFile))
        {
            using var w = new StreamWriter(outFile, append: false);
            w.WriteLine("# label=" + label);
            w.WriteLine("bench,min_ms,med_ms,max_ms,alloc_mb");
            foreach (var r in results)
                w.WriteLine($"{r.Name},{r.Min:F2},{r.Med:F2},{r.Max:F2},{r.AllocMB:F2}");
            Console.WriteLine($"wrote {outFile}");
        }

        if (args.Contains("--advanced")) AdvancedBench.Run();
        if (args.Contains("--memory")) MemoryPerformanceBench.Run();
        if (args.Contains("--comparison")) ComparisonBench.Run();
        if (args.Contains("--profile-join")) JoinProfiler.Run();

        return 0;
    }

    private static SatsaviConnection OpenConn()
    {
        var c = new SatsaviConnection(":memory:");
        c.Open();
        return c;
    }

    private static void Exec(SatsaviConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}

internal sealed class Bench
{
    public string Name { get; }
    public Action<SatsaviConnection> Setup { get; }
    public Action<SatsaviConnection> Body { get; }
    public Bench(string name, Action<SatsaviConnection> setup, Action<SatsaviConnection> body)
    { Name = name; Setup = setup; Body = body; }
}

internal sealed class BenchResult
{
    public string Name { get; }
    public double Min { get; }
    public double Med { get; }
    public double Max { get; }
    public double AllocMB { get; }
    public BenchResult(string n, double min, double med, double max, double a)
    { Name = n; Min = min; Med = med; Max = max; AllocMB = a; }
}

