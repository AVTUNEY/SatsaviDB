using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using SatsaviDB;

namespace SatsaviDB.Bench;

/// <summary>
/// Profiles JOIN performance to identify bottleneck (B-tree lookups, sorting, iteration, etc)
/// </summary>
public class JoinProfiler
{
    private static SatsaviConnection? _db = null;

    public static void Run()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║   Phase 13: JOIN Performance Profiling                             ║");
        Console.WriteLine("║   Identifying bottleneck: B-tree, sorting, iteration, memory?     ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        _db = new SatsaviConnection(":memory:");
        _db.Open();

        try
        {
            ProfileJoinScaling();
            ProfileJoinPatterns();
            ProfileMemoryUsage();
        }
        finally
        {
            _db?.Dispose();
            _db = null;
        }
    }

    /// <summary>
    /// Test JOIN performance across different cardinalities
    /// to understand scaling behavior
    /// </summary>
    private static void ProfileJoinScaling()
    {
        Console.WriteLine("═══════════════════════════════════════════════════════════════════");
        Console.WriteLine("PROFILING 1: JOIN SCALING BEHAVIOR");
        Console.WriteLine("═══════════════════════════════════════════════════════════════════\n");

        var sizes = new[] { 100, 500, 1_000, 2_000, 5_000, 10_000 };
        var results = new List<(int size, long ms, int rows)>();

        foreach (var size in sizes)
        {
            Console.WriteLine($"Testing {size:N0} × {size:N0} cardinality...");
            var (ms, rows) = ProfileJoinSize(size, size);
            results.Add((size, ms, rows));
            Console.WriteLine($"  {ms}ms, {rows:N0} result rows\n");
        }

        Console.WriteLine("Scaling Analysis:");
        Console.WriteLine("┌──────────┬──────────┬───────────┐");
        Console.WriteLine("│ Rows     │ Time(ms) │ Scaling   │");
        Console.WriteLine("├──────────┼──────────┼───────────┤");

        for (int i = 0; i < results.Count; i++)
        {
            var (size, ms, rows) = results[i];
            var scaling = i > 0 ? $"×{(double)ms / results[i-1].ms:F1}" : "base";
            Console.WriteLine($"│ {size:D7}  │ {ms:D8} │ {scaling,9} │");
        }
        Console.WriteLine("└──────────┴──────────┴───────────┘\n");
    }

    /// <summary>
    /// Test different JOIN patterns to identify which is slow
    /// </summary>
    private static void ProfileJoinPatterns()
    {
        Console.WriteLine("═══════════════════════════════════════════════════════════════════");
        Console.WriteLine("PROFILING 2: JOIN PATTERNS (5K × 5K)");
        Console.WriteLine("═══════════════════════════════════════════════════════════════════\n");

        const int N = 5_000;

        // Pattern 1: Equijoin on integer (optimal case)
        Console.WriteLine("Pattern 1: Equijoin on indexed integer column");
        var (ms1, rows1) = ProfileJoinPattern(N, "INNER JOIN t2 ON t1.gid = t2.jid", "Index optimizable");
        Console.WriteLine($"  {ms1}ms, {rows1:N0} rows\n");

        // Pattern 2: Range join (harder for optimizer)
        Console.WriteLine("Pattern 2: Range join (t1.gid BETWEEN t2.a AND t2.b)");
        var (ms2, rows2) = ProfileJoinPatternRange(N);
        Console.WriteLine($"  {ms2}ms, {rows2:N0} rows\n");

        // Pattern 3: Multiple equijoin conditions
        Console.WriteLine("Pattern 3: Multiple join predicates (t1.gid = t2.jid AND t1.id < 100)");
        var (ms3, rows3) = ProfileJoinPatternMulti(N);
        Console.WriteLine($"  {ms3}ms, {rows3:N0} rows\n");

        Console.WriteLine("Pattern Comparison:");
        Console.WriteLine("┌────────────────────────────┬────────────┐");
        Console.WriteLine("│ Pattern                    │ Time(ms)   │");
        Console.WriteLine("├────────────────────────────┼────────────┤");
        Console.WriteLine($"│ Equijoin (indexed)         │ {ms1:D8}   │");
        Console.WriteLine($"│ Range join                 │ {ms2:D8}   │");
        Console.WriteLine($"│ Multi-predicate            │ {ms3:D8}   │");
        Console.WriteLine("└────────────────────────────┴────────────┘\n");
    }

    /// <summary>
    /// Measure memory allocation during JOIN
    /// to detect unnecessary allocations
    /// </summary>
    private static void ProfileMemoryUsage()
    {
        Console.WriteLine("═══════════════════════════════════════════════════════════════════");
        Console.WriteLine("PROFILING 3: MEMORY USAGE DURING JOIN");
        Console.WriteLine("═══════════════════════════════════════════════════════════════════\n");

        const int N = 5_000;

        // Measure before setup
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memBefore = GC.GetTotalMemory(false);

        // Setup tables
        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE profile_t1 (id INTEGER PRIMARY KEY, v TEXT, gid INTEGER)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "CREATE TABLE profile_t2 (id INTEGER PRIMARY KEY, jid INTEGER, a REAL)";
            cmd.ExecuteNonQuery();

            cmd.CommandText = "INSERT INTO profile_t1 (id, v, gid) VALUES (?, ?, ?)";
            for (int i = 0; i < N; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = $"v_{i}" });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i % 100 });
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = "INSERT INTO profile_t2 (id, jid, a) VALUES (?, ?, ?)";
            for (int i = 0; i < N; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i % 100 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i * 1.5 });
                cmd.ExecuteNonQuery();
            }
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memAfterSetup = GC.GetTotalMemory(false);

        // Execute JOIN
        var sw = Stopwatch.StartNew();
        int resultCount = 0;
        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = "SELECT t1.id, t1.v, t2.jid, t2.a FROM profile_t1 t1 INNER JOIN profile_t2 t2 ON t1.gid = t2.jid";
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    _ = r[0]; _ = r[1]; _ = r[2]; _ = r[3];
                    resultCount++;
                }
        }
        sw.Stop();

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long memAfterJoin = GC.GetTotalMemory(false);

        Console.WriteLine($"Setup allocation:  {(memAfterSetup - memBefore) / 1_000_000}MB");
        Console.WriteLine($"JOIN allocation:   {(memAfterJoin - memAfterSetup) / 1_000_000}MB");
        Console.WriteLine($"JOIN execution:    {sw.ElapsedMilliseconds}ms");
        Console.WriteLine($"Result rows:       {resultCount:N0}\n");

        if (resultCount > 0)
        {
            double allocPerRow = (double)(memAfterJoin - memAfterSetup) / resultCount;
            Console.WriteLine($"Allocation/row:    {allocPerRow:F1} bytes");
        }
    }

    private static (long ms, int rows) ProfileJoinSize(int t1Size, int t2Size)
    {
        var tbl1 = $"bench_t1_{t1Size}";
        var tbl2 = $"bench_t2_{t2Size}";

        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"CREATE TABLE {tbl1} (id INTEGER PRIMARY KEY, v TEXT, gid INTEGER)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"CREATE TABLE {tbl2} (id INTEGER PRIMARY KEY, jid INTEGER, a REAL)";
            cmd.ExecuteNonQuery();

            cmd.CommandText = $"INSERT INTO {tbl1} (id, v, gid) VALUES (?, ?, ?)";
            for (int i = 0; i < t1Size; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = $"v_{i}" });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i % 100 });
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = $"INSERT INTO {tbl2} (id, jid, a) VALUES (?, ?, ?)";
            for (int i = 0; i < t2Size; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i % 100 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i * 1.5 });
                cmd.ExecuteNonQuery();
            }
        }

        var sw = Stopwatch.StartNew();
        int rows = 0;
        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"SELECT t1.id, t1.v, t2.jid, t2.a FROM {tbl1} t1 INNER JOIN {tbl2} t2 ON t1.gid = t2.jid";
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    _ = r[0]; _ = r[1]; _ = r[2]; _ = r[3];
                    rows++;
                }
        }
        sw.Stop();

        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"DROP TABLE {tbl1}";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"DROP TABLE {tbl2}";
            cmd.ExecuteNonQuery();
        }

        return (sw.ElapsedMilliseconds, rows);
    }

    private static (long ms, int rows) ProfileJoinPattern(int size, string joinPredicate, string description)
    {
        var tbl1 = "pat_t1";
        var tbl2 = "pat_t2";

        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS {tbl1}";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"DROP TABLE IF EXISTS {tbl2}";
            cmd.ExecuteNonQuery();

            cmd.CommandText = $"CREATE TABLE {tbl1} (id INTEGER PRIMARY KEY, v TEXT, gid INTEGER)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"CREATE TABLE {tbl2} (id INTEGER PRIMARY KEY, jid INTEGER, a REAL)";
            cmd.ExecuteNonQuery();

            cmd.CommandText = $"INSERT INTO {tbl1} (id, v, gid) VALUES (?, ?, ?)";
            for (int i = 0; i < size; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = $"v_{i}" });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i % 100 });
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = $"INSERT INTO {tbl2} (id, jid, a) VALUES (?, ?, ?)";
            for (int i = 0; i < size; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i % 100 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i * 1.5 });
                cmd.ExecuteNonQuery();
            }
        }

        var sw = Stopwatch.StartNew();
        int rows = 0;
        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"SELECT t1.id, t1.v, t2.jid, t2.a FROM {tbl1} t1 {joinPredicate.Replace("t2", tbl2)}";
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    _ = r[0]; _ = r[1]; _ = r[2]; _ = r[3];
                    rows++;
                }
        }
        sw.Stop();

        return (sw.ElapsedMilliseconds, rows);
    }

    private static (long ms, int rows) ProfileJoinPatternRange(int size)
    {
        var tbl1 = "pat_r1";
        var tbl2 = "pat_r2";

        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS {tbl1}";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"DROP TABLE IF EXISTS {tbl2}";
            cmd.ExecuteNonQuery();

            cmd.CommandText = $"CREATE TABLE {tbl1} (id INTEGER PRIMARY KEY, v TEXT, gid INTEGER)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"CREATE TABLE {tbl2} (id INTEGER PRIMARY KEY, a REAL, b REAL)";
            cmd.ExecuteNonQuery();

            cmd.CommandText = $"INSERT INTO {tbl1} (id, v, gid) VALUES (?, ?, ?)";
            for (int i = 0; i < size; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = $"v_{i}" });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i % 100 });
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = $"INSERT INTO {tbl2} (id, a, b) VALUES (?, ?, ?)";
            for (int i = 0; i < size; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = (i % 50) * 1.5 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = (i % 50) * 1.5 + 10 });
                cmd.ExecuteNonQuery();
            }
        }

        var sw = Stopwatch.StartNew();
        int rows = 0;
        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"SELECT t1.id, t1.v, t2.a, t2.b FROM {tbl1} t1 INNER JOIN {tbl2} t2 ON t1.gid BETWEEN t2.a AND t2.b";
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    _ = r[0]; _ = r[1]; _ = r[2]; _ = r[3];
                    rows++;
                }
        }
        sw.Stop();

        return (sw.ElapsedMilliseconds, rows);
    }

    private static (long ms, int rows) ProfileJoinPatternMulti(int size)
    {
        var tbl1 = "pat_m1";
        var tbl2 = "pat_m2";

        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"DROP TABLE IF EXISTS {tbl1}";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"DROP TABLE IF EXISTS {tbl2}";
            cmd.ExecuteNonQuery();

            cmd.CommandText = $"CREATE TABLE {tbl1} (id INTEGER PRIMARY KEY, v TEXT, gid INTEGER)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"CREATE TABLE {tbl2} (id INTEGER PRIMARY KEY, jid INTEGER, a REAL)";
            cmd.ExecuteNonQuery();

            cmd.CommandText = $"INSERT INTO {tbl1} (id, v, gid) VALUES (?, ?, ?)";
            for (int i = 0; i < size; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = $"v_{i}" });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i % 100 });
                cmd.ExecuteNonQuery();
            }

            cmd.CommandText = $"INSERT INTO {tbl2} (id, jid, a) VALUES (?, ?, ?)";
            for (int i = 0; i < size; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 1, Value = i + 1 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 2, Value = i % 100 });
                cmd.Parameters.Add(new SatsaviParameter { ParameterIndex = 3, Value = i * 1.5 });
                cmd.ExecuteNonQuery();
            }
        }

        var sw = Stopwatch.StartNew();
        int rows = 0;
        using (var cmd = _db!.CreateCommand())
        {
            cmd.CommandText = $"SELECT t1.id, t1.v, t2.jid, t2.a FROM {tbl1} t1 INNER JOIN {tbl2} t2 ON t1.gid = t2.jid AND t1.id <= 100";
            using (var r = cmd.ExecuteReader())
                while (r.Read())
                {
                    _ = r[0]; _ = r[1]; _ = r[2]; _ = r[3];
                    rows++;
                }
        }
        sw.Stop();

        return (sw.ElapsedMilliseconds, rows);
    }
}
