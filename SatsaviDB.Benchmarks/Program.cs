using System.Diagnostics;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Benchmarks;

internal static class Program
{
    private static int Main(string[] args)
    {
        var options = BenchmarkOptions.Parse(args);
        using var conn = new SatsaviConnection(":memory:");
        conn.Open();

        var benchmarks = new BenchmarkCase[]
        {
            new("scan", "full_scan", "SELECT id, category, amount, name FROM bench"),
            new("scan", "wide_projection", "SELECT id, category, amount, name, payload FROM bench"),
            new("scan", "text_projection", "SELECT name, payload FROM bench"),
            new("point", "indexed_point", "SELECT id, category, amount FROM bench WHERE id = 777"),
            new("point", "prepared_repeated", "SELECT amount FROM bench WHERE id = ?1", PreparedPointLookup: true),
            new("index", "where_selective", "SELECT id, amount FROM bench WHERE category = 7"),
            new("index", "indexed_range", "SELECT id, amount FROM bench WHERE id >= 1000 AND id < 2000"),
            new("index", "covering_index_projection", "SELECT category, amount FROM bench WHERE category = 7 ORDER BY amount LIMIT 100"),
            new("index", "covering_index_projection_desc", "SELECT category, amount FROM bench WHERE category = 7 ORDER BY amount DESC LIMIT 100"),
            new("index", "covering_index_residual_where", "SELECT category, name FROM bench WHERE category = 7 AND name = 'name-999' ORDER BY amount"),
            new("sort", "order_by", "SELECT id, amount FROM bench ORDER BY amount"),
            new("sort", "order_by_limit", "SELECT id, amount FROM bench ORDER BY amount LIMIT 100"),
            new("sort", "order_by_text", "SELECT id, name FROM bench ORDER BY name LIMIT 1000"),
            new("aggregate", "count_all", "SELECT COUNT(*) FROM bench"),
            new("aggregate", "group_by", "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category"),
            new("aggregate", "group_by_having", "SELECT category, COUNT(*), SUM(amount) FROM bench GROUP BY category HAVING COUNT(*) > 10"),
            new("join", "join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id < 2000"),
            new("join", "rowid_range_join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200"),
            new("join", "aggregate_rowid_range_join", "SELECT SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200"),
            new("join", "grouped_aggregate_rowid_range_join", "SELECT l.label, COUNT(*), SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200 GROUP BY l.label"),
            new("join", "composite_index_join", "SELECT b.id, p.label FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000"),
            new("join", "prepared_aggregate_rowid_range_join", "SELECT SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200", PreparedStatement: true),
            new("join", "prepared_grouped_aggregate_rowid_range_join", "SELECT l.label, COUNT(*), SUM(b.amount) FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 200 GROUP BY l.label", PreparedStatement: true),
            new("join", "prepared_composite_index_join", "SELECT b.id, p.label FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000", PreparedStatement: true),
            new("join", "composite_index_join_covering_inner", "SELECT p.category, p.bucket, p.label FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000"),
            new("join", "composite_index_join_noncovering_inner", "SELECT p.category, p.bucket, p.notes FROM bench b JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100) WHERE b.id < 2000"),
            new("join", "selective_outer_join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE b.id >= 100 AND b.id < 110"),
            new("join", "selective_inner_join", "SELECT b.id, l.label FROM bench b JOIN lookup l ON b.category = l.category WHERE l.category = 7"),
            new("subquery", "subquery_in", "SELECT id FROM bench WHERE category IN (SELECT category FROM lookup WHERE category < 5)"),
            new("subquery", "subquery_exists", "SELECT id FROM bench b WHERE EXISTS (SELECT 1 FROM lookup l WHERE l.category = b.category AND l.category < 5)"),
            new("subquery", "scalar_subquery", "SELECT id, (SELECT label FROM lookup l WHERE l.category = b.category) FROM bench b WHERE id < 1000"),
            new("cte", "cte", "WITH hot AS (SELECT id, amount FROM bench WHERE amount > 500) SELECT COUNT(*) FROM hot"),
            new("cte", "recursive_cte", "WITH RECURSIVE cnt(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM cnt WHERE n<1000) SELECT MAX(n) FROM cnt"),
            new("window", "window", "SELECT id, ROW_NUMBER() OVER (ORDER BY amount) FROM bench LIMIT 1000"),
            new("window", "window_partition", "SELECT category, amount, ROW_NUMBER() OVER (PARTITION BY category ORDER BY amount) FROM bench LIMIT 1000"),
            new("function", "like_prefix", "SELECT id FROM bench WHERE name LIKE 'name-12%' ORDER BY id"),
            new("function", "like_prefix_indexed", "SELECT id FROM bench WHERE name LIKE 'name-12%'", SetupSql: "CREATE INDEX IF NOT EXISTS idx_bench_name ON bench(name)"),
            new("function", "string_function", "SELECT lower(name), length(payload) FROM bench WHERE id < 1000"),
            new("compound", "union_all", "SELECT id FROM bench WHERE id < 500 UNION ALL SELECT id FROM bench WHERE id >= 500 AND id < 1000"),
            new("compound", "union_distinct", "SELECT category FROM bench WHERE id < 2000 UNION SELECT category FROM lookup"),
        };

        if (options.ListOnly)
        {
            Console.WriteLine("category,scenario,sqlite,prepared,sql");
            foreach (var benchmark in benchmarks)
            {
                if (options.ShouldRun(benchmark))
                    Console.WriteLine($"{benchmark.Category},{benchmark.Name},{benchmark.CompareSqlite},{benchmark.PreparedPointLookup || benchmark.PreparedStatement},\"{benchmark.Sql.Replace("\"", "\"\"")}\"");
            }

            return 0;
        }

        Console.WriteLine($"SQL benchmarks | rows={options.Rows} iterations={options.Iterations} warmup={options.WarmupIterations} runs={options.Runs} sqlite={options.CompareSqlite} filter={options.ScenarioFilter ?? "all"}");
        Console.WriteLine("engine,category,scenario,run,iterations,rows,total_ms,avg_ms,rows_per_sec,allocated_bytes,gen0,gen1,gen2");

        Seed(conn, options.Rows);

        foreach (var benchmark in benchmarks)
        {
            if (!options.ShouldRun(benchmark))
                continue;
            for (int run = 1; run <= options.Runs; run++)
                RunSatsaviBenchmark(conn, benchmark, options, run);
        }

        if (options.CompareSqlite)
        {
            using var sqlite = new SqliteConnection("Data Source=:memory:");
            sqlite.Open();
            Seed(sqlite, options.Rows);

            foreach (var benchmark in benchmarks)
            {
                if (!benchmark.CompareSqlite || !options.ShouldRun(benchmark))
                    continue;
                for (int run = 1; run <= options.Runs; run++)
                    RunSqliteBenchmark(sqlite, benchmark, options, run);
            }
        }

        return 0;
    }

    private static void Seed(SatsaviConnection conn, int rows)
    {
        Exec(conn, "CREATE TABLE bench(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT, payload TEXT)");
        Exec(conn, "CREATE TABLE lookup(category INTEGER PRIMARY KEY, label TEXT)");
        Exec(conn, "CREATE TABLE lookup_pair(category INTEGER, bucket INTEGER, label TEXT, notes TEXT)");
        Exec(conn, "CREATE INDEX idx_bench_category_amount ON bench(category, amount)");
        Exec(conn, "CREATE INDEX idx_bench_category_amount_name ON bench(category, amount, name)");
        Exec(conn, "CREATE INDEX idx_bench_amount ON bench(amount)");
        Exec(conn, "CREATE INDEX idx_lookup_pair_category_bucket_label ON lookup_pair(category, bucket, label)");

        Exec(conn, "BEGIN");
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO lookup(category, label) VALUES (?1, ?2)";
            cmd.Prepare();
            for (int i = 0; i < 32; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", "label-" + i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO lookup_pair(category, bucket, label, notes) VALUES (?1, ?2, ?3, ?4)";
            cmd.Prepare();
            for (int category = 0; category < 32; category++)
            {
                for (int bucket = 0; bucket < 10; bucket++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("?1", category);
                    cmd.Parameters.AddWithValue("?2", bucket);
                    cmd.Parameters.AddWithValue("?3", "pair-" + category + "-" + bucket);
                    cmd.Parameters.AddWithValue("?4", "notes-" + category + "-" + bucket);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO bench(id, category, amount, name, payload) VALUES (?1, ?2, ?3, ?4, ?5)";
            cmd.Prepare();
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i & 31);
                cmd.Parameters.AddWithValue("?3", (i * 37) % 1000);
                cmd.Parameters.AddWithValue("?4", "name-" + i);
                cmd.Parameters.AddWithValue("?5", "payload-" + (i % 128));
                cmd.ExecuteNonQuery();
            }
        }
        Exec(conn, "COMMIT");
        Exec(conn, "ANALYZE");
    }

    private static void Seed(SqliteConnection conn, int rows)
    {
        Exec(conn, "CREATE TABLE bench(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER, name TEXT, payload TEXT)");
        Exec(conn, "CREATE TABLE lookup(category INTEGER PRIMARY KEY, label TEXT)");
        Exec(conn, "CREATE TABLE lookup_pair(category INTEGER, bucket INTEGER, label TEXT, notes TEXT)");
        Exec(conn, "CREATE INDEX idx_bench_category_amount ON bench(category, amount)");
        Exec(conn, "CREATE INDEX idx_bench_category_amount_name ON bench(category, amount, name)");
        Exec(conn, "CREATE INDEX idx_bench_amount ON bench(amount)");
        Exec(conn, "CREATE INDEX idx_lookup_pair_category_bucket_label ON lookup_pair(category, bucket, label)");

        Exec(conn, "BEGIN");
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO lookup(category, label) VALUES (?1, ?2)";
            for (int i = 0; i < 32; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", "label-" + i);
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO lookup_pair(category, bucket, label, notes) VALUES (?1, ?2, ?3, ?4)";
            for (int category = 0; category < 32; category++)
            {
                for (int bucket = 0; bucket < 10; bucket++)
                {
                    cmd.Parameters.Clear();
                    cmd.Parameters.AddWithValue("?1", category);
                    cmd.Parameters.AddWithValue("?2", bucket);
                    cmd.Parameters.AddWithValue("?3", "pair-" + category + "-" + bucket);
                    cmd.Parameters.AddWithValue("?4", "notes-" + category + "-" + bucket);
                    cmd.ExecuteNonQuery();
                }
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO bench(id, category, amount, name, payload) VALUES (?1, ?2, ?3, ?4, ?5)";
            for (int i = 1; i <= rows; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("?1", i);
                cmd.Parameters.AddWithValue("?2", i & 31);
                cmd.Parameters.AddWithValue("?3", (i * 37) % 1000);
                cmd.Parameters.AddWithValue("?4", "name-" + i);
                cmd.Parameters.AddWithValue("?5", "payload-" + (i % 128));
                cmd.ExecuteNonQuery();
            }
        }
        Exec(conn, "COMMIT");
        Exec(conn, "ANALYZE");
    }

    private static void RunSatsaviBenchmark(SatsaviConnection conn, BenchmarkCase benchmark, BenchmarkOptions options, int run)
    {
        if (benchmark.SetupSql != null)
            Exec(conn, benchmark.SetupSql);

        for (int i = 0; i < options.WarmupIterations; i++)
            Execute(conn, benchmark, i);

        SatsaviCommand? preparedCommand = null;
        SatsaviParameter? preparedParameter = null;
        if (benchmark.PreparedPointLookup || benchmark.PreparedStatement)
        {
            preparedCommand = conn.CreateCommand();
            preparedCommand.CommandText = benchmark.Sql;
            preparedCommand.Prepare();
            if (benchmark.PreparedPointLookup)
                preparedParameter = preparedCommand.Parameters.AddWithValue("?1", 1);
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long totalRows = 0;

        var sw = Stopwatch.StartNew();
        if (benchmark.PreparedPointLookup)
            totalRows = ExecutePreparedRepeated(preparedCommand!, preparedParameter!, options.Iterations);
        else if (benchmark.PreparedStatement)
            totalRows = ExecutePreparedRepeated(preparedCommand!, options.Iterations);
        else
            for (int i = 0; i < options.Iterations; i++)
                totalRows += Execute(conn, benchmark, i);
        sw.Stop();

        preparedCommand?.Dispose();

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        double totalMs = sw.Elapsed.TotalMilliseconds;
        double rowsPerSec = totalRows == 0 || totalMs <= 0 ? 0 : totalRows / sw.Elapsed.TotalSeconds;
        Console.WriteLine(
            $"satsavi,{benchmark.Category},{benchmark.Name},{run},{options.Iterations},{totalRows},{totalMs:F3},{totalMs / options.Iterations:F3},{rowsPerSec:F0},{allocated},{GC.CollectionCount(0) - gen0Before},{GC.CollectionCount(1) - gen1Before},{GC.CollectionCount(2) - gen2Before}");
    }

    private static void RunSqliteBenchmark(SqliteConnection conn, BenchmarkCase benchmark, BenchmarkOptions options, int run)
    {
        if (benchmark.SetupSql != null)
            Exec(conn, benchmark.SetupSql);

        for (int i = 0; i < options.WarmupIterations; i++)
            Execute(conn, benchmark, i);

        SqliteCommand? preparedCommand = null;
        SqliteParameter? preparedParameter = null;
        if (benchmark.PreparedPointLookup || benchmark.PreparedStatement)
        {
            preparedCommand = conn.CreateCommand();
            preparedCommand.CommandText = benchmark.Sql;
            if (benchmark.PreparedPointLookup)
                preparedParameter = preparedCommand.Parameters.AddWithValue("?1", 1);
            preparedCommand.Prepare();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        int gen0Before = GC.CollectionCount(0);
        int gen1Before = GC.CollectionCount(1);
        int gen2Before = GC.CollectionCount(2);
        long totalRows = 0;

        var sw = Stopwatch.StartNew();
        if (benchmark.PreparedPointLookup)
            totalRows = ExecutePreparedRepeated(preparedCommand!, preparedParameter!, options.Iterations);
        else if (benchmark.PreparedStatement)
            totalRows = ExecutePreparedRepeated(preparedCommand!, options.Iterations);
        else
            for (int i = 0; i < options.Iterations; i++)
                totalRows += Execute(conn, benchmark, i);
        sw.Stop();

        preparedCommand?.Dispose();

        long allocated = GC.GetAllocatedBytesForCurrentThread() - allocatedBefore;
        double totalMs = sw.Elapsed.TotalMilliseconds;
        double rowsPerSec = totalRows == 0 || totalMs <= 0 ? 0 : totalRows / sw.Elapsed.TotalSeconds;
        Console.WriteLine(
            $"sqlite,{benchmark.Category},{benchmark.Name},{run},{options.Iterations},{totalRows},{totalMs:F3},{totalMs / options.Iterations:F3},{rowsPerSec:F0},{allocated},{GC.CollectionCount(0) - gen0Before},{GC.CollectionCount(1) - gen1Before},{GC.CollectionCount(2) - gen2Before}");
    }

    private static long ExecutePreparedRepeated(SatsaviCommand cmd, SatsaviParameter idParam, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            idParam.SetInt64(1 + (iteration % 1000));
            using var reader = cmd.ExecuteReader();
            rows += ConsumeRows(reader);
        }

        return rows;
    }

    private static long ExecutePreparedRepeated(SatsaviCommand cmd, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            using var reader = cmd.ExecuteReader();
            rows += ConsumeRows(reader);
        }

        return rows;
    }

    private static long Execute(SatsaviConnection conn, BenchmarkCase benchmark, int iteration)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = benchmark.Sql;
        if (benchmark.PreparedPointLookup)
        {
            cmd.Prepare();
            cmd.Parameters.AddWithValue("?1", 1 + (iteration % 1000));
        }
        using var reader = cmd.ExecuteReader();
        return ConsumeRows(reader);
    }

    private static long ExecutePreparedRepeated(SqliteCommand cmd, SqliteParameter idParam, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            idParam.Value = 1 + (iteration % 1000);
            using var reader = cmd.ExecuteReader();
            rows += ConsumeRows(reader);
        }

        return rows;
    }

    private static long ExecutePreparedRepeated(SqliteCommand cmd, int iterations)
    {
        long rows = 0;
        for (int iteration = 0; iteration < iterations; iteration++)
        {
            using var reader = cmd.ExecuteReader();
            rows += ConsumeRows(reader);
        }

        return rows;
    }

    private static long Execute(SqliteConnection conn, BenchmarkCase benchmark, int iteration)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = benchmark.Sql;
        if (benchmark.PreparedPointLookup)
        {
            cmd.Parameters.AddWithValue("?1", 1 + (iteration % 1000));
            cmd.Prepare();
        }
        using var reader = cmd.ExecuteReader();
        return ConsumeRows(reader);
    }

    private static long ConsumeRows(SatsaviDataReader reader)
    {
        long rows = 0;
        while (reader.Read())
        {
            rows++;
            for (int i = 0; i < reader.FieldCount; i++)
            {
                switch (reader.GetColumnType(i))
                {
                    case ColumnType.Integer:
                        _ = reader.GetInt64(i);
                        break;
                    case ColumnType.Float:
                        _ = reader.GetDouble(i);
                        break;
                    case ColumnType.Text:
                        _ = reader.GetString(i);
                        break;
                    case ColumnType.Blob:
                        _ = reader.GetBlob(i);
                        break;
                }
            }
        }

        return rows;
    }

    private static void Exec(SatsaviConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static long ConsumeRows(SqliteDataReader reader)
    {
        long rows = 0;
        while (reader.Read())
        {
            rows++;
            for (int i = 0; i < reader.FieldCount; i++)
            {
                if (!reader.IsDBNull(i))
                    _ = reader.GetValue(i);
            }
        }

        return rows;
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private readonly record struct BenchmarkCase(
        string Category,
        string Name,
        string Sql,
        bool PreparedPointLookup = false,
        bool PreparedStatement = false,
        bool CompareSqlite = true,
        string? SetupSql = null);

    private sealed class BenchmarkOptions
    {
        public int Rows { get; private init; } = ReadInt("SATSAVI_BENCH_ROWS", 10_000);
        public int Iterations { get; private init; } = ReadInt("SATSAVI_BENCH_ITERATIONS", 10);
        public int WarmupIterations { get; private init; } = ReadInt("SATSAVI_BENCH_WARMUP", 2);
        public int Runs { get; private init; } = ReadInt("SATSAVI_BENCH_RUNS", 1);
        public bool CompareSqlite { get; private init; } = ReadBool("SATSAVI_BENCH_SQLITE");
        public bool ListOnly { get; private init; }
        public string? ScenarioFilter { get; private init; }

        public static BenchmarkOptions Parse(string[] args)
        {
            int rows = ReadInt("SATSAVI_BENCH_ROWS", 10_000);
            int iterations = ReadInt("SATSAVI_BENCH_ITERATIONS", 10);
            int warmup = ReadInt("SATSAVI_BENCH_WARMUP", 2);
            int runs = ReadInt("SATSAVI_BENCH_RUNS", 1);
            bool sqlite = ReadBool("SATSAVI_BENCH_SQLITE");
            bool listOnly = false;
            string? scenario = Environment.GetEnvironmentVariable("SATSAVI_BENCH_SCENARIO");

            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--rows" && i + 1 < args.Length && int.TryParse(args[++i], out var r)) rows = r;
                else if (args[i] == "--iterations" && i + 1 < args.Length && int.TryParse(args[++i], out var it)) iterations = it;
                else if (args[i] == "--warmup" && i + 1 < args.Length && int.TryParse(args[++i], out var w)) warmup = w;
                else if (args[i] == "--runs" && i + 1 < args.Length && int.TryParse(args[++i], out var runCount)) runs = runCount;
                else if (args[i] == "--scenario" && i + 1 < args.Length) scenario = args[++i];
                else if (args[i] == "--category" && i + 1 < args.Length) scenario = args[++i];
                else if (args[i] == "--list") listOnly = true;
                else if (args[i] == "--sqlite") sqlite = true;
                else if (args[i] == "--no-sqlite") sqlite = false;
            }

            return new BenchmarkOptions
            {
                Rows = Math.Max(1, rows),
                Iterations = Math.Max(1, iterations),
                WarmupIterations = Math.Max(0, warmup),
                Runs = Math.Max(1, runs),
                CompareSqlite = sqlite,
                ListOnly = listOnly,
                ScenarioFilter = string.IsNullOrWhiteSpace(scenario) ? null : scenario.Trim(),
            };
        }

        public bool ShouldRun(BenchmarkCase benchmark)
        {
            if (ScenarioFilter == null)
                return true;

            var filters = ScenarioFilter.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var filter in filters)
            {
                if (filter == "*"
                    || string.Equals(filter, "all", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(filter, benchmark.Category, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(filter, benchmark.Name, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private static int ReadInt(string name, int fallback)
            => int.TryParse(Environment.GetEnvironmentVariable(name), out var value) ? value : fallback;

        private static bool ReadBool(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return value is "1" or "true" or "TRUE" or "yes" or "YES";
        }
    }
}
