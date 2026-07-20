using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using SatsaviDB.Diagnostics;

namespace SatsaviDB.Benchmarks;

internal static class ScaleQualification
{
    private const int DefaultWriterCachePages = 8_000;
    private const int DefaultConcurrentReaderCachePages = 500;

    internal static int Run(string[] args)
    {
        var options = ScaleOptions.Parse(args);
        if (options.ExternalSortThresholdBytes >= 0)
            GlobalConfig.Instance.ExternalSortThreshold = options.ExternalSortThresholdBytes;
        string databasePath;
        string directory;
        if (options.ReadersOnly || options.SortOnly || options.ScanOnly || options.OpenOnly)
        {
            databasePath = Path.GetFullPath(options.DatabasePath!);
            directory = Path.GetDirectoryName(databasePath)!;
        }
        else
        {
            directory = options.Directory ?? Path.Combine(
                Path.GetTempPath(), $"satsavidb-scale-{Guid.NewGuid():N}");
            databasePath = Path.Combine(directory, "scale.satsavi");
        }
        Directory.CreateDirectory(directory);
        string outputPath = options.OutputPath ?? Path.Combine(directory,
            options.ReadersOnly ? "reader-results.json" :
            options.SortOnly ? "sort-results.json" :
            options.ScanOnly ? "scan-results.json" :
            options.OpenOnly ? "open-results.json" : "scale-results.json");
        var report = new ScaleReport
        {
            StartedUtc = DateTimeOffset.UtcNow,
            Rows = options.Rows,
            BatchSize = options.BatchSize,
            ReaderCount = options.ReaderCount,
            WriterCount = options.WriterCount,
            DatabasePath = databasePath,
            ReadersOnly = options.ReadersOnly,
            SortOnly = options.SortOnly,
            ScanOnly = options.ScanOnly,
            OpenOnly = options.OpenOnly,
            IngestOnly = options.IngestOnly,
            IngestLayout = options.IngestLayout,
            KeyOrder = options.RandomKeys ? "random" : "sequential",
            CachePages = options.CachePages > 0 ? options.CachePages : DefaultWriterCachePages,
            ReaderCachePages = options.ReaderCachePages > 0
                ? options.ReaderCachePages
                : Math.Min(options.CachePages > 0 ? options.CachePages : DefaultWriterCachePages,
                    DefaultConcurrentReaderCachePages),
        };
        BenchmarkDiagnostics.Reset();
        BenchmarkDiagnostics.Enabled = true;

        try
        {
            Console.WriteLine(
                $"SatsaviDB scale qualification | rows={options.Rows:N0} batch={options.BatchSize:N0} " +
                $"readers={options.ReaderCount} writers={options.WriterCount} " +
                $"cache_pages={report.CachePages} reader_cache_pages={report.ReaderCachePages} " +
                $"sort_threshold_bytes={GlobalConfig.Instance.ExternalSortThreshold} " +
                $"mode={(options.ReadersOnly ? "readers-only" : options.SortOnly ? "sort-only" : options.ScanOnly ? "scan-only" : options.OpenOnly ? "open-only" : "full")} " +
                $"database={databasePath}");

            if (options.ReadersOnly)
            {
                if (!File.Exists(databasePath))
                    throw new FileNotFoundException(
                        "Reader-only qualification database does not exist.", databasePath);
                using (var connection = OpenExisting(databasePath, report.ReaderCachePages))
                {
                    connection.ExecuteNonQuery("PRAGMA query_only=1");
                    ValidateCount(connection, options.Rows);
                }
                ForceFullCollection();
                report.Measurements.Add(MeasureConcurrentReaders(databasePath, options));
                report.DatabaseBytes = FileSize(databasePath);
                report.WalBytes = FileSize(databasePath + "-wal");
                report.Status = "passed";
                report.CompletedUtc = DateTimeOffset.UtcNow;
                WriteReport(report, outputPath);
                PrintSummary(report, outputPath);
                return 0;
            }

            if (options.SortOnly)
            {
                if (!File.Exists(databasePath))
                    throw new FileNotFoundException(
                        "Sort-only qualification database does not exist.", databasePath);
                using (var connection = OpenExisting(databasePath, report.CachePages))
                {
                    connection.ExecuteNonQuery("PRAGMA query_only=1");
                    ValidateCount(connection, options.Rows);
                }
                ForceFullCollection();
                using (var connection = OpenExisting(databasePath, report.CachePages))
                {
                    connection.ExecuteNonQuery("PRAGMA query_only=1");
                    report.Measurements.Add(MeasureReader(
                        connection,
                        "sort-unbounded",
                        "SELECT id, name FROM scale_rows ORDER BY name DESC, id",
                        static reader => reader.GetInt64(0) + (reader.GetString(1)?.Length ?? 0),
                        options.Rows));
                }
                report.DatabaseBytes = FileSize(databasePath);
                report.WalBytes = FileSize(databasePath + "-wal");
                report.Status = "passed";
                report.CompletedUtc = DateTimeOffset.UtcNow;
                WriteReport(report, outputPath);
                PrintSummary(report, outputPath);
                return 0;
            }

            if (options.ScanOnly)
            {
                if (!File.Exists(databasePath))
                    throw new FileNotFoundException(
                        "Scan-only qualification database does not exist.", databasePath);
                using (var connection = OpenExisting(databasePath, report.CachePages))
                {
                    connection.ExecuteNonQuery("PRAGMA query_only=1");
                    ValidateCount(connection, options.Rows);
                }
                ForceFullCollection();
                using (var connection = OpenExisting(databasePath, report.CachePages))
                {
                    connection.ExecuteNonQuery("PRAGMA query_only=1");
                    report.Measurements.Add(MeasureReader(
                        connection,
                        "scan-narrow-cold-connection",
                        "SELECT id, amount FROM scale_rows",
                        static reader => reader.GetInt64(0) ^ reader.GetInt64(1),
                        options.Rows));
                    report.Measurements.Add(MeasureReader(
                        connection,
                        "scan-narrow-warm",
                        "SELECT id, amount FROM scale_rows",
                        static reader => reader.GetInt64(0) ^ reader.GetInt64(1),
                        options.Rows));
                    report.Measurements.Add(MeasureReader(
                        connection,
                        "scan-wide-warm",
                        "SELECT id, name, payload FROM scale_rows",
                        static reader => reader.GetInt64(0) +
                            (reader.GetString(1)?.Length ?? 0) +
                            (reader.GetString(2)?.Length ?? 0),
                        options.Rows));
                }
                report.DatabaseBytes = FileSize(databasePath);
                report.WalBytes = FileSize(databasePath + "-wal");
                report.Status = "passed";
                report.CompletedUtc = DateTimeOffset.UtcNow;
                WriteReport(report, outputPath);
                PrintSummary(report, outputPath);
                return 0;
            }

            if (options.OpenOnly)
            {
                if (!File.Exists(databasePath))
                    throw new FileNotFoundException(
                        "Open-only qualification database does not exist.", databasePath);
                using (var connection = OpenExisting(databasePath, report.CachePages))
                {
                    connection.ExecuteNonQuery("PRAGMA query_only=1");
                    ValidateCount(connection, options.Rows);
                }
                ForceFullCollection();
                report.Measurements.Add(MeasureColdOpens(databasePath, options, executeLookup: false));
                report.Measurements.Add(MeasureColdOpens(databasePath, options, executeLookup: true));
                report.DatabaseBytes = FileSize(databasePath);
                report.WalBytes = FileSize(databasePath + "-wal");
                report.Status = "passed";
                report.CompletedUtc = DateTimeOffset.UtcNow;
                WriteReport(report, outputPath);
                PrintSummary(report, outputPath);
                return 0;
            }

            using (var connection = Open(databasePath, options.CachePages))
            {
                CreateSchema(connection, options);
                var batchSamples = new List<ScaleBatchSample>();
                ScaleMeasurement bulkLoad = Measure(
                    connection,
                    "bulk-load",
                    operations: options.Rows,
                    () => Seed(connection, options, batchSamples),
                    expectedRows: options.Rows);
                bulkLoad.BatchSamples.AddRange(batchSamples);
                report.Measurements.Add(bulkLoad);
                connection.ExecuteNonQuery("ANALYZE");
                ValidateCount(connection, options.Rows);
            }

            if (options.IngestOnly)
            {
                report.DatabaseBytes = FileSize(databasePath);
                report.WalBytes = FileSize(databasePath + "-wal");
                report.Status = "passed";
                report.CompletedUtc = DateTimeOffset.UtcNow;
                WriteReport(report, outputPath);
                PrintSummary(report, outputPath);
                return 0;
            }

            ForceFullCollection();
            using (var connection = Open(databasePath, options.CachePages))
            {
                CapturePlan(report, connection, "point-hit",
                    "SELECT amount FROM scale_rows WHERE id = 1");
                CapturePlan(report, connection, "secondary-range",
                    "SELECT COUNT(*) FROM scale_rows WHERE category = 1 AND amount >= 1000 AND amount < 11000");
                CapturePlan(report, connection, "sort",
                    "SELECT id, name FROM scale_rows ORDER BY name DESC, id");
                CapturePlan(report, connection, "group",
                    "SELECT category, COUNT(*), SUM(amount) FROM scale_rows GROUP BY category ORDER BY category");
                CapturePlan(report, connection, "join",
                    "SELECT r.id, d.category FROM scale_rows r JOIN scale_dimension d ON d.category = r.category");
                report.Measurements.Add(MeasurePointLookups(
                    connection, "point-hit-cold-connection", options, hits: true));
                report.Measurements.Add(MeasurePointLookups(
                    connection, "point-hit-warm", options, hits: true));
                report.Measurements.Add(MeasurePointLookups(
                    connection, "point-miss-warm", options, hits: false));
                report.Measurements.Add(MeasureSecondaryRanges(connection, options));
                report.Measurements.Add(MeasureReader(
                    connection,
                    "scan-narrow-after-point-workload",
                    "SELECT id, amount FROM scale_rows",
                    static reader => reader.GetInt64(0) ^ reader.GetInt64(1),
                    options.Rows));
                report.Measurements.Add(MeasureReader(
                    connection,
                    "scan-narrow-warm",
                    "SELECT id, amount FROM scale_rows",
                    static reader => reader.GetInt64(0) ^ reader.GetInt64(1),
                    options.Rows));
                report.Measurements.Add(MeasureReader(
                    connection,
                    "scan-wide-warm",
                    "SELECT id, name, payload FROM scale_rows",
                    static reader => reader.GetInt64(0) +
                        (reader.GetString(1)?.Length ?? 0) +
                        (reader.GetString(2)?.Length ?? 0),
                    options.Rows));
                report.Measurements.Add(MeasureReader(
                    connection,
                    "sort-unbounded",
                    "SELECT id, name FROM scale_rows ORDER BY name DESC, id",
                    static reader => reader.GetInt64(0) + (reader.GetString(1)?.Length ?? 0),
                    options.Rows));
                report.Measurements.Add(MeasureReader(
                    connection,
                    "group-aggregate",
                    "SELECT category, COUNT(*), SUM(amount) FROM scale_rows GROUP BY category ORDER BY category",
                    static reader => reader.GetInt64(0) + reader.GetInt64(1) + reader.GetInt64(2),
                    expectedRows: Math.Min(options.Rows, 256)));
                report.Measurements.Add(MeasureReader(
                    connection,
                    "indexed-join-high-cardinality",
                    "SELECT r.id, d.category FROM scale_rows r JOIN scale_dimension d ON d.category = r.category",
                    static reader => reader.GetInt64(0) ^ reader.GetInt64(1),
                    options.Rows));
            }

            report.Measurements.Add(MeasureConcurrentReaders(databasePath, options));
            report.Measurements.Add(MeasureConcurrentWriters(databasePath, options));

            using (var connection = Open(databasePath, options.CachePages))
            {
                report.Measurements.Add(Measure(
                    connection,
                    "checkpoint-truncate",
                    operations: 1,
                    () =>
                    {
                        var checkpoint = connection.Checkpoint(SatsaviCheckpointMode.Truncate);
                        if (checkpoint.Busy)
                            throw new InvalidOperationException("Scale checkpoint was unexpectedly busy.");
                        return checkpoint.CheckpointedPages;
                    }));
                string integrity = Convert.ToString(
                    connection.ExecuteScalar("PRAGMA integrity_check"),
                    CultureInfo.InvariantCulture) ?? string.Empty;
                if (!string.Equals(integrity, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Integrity check failed: {integrity}");
            }

            ForceFullCollection();
            report.Measurements.Add(MeasureReopen(databasePath, options));
            report.DatabaseBytes = FileSize(databasePath);
            report.WalBytes = FileSize(databasePath + "-wal");
            report.Status = "passed";
            report.CompletedUtc = DateTimeOffset.UtcNow;
            WriteReport(report, outputPath);
            PrintSummary(report, outputPath);
            return 0;
        }
        catch (Exception exception)
        {
            report.Status = "failed";
            report.Error = exception.ToString();
            report.CompletedUtc = DateTimeOffset.UtcNow;
            WriteReport(report, outputPath);
            Console.Error.WriteLine(exception);
            Console.Error.WriteLine($"Scale report: {outputPath}");
            return 1;
        }
        finally
        {
            BenchmarkDiagnostics.Enabled = false;
            if (!options.KeepDatabase && !options.ReadersOnly && !options.SortOnly && !options.ScanOnly && !options.OpenOnly)
            {
                try { Directory.Delete(directory, recursive: true); }
                catch { }
            }
        }
    }

    private static SatsaviConnection Open(string path, int cachePages = 0)
    {
        var connection = new SatsaviConnection(path)
        {
            PageCacheSizePages = cachePages > 0 ? cachePages : DefaultWriterCachePages,
        };
        connection.Open();
        connection.ExecuteNonQuery("PRAGMA journal_mode=WAL");
        connection.ExecuteNonQuery("PRAGMA synchronous=FULL");
        connection.BusyTimeout = 30_000;
        return connection;
    }

    private static SatsaviConnection OpenExisting(string path, int cachePages = 0)
    {
        var connection = new SatsaviConnection(path)
        {
            PageCacheSizePages = cachePages > 0 ? cachePages : DefaultWriterCachePages,
        };
        connection.Open();
        connection.BusyTimeout = 30_000;
        connection.ExecuteNonQuery("PRAGMA synchronous=FULL");
        return connection;
    }

    private static void CreateSchema(SatsaviConnection connection, ScaleOptions options)
    {
        string idDefinition = options.IngestLayout == "heap"
            ? "id INTEGER"
            : "id INTEGER PRIMARY KEY";
        connection.ExecuteNonQuery(
            "CREATE TABLE scale_rows(" +
            idDefinition + ", category INTEGER, amount INTEGER, name TEXT, payload TEXT)");
        if (options.IngestLayout is "one-index" or "two-index")
            connection.ExecuteNonQuery(
                "CREATE INDEX idx_scale_category_amount ON scale_rows(category, amount)");
        if (options.IngestLayout == "two-index")
            connection.ExecuteNonQuery(
                "CREATE INDEX idx_scale_name ON scale_rows(name)");
        connection.ExecuteNonQuery(
            "CREATE TABLE scale_dimension(category INTEGER PRIMARY KEY, label TEXT)");
        connection.ExecuteNonQuery(
            "CREATE TABLE scale_writes(id INTEGER PRIMARY KEY, writer INTEGER, sequence INTEGER)");

        connection.ExecuteNonQuery("BEGIN");
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO scale_dimension VALUES (?1, ?2)";
        insert.Prepare();
        var category = insert.Parameters.AddWithValue("?1", 0L);
        var label = insert.Parameters.AddWithValue("?2", string.Empty);
        for (int i = 0; i < 256; i++)
        {
            category.SetInt64(i);
            label.SetText($"category-{i:D3}");
            insert.ExecuteNonQuery();
        }
        connection.ExecuteNonQuery("COMMIT");
    }

    private static long Seed(
        SatsaviConnection connection,
        ScaleOptions options,
        List<ScaleBatchSample> samples)
    {
        string[] names = new string[65_536];
        for (int i = 0; i < names.Length; i++)
            names[i] = $"name-{i:D5}";
        string payload = new('x', options.PayloadBytes);

        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT INTO scale_rows VALUES (?1, ?2, ?3, ?4, ?5)";
        insert.Prepare();
        var id = insert.Parameters.AddWithValue("?1", 0L);
        var category = insert.Parameters.AddWithValue("?2", 0L);
        var amount = insert.Parameters.AddWithValue("?3", 0L);
        var name = insert.Parameters.AddWithValue("?4", string.Empty);
        var rowPayload = insert.Parameters.AddWithValue("?5", payload);

        long inserted = 0;
        while (inserted < options.Rows)
        {
            int batch = (int)Math.Min(options.BatchSize, options.Rows - inserted);
            SatsaviStorageMetrics metricsBefore = connection.GetStorageMetrics();
            long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
            long batchStarted = Stopwatch.GetTimestamp();
            connection.ExecuteNonQuery("BEGIN");
            try
            {
                for (int offset = 0; offset < batch; offset++)
                {
                    long ordinal = inserted + offset;
                    long rowId = options.RandomKeys
                        ? (ordinal * 104_729 % options.Rows) + 1
                        : ordinal + 1;
                    id.SetInt64(rowId);
                    category.SetInt64(rowId & 255);
                    amount.SetInt64((rowId * 37) % 100_000);
                    name.SetText(names[(int)(rowId & 65_535)]);
                    rowPayload.SetText(payload);
                    insert.ExecuteNonQuery();
                }
                connection.ExecuteNonQuery("COMMIT");
                inserted += batch;
                TimeSpan elapsed = Stopwatch.GetElapsedTime(batchStarted);
                SatsaviStorageMetrics metrics = Subtract(
                    connection.GetStorageMetrics(), metricsBefore);
                samples.Add(new ScaleBatchSample
                {
                    CumulativeRows = inserted,
                    Rows = batch,
                    ElapsedMilliseconds = elapsed.TotalMilliseconds,
                    RowsPerSecond = batch / elapsed.TotalSeconds,
                    AllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore,
                    ReadCalls = metrics.ReadCalls,
                    WriteCalls = metrics.WriteCalls,
                    BytesRead = metrics.BytesRead,
                    BytesWritten = metrics.BytesWritten,
                    WalBytesAppended = metrics.WalBytesAppended,
                    CacheHits = metrics.CacheHits,
                    CacheMisses = metrics.CacheMisses,
                    CacheEvictions = metrics.CacheEvictions,
                    BTreeSplits = metrics.BTreeSplits,
                });
                if (inserted % Math.Max(options.BatchSize, 100_000) == 0 || inserted == options.Rows)
                    Console.WriteLine($"  loaded {inserted:N0}/{options.Rows:N0} rows");
            }
            catch
            {
                try { connection.ExecuteNonQuery("ROLLBACK"); }
                catch { }
                throw;
            }
        }
        return inserted;
    }

    private static ScaleMeasurement MeasurePointLookups(
        SatsaviConnection connection,
        string scenario,
        ScaleOptions options,
        bool hits)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT amount FROM scale_rows WHERE id = ?1";
        command.Prepare();
        var id = command.Parameters.AddWithValue("?1", 1L);
        long checksum = 0;
        var latencies = new double[options.PointOperations];
        return Measure(connection, scenario, options.PointOperations, () =>
        {
            for (int i = 0; i < options.PointOperations; i++)
            {
                long key = hits
                    ? 1 + ((long)i * 104_729 % options.Rows)
                    : options.Rows + 1L + i;
                id.SetInt64(key);
                long started = Stopwatch.GetTimestamp();
                object? value = command.ExecuteScalar();
                latencies[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (hits)
                {
                    if (value == null)
                        throw new InvalidDataException($"Indexed hit missed row {key}.");
                    checksum += Convert.ToInt64(value, CultureInfo.InvariantCulture);
                }
                else if (value != null)
                {
                    throw new InvalidDataException($"Indexed miss returned row {key}.");
                }
            }
            return hits ? options.PointOperations : 0;
        }, latencies: latencies, checksum: () => checksum);
    }

    private static ScaleMeasurement MeasureColdOpens(
        string databasePath,
        ScaleOptions options,
        bool executeLookup)
    {
        var latencies = new double[options.OpenOperations];
        long readCalls = 0;
        long writeCalls = 0;
        long syncCalls = 0;
        long bytesRead = 0;
        long bytesWritten = 0;
        long checksum = 0;
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        long workingSet = Process.GetCurrentProcess().WorkingSet64;
        var stopwatch = Stopwatch.StartNew();
        for (int i = 0; i < options.OpenOperations; i++)
        {
            long key = 1 + ((long)i * 104_729 % options.Rows);
            long started = Stopwatch.GetTimestamp();
            using var connection = new SatsaviConnection(databasePath)
            {
                PageCacheSizePages = options.CachePages > 0
                    ? options.CachePages
                    : DefaultWriterCachePages,
                BusyTimeout = 30_000,
            };
            connection.Open();
            if (connection.Schema.FindTable("scale_rows") == null)
                throw new InvalidDataException("Cold open did not load scale_rows metadata.");
            if (executeLookup)
            {
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT amount FROM scale_rows WHERE id = ?1";
                command.Parameters.AddWithValue("?1", key);
                object? value = command.ExecuteScalar();
                if (value == null)
                    throw new InvalidDataException($"Cold-open lookup missed row {key}.");
                long amount = Convert.ToInt64(value, CultureInfo.InvariantCulture);
                long expected = (key * 37) % 100_000;
                if (amount != expected)
                    throw new InvalidDataException(
                        $"Cold-open lookup returned {amount} for row {key}; expected {expected}.");
                checksum += amount;
            }
            else
            {
                checksum += connection.Schema.AllTables().Count();
            }
            SatsaviStorageMetrics metrics = connection.GetStorageMetrics();
            readCalls += metrics.ReadCalls;
            writeCalls += metrics.WriteCalls;
            syncCalls += metrics.SyncCalls;
            bytesRead += metrics.BytesRead;
            bytesWritten += metrics.BytesWritten;
            latencies[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        }
        stopwatch.Stop();
        var aggregate = new SatsaviStorageMetrics(
            0, 0, 0, 0, 0, 0, 0, 0,
            readCalls, writeCalls, syncCalls, bytesRead, bytesWritten);
        return CreateMeasurement(
            executeLookup ? "cold-open-point-lookup" : "cold-connection-open",
            options.OpenOperations,
            options.OpenOperations,
            stopwatch.Elapsed,
            latencies,
            GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore,
            GC.CollectionCount(0) - gen0,
            GC.CollectionCount(1) - gen1,
            GC.CollectionCount(2) - gen2,
            Process.GetCurrentProcess().WorkingSet64 - workingSet,
            aggregate,
            checksum);
    }

    private static ScaleMeasurement MeasureSecondaryRanges(
        SatsaviConnection connection,
        ScaleOptions options)
    {
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM scale_rows WHERE category = ?1 AND amount >= ?2 AND amount < ?3";
        command.Prepare();
        var category = command.Parameters.AddWithValue("?1", 0L);
        var minimum = command.Parameters.AddWithValue("?2", 0L);
        var maximum = command.Parameters.AddWithValue("?3", 1000L);
        const int operations = 256;
        long checksum = 0;
        var latencies = new double[operations];
        return Measure(connection, "secondary-range-count", operations, () =>
        {
            for (int i = 0; i < operations; i++)
            {
                category.SetInt64(i);
                minimum.SetInt64((i * 97) % 90_000);
                maximum.SetInt64(((i * 97) % 90_000) + 10_000);
                long started = Stopwatch.GetTimestamp();
                checksum += Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
                latencies[i] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            }
            return operations;
        }, latencies: latencies, checksum: () => checksum);
    }

    private static ScaleMeasurement MeasureReader(
        SatsaviConnection connection,
        string scenario,
        string sql,
        Func<SatsaviDataReader, long> consume,
        long expectedRows)
    {
        long checksum = 0;
        return Measure(connection, scenario, operations: 1, () =>
        {
            long count = 0;
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                checksum += consume(reader);
                count++;
            }
            if (count != expectedRows)
                throw new InvalidDataException(
                    $"{scenario} returned {count:N0} rows; expected {expectedRows:N0}.");
            return count;
        }, expectedRows, checksum: () => checksum);
    }

    private static ScaleMeasurement MeasureConcurrentReaders(
        string databasePath,
        ScaleOptions options)
    {
        int operationsPerReader = Math.Max(1, options.ConcurrentReadOperations / options.ReaderCount);
        var latencies = new double[options.ReaderCount * operationsPerReader];
        long found = 0;
        long checksum = 0;
        var connections = new SatsaviConnection[options.ReaderCount];
        var commands = new SatsaviCommand[options.ReaderCount];
        var parameters = new SatsaviParameter[options.ReaderCount];
        for (int i = 0; i < connections.Length; i++)
        {
            int readerCachePages = options.ReaderCachePages > 0
                ? options.ReaderCachePages
                : Math.Min(options.CachePages > 0 ? options.CachePages : DefaultWriterCachePages,
                    DefaultConcurrentReaderCachePages);
            connections[i] = OpenExisting(databasePath, readerCachePages);
            connections[i].ExecuteNonQuery("PRAGMA query_only=1");
            commands[i] = connections[i].CreateCommand();
            commands[i].CommandText = "SELECT amount FROM scale_rows WHERE id = ?1";
            commands[i].Prepare();
            parameters[i] = commands[i].Parameters.AddWithValue("?1", 1L);
        }
        var tasks = new Task[options.ReaderCount];
        using var ready = new CountdownEvent(tasks.Length);
        using var start = new ManualResetEventSlim(initialState: false);
        for (int readerIndex = 0; readerIndex < tasks.Length; readerIndex++)
        {
            int worker = readerIndex;
            tasks[readerIndex] = Task.Factory.StartNew(() =>
            {
                ready.Signal();
                start.Wait();
                SatsaviCommand command = commands[worker];
                SatsaviParameter id = parameters[worker];
                long localChecksum = 0;
                for (int i = 0; i < operationsPerReader; i++)
                {
                    long key = 1 + ((worker * (long)operationsPerReader + i) * 104_729 % options.Rows);
                    id.SetInt64(key);
                    long started = Stopwatch.GetTimestamp();
                    object? value = command.ExecuteScalar();
                    latencies[worker * operationsPerReader + i] =
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    if (value == null)
                        throw new InvalidDataException($"Concurrent reader missed row {key}.");
                    localChecksum += Convert.ToInt64(value, CultureInfo.InvariantCulture);
                }
                Interlocked.Add(ref checksum, localChecksum);
                Interlocked.Add(ref found, operationsPerReader);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        ready.Wait();
        ForceFullCollection();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        long workingSet = Process.GetCurrentProcess().WorkingSet64;
        var stopwatch = Stopwatch.StartNew();
        start.Set();
        try
        {
            Task.WaitAll(tasks);
            stopwatch.Stop();
            return CreateMeasurement(
                "concurrent-readers",
                found,
                found,
                stopwatch.Elapsed,
                latencies,
                GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore,
                GC.CollectionCount(0) - gen0,
                GC.CollectionCount(1) - gen1,
                GC.CollectionCount(2) - gen2,
                Process.GetCurrentProcess().WorkingSet64 - workingSet,
                AggregateMetrics(connections),
                checksum);
        }
        finally
        {
            for (int i = 0; i < connections.Length; i++)
            {
                commands[i]?.Dispose();
                connections[i]?.Dispose();
            }
        }
    }

    private static ScaleMeasurement MeasureConcurrentWriters(
        string databasePath,
        ScaleOptions options)
    {
        int operationsPerWriter = Math.Max(1, options.ConcurrentWriteOperations / options.WriterCount);
        var latencies = new double[options.WriterCount * operationsPerWriter];
        long inserted = 0;
        var connections = new SatsaviConnection[options.WriterCount];
        var commands = new SatsaviCommand[options.WriterCount];
        var ids = new SatsaviParameter[options.WriterCount];
        var writers = new SatsaviParameter[options.WriterCount];
        var sequences = new SatsaviParameter[options.WriterCount];
        for (int i = 0; i < connections.Length; i++)
        {
            connections[i] = OpenExisting(databasePath, options.CachePages);
            commands[i] = connections[i].CreateCommand();
            commands[i].CommandText = "INSERT INTO scale_writes VALUES (?1, ?2, ?3)";
            commands[i].Prepare();
            ids[i] = commands[i].Parameters.AddWithValue("?1", 0L);
            writers[i] = commands[i].Parameters.AddWithValue("?2", i);
            sequences[i] = commands[i].Parameters.AddWithValue("?3", 0L);
        }
        var tasks = new Task[options.WriterCount];
        using var ready = new CountdownEvent(tasks.Length);
        using var start = new ManualResetEventSlim(initialState: false);
        for (int writerIndex = 0; writerIndex < tasks.Length; writerIndex++)
        {
            int worker = writerIndex;
            tasks[writerIndex] = Task.Factory.StartNew(() =>
            {
                ready.Signal();
                start.Wait();
                SatsaviCommand command = commands[worker];
                SatsaviParameter id = ids[worker];
                SatsaviParameter writer = writers[worker];
                SatsaviParameter sequence = sequences[worker];
                for (int i = 0; i < operationsPerWriter; i++)
                {
                    id.SetInt64(worker * 1_000_000_000L + i + 1);
                    writer.SetInt64(worker);
                    sequence.SetInt64(i);
                    long started = Stopwatch.GetTimestamp();
                    command.ExecuteNonQuery();
                    latencies[worker * operationsPerWriter + i] =
                        Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                }
                Interlocked.Add(ref inserted, operationsPerWriter);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        ready.Wait();
        ForceFullCollection();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        long workingSet = Process.GetCurrentProcess().WorkingSet64;
        var stopwatch = Stopwatch.StartNew();
        start.Set();
        try
        {
            Task.WaitAll(tasks);
            stopwatch.Stop();
            long writerVisible = Convert.ToInt64(
                connections[0].ExecuteScalar("SELECT COUNT(*) FROM scale_writes"),
                CultureInfo.InvariantCulture);
            using var verifier = OpenExisting(databasePath, options.CachePages);
            long stored = Convert.ToInt64(
                verifier.ExecuteScalar("SELECT COUNT(*) FROM scale_writes"),
                CultureInfo.InvariantCulture);
            if (stored != inserted)
            {
                string distribution = ReadWriterDistribution(verifier);
                throw new InvalidDataException(
                    $"Concurrent writers persisted {stored:N0} rows; expected {inserted:N0} " +
                    $"(writer connection observed {writerVisible:N0}; {distribution}).");
            }
            if (writerVisible != inserted)
                throw new InvalidDataException(
                    $"Concurrent writer snapshot observed {writerVisible:N0} rows; " +
                    $"fresh connection observed {stored:N0}.");
            return CreateMeasurement(
                "concurrent-writers-autocommit",
                inserted,
                inserted,
                stopwatch.Elapsed,
                latencies,
                GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore,
                GC.CollectionCount(0) - gen0,
                GC.CollectionCount(1) - gen1,
                GC.CollectionCount(2) - gen2,
                Process.GetCurrentProcess().WorkingSet64 - workingSet,
                AggregateMetrics(connections),
                stored);
        }
        finally
        {
            for (int i = 0; i < connections.Length; i++)
            {
                commands[i]?.Dispose();
                connections[i]?.Dispose();
            }
        }
    }

    private static string ReadWriterDistribution(SatsaviConnection connection)
    {
        var values = new List<string>();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT writer, COUNT(*), MIN(sequence), MAX(sequence) " +
            "FROM scale_writes GROUP BY writer ORDER BY writer";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            values.Add(
                $"w{reader.GetInt64(0)}={reader.GetInt64(1)}" +
                $"[{reader.GetInt64(2)}..{reader.GetInt64(3)}]");
        }
        return string.Join(",", values);
    }

    private static SatsaviStorageMetrics AggregateMetrics(SatsaviConnection[] connections)
    {
        long readCalls = 0;
        long writeCalls = 0;
        long syncCalls = 0;
        long bytesRead = 0;
        long bytesWritten = 0;
        long walBytes = 0;
        long lockContentions = 0;
        long lockWait = 0;
        long writerQueueWait = 0;
        long writerQueueWaitMicroseconds = 0;
        long walBytesAppended = 0;
        long walLockHoldMicroseconds = 0;
        long cacheHits = 0;
        long cacheMisses = 0;
        long cacheEvictions = 0;
        int dirtyPages = 0;
        int cachedPages = 0;
        long btreeSplits = 0;
        long checkpointPages = 0;
        foreach (SatsaviConnection connection in connections)
        {
            SatsaviStorageMetrics metrics = connection.GetStorageMetrics();
            readCalls += metrics.ReadCalls;
            writeCalls += metrics.WriteCalls;
            syncCalls += metrics.SyncCalls;
            bytesRead += metrics.BytesRead;
            bytesWritten += metrics.BytesWritten;
            walBytes += metrics.WalBytes;
            lockContentions += metrics.LockContentions;
            lockWait += metrics.LockWaitMilliseconds;
            writerQueueWait = Math.Max(writerQueueWait, metrics.WriterQueueWaitMilliseconds);
            writerQueueWaitMicroseconds = Math.Max(
                writerQueueWaitMicroseconds, metrics.WriterQueueWaitMicroseconds);
            walBytesAppended += metrics.WalBytesAppended;
            walLockHoldMicroseconds += metrics.WalLockHoldMicroseconds;
            cacheHits += metrics.CacheHits;
            cacheMisses += metrics.CacheMisses;
            cacheEvictions += metrics.CacheEvictions;
            dirtyPages += metrics.DirtyPages;
            cachedPages += metrics.CachedPages;
            btreeSplits += metrics.BTreeSplits;
            checkpointPages += metrics.CheckpointPages;
        }
        return new SatsaviStorageMetrics(
            0, walBytes, 0, 0, 0, 0, lockContentions, lockWait,
            readCalls, writeCalls, syncCalls, bytesRead, bytesWritten)
        {
            WriterQueueWaitMilliseconds = writerQueueWait,
            WriterQueueWaitMicroseconds = writerQueueWaitMicroseconds,
            WalBytesAppended = walBytesAppended,
            WalLockHoldMicroseconds = walLockHoldMicroseconds,
            CacheHits = cacheHits,
            CacheMisses = cacheMisses,
            CacheEvictions = cacheEvictions,
            DirtyPages = dirtyPages,
            CachedPages = cachedPages,
            BTreeSplits = btreeSplits,
            CheckpointPages = checkpointPages,
        };
    }

    private static ScaleMeasurement MeasureReopen(string databasePath, ScaleOptions options)
    {
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        long workingSet = Process.GetCurrentProcess().WorkingSet64;
        var stopwatch = Stopwatch.StartNew();
        using var connection = Open(databasePath, options.CachePages);
        long rows = Convert.ToInt64(
            connection.ExecuteScalar("SELECT COUNT(*) FROM scale_rows"),
            CultureInfo.InvariantCulture);
        stopwatch.Stop();
        if (rows != options.Rows)
            throw new InvalidDataException($"Reopen found {rows:N0} rows; expected {options.Rows:N0}.");
        return CreateMeasurement(
            "reopen-and-count",
            1,
            rows,
            stopwatch.Elapsed,
            [stopwatch.Elapsed.TotalMilliseconds],
            GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore,
            GC.CollectionCount(0) - gen0,
            GC.CollectionCount(1) - gen1,
            GC.CollectionCount(2) - gen2,
            Process.GetCurrentProcess().WorkingSet64 - workingSet,
            connection.GetStorageMetrics(),
            rows);
    }

    private static ScaleMeasurement Measure(
        SatsaviConnection connection,
        string scenario,
        long operations,
        Func<long> action,
        long? expectedRows = null,
        double[]? latencies = null,
        Func<long>? checksum = null)
    {
        ForceFullCollection();
        SatsaviStorageMetrics before = connection.GetStorageMetrics();
        BenchmarkDiagnosticsSnapshot diagnosticsBefore = BenchmarkDiagnostics.Snapshot();
        long allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        int gen0 = GC.CollectionCount(0);
        int gen1 = GC.CollectionCount(1);
        int gen2 = GC.CollectionCount(2);
        long workingSet = Process.GetCurrentProcess().WorkingSet64;
        var stopwatch = Stopwatch.StartNew();
        long rows = action();
        stopwatch.Stop();
        if (expectedRows.HasValue && rows != expectedRows.Value)
            throw new InvalidDataException(
                $"{scenario} processed {rows:N0} rows; expected {expectedRows.Value:N0}.");
        SatsaviStorageMetrics delta = Subtract(connection.GetStorageMetrics(), before);
        BenchmarkDiagnosticsSnapshot diagnostics =
            BenchmarkDiagnostics.Snapshot() - diagnosticsBefore;
        return CreateMeasurement(
            scenario,
            operations,
            rows,
            stopwatch.Elapsed,
            latencies ?? [stopwatch.Elapsed.TotalMilliseconds],
            GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore,
            GC.CollectionCount(0) - gen0,
            GC.CollectionCount(1) - gen1,
            GC.CollectionCount(2) - gen2,
            Process.GetCurrentProcess().WorkingSet64 - workingSet,
            delta,
            checksum?.Invoke() ?? rows,
            diagnostics);
    }

    private static ScaleMeasurement CreateMeasurement(
        string scenario,
        long operations,
        long rows,
        TimeSpan elapsed,
        double[] latencies,
        long allocated,
        int gen0,
        int gen1,
        int gen2,
        long workingSetDelta,
        SatsaviStorageMetrics metrics,
        long checksum,
        BenchmarkDiagnosticsSnapshot diagnostics = default)
    {
        Array.Sort(latencies);
        return new ScaleMeasurement
        {
            Scenario = scenario,
            Operations = operations,
            Rows = rows,
            ElapsedMilliseconds = elapsed.TotalMilliseconds,
            MeanMilliseconds = operations == 0 ? 0 : elapsed.TotalMilliseconds / operations,
            MedianMilliseconds = Percentile(latencies, 0.50),
            P95Milliseconds = Percentile(latencies, 0.95),
            P99Milliseconds = Percentile(latencies, 0.99),
            OperationsPerSecond = operations == 0 ? 0 : operations / elapsed.TotalSeconds,
            RowsPerSecond = rows == 0 ? 0 : rows / elapsed.TotalSeconds,
            AllocatedBytes = allocated,
            Gen0Collections = gen0,
            Gen1Collections = gen1,
            Gen2Collections = gen2,
            WorkingSetDeltaBytes = workingSetDelta,
            ReadCalls = metrics.ReadCalls,
            WriteCalls = metrics.WriteCalls,
            SyncCalls = metrics.SyncCalls,
            BytesRead = metrics.BytesRead,
            BytesWritten = metrics.BytesWritten,
            WalBytes = metrics.WalBytes,
            WalBytesAppended = metrics.WalBytesAppended,
            LockContentions = metrics.LockContentions,
            LockWaitMilliseconds = metrics.LockWaitMilliseconds,
            WriterQueueWaitMilliseconds = metrics.WriterQueueWaitMilliseconds,
            WriterQueueWaitMicroseconds = metrics.WriterQueueWaitMicroseconds,
            WalLockHoldMicroseconds = metrics.WalLockHoldMicroseconds,
            CacheHits = metrics.CacheHits,
            CacheMisses = metrics.CacheMisses,
            CacheEvictions = metrics.CacheEvictions,
            DirtyPages = metrics.DirtyPages,
            CachedPages = metrics.CachedPages,
            BTreeSplits = metrics.BTreeSplits,
            CheckpointPages = metrics.CheckpointPages,
            SorterSpillBytes = diagnostics.SorterSpillBytes,
            TemporaryFileBytesRead = diagnostics.TemporaryFileBytesRead,
            TemporaryFileBytesWritten = diagnostics.TemporaryFileBytesWritten,
            SorterRuns = diagnostics.SorterRuns,
            Checksum = checksum,
        };
    }

    private static SatsaviStorageMetrics Subtract(
        SatsaviStorageMetrics after,
        SatsaviStorageMetrics before)
        => new(
            after.WalFrames - before.WalFrames,
            after.WalBytes - before.WalBytes,
            after.CheckpointAttempts - before.CheckpointAttempts,
            after.CheckpointCompletions - before.CheckpointCompletions,
            after.CheckpointBusy - before.CheckpointBusy,
            after.Recoveries - before.Recoveries,
            after.LockContentions - before.LockContentions,
            after.LockWaitMilliseconds - before.LockWaitMilliseconds,
            after.ReadCalls - before.ReadCalls,
            after.WriteCalls - before.WriteCalls,
            after.SyncCalls - before.SyncCalls,
            after.BytesRead - before.BytesRead,
            after.BytesWritten - before.BytesWritten)
        {
            WalBytesAppended = after.WalBytesAppended - before.WalBytesAppended,
            WriterQueueWaitMilliseconds =
                after.WriterQueueWaitMilliseconds - before.WriterQueueWaitMilliseconds,
            WriterQueueWaitMicroseconds =
                after.WriterQueueWaitMicroseconds - before.WriterQueueWaitMicroseconds,
            WalLockHoldMicroseconds =
                after.WalLockHoldMicroseconds - before.WalLockHoldMicroseconds,
            CacheHits = after.CacheHits - before.CacheHits,
            CacheMisses = after.CacheMisses - before.CacheMisses,
            CacheEvictions = after.CacheEvictions - before.CacheEvictions,
            DirtyPages = after.DirtyPages,
            CachedPages = after.CachedPages,
            BTreeSplits = after.BTreeSplits - before.BTreeSplits,
            CheckpointPages = after.CheckpointPages - before.CheckpointPages,
        };

    private static void ValidateCount(SatsaviConnection connection, long expectedRows)
    {
        long count = Convert.ToInt64(
            connection.ExecuteScalar("SELECT COUNT(*) FROM scale_rows"),
            CultureInfo.InvariantCulture);
        if (count != expectedRows)
            throw new InvalidDataException($"Seeded {count:N0} rows; expected {expectedRows:N0}.");
    }

    private static void CapturePlan(
        ScaleReport report,
        SatsaviConnection connection,
        string scenario,
        string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string detail = reader.GetString(3) ?? string.Empty;
            report.Plans.Add($"{scenario}: {detail}");
        }
    }

    private static double Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0) return 0;
        int index = (int)Math.Ceiling(percentile * sorted.Length) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Length - 1)];
    }

    private static void ForceFullCollection()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static long FileSize(string path)
        => File.Exists(path) ? new FileInfo(path).Length : 0;

    private static void WriteReport(ScaleReport report, string outputPath)
    {
        string? parent = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        File.WriteAllText(
            outputPath,
            JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static void PrintSummary(ScaleReport report, string outputPath)
    {
        Console.WriteLine();
        Console.WriteLine("query plans:");
        foreach (string plan in report.Plans)
            Console.WriteLine($"  {plan}");
        Console.WriteLine();
        Console.WriteLine("scenario,rows,elapsed_ms,rows_per_sec,p95_ms,p99_ms,allocated_mb,reads,writes,wal_appended_mb,lock_wait_ms");
        foreach (ScaleMeasurement item in report.Measurements)
        {
            Console.WriteLine(string.Join(',',
                item.Scenario,
                item.Rows,
                item.ElapsedMilliseconds.ToString("F3", CultureInfo.InvariantCulture),
                item.RowsPerSecond.ToString("F0", CultureInfo.InvariantCulture),
                item.P95Milliseconds.ToString("F3", CultureInfo.InvariantCulture),
                item.P99Milliseconds.ToString("F3", CultureInfo.InvariantCulture),
                (item.AllocatedBytes / 1048576d).ToString("F2", CultureInfo.InvariantCulture),
                item.ReadCalls,
                item.WriteCalls,
                (item.WalBytesAppended / 1048576d).ToString("F2", CultureInfo.InvariantCulture),
                item.LockWaitMilliseconds));
        }
        Console.WriteLine($"database_mb={report.DatabaseBytes / 1048576d:F2} report={outputPath}");
    }

    private sealed class ScaleOptions
    {
        internal long Rows { get; private init; } = 1_000_000;
        internal int BatchSize { get; private init; } = 10_000;
        internal int PayloadBytes { get; private init; } = 128;
        internal int PointOperations { get; private init; } = 5_000;
        internal int OpenOperations { get; private init; } = 100;
        internal int ConcurrentReadOperations { get; private init; } = 8_000;
        internal int ConcurrentWriteOperations { get; private init; } = 800;
        internal int ReaderCount { get; private init; } = 8;
        internal int WriterCount { get; private init; } = 8;
        internal int CachePages { get; private init; }
        internal int ReaderCachePages { get; private init; }
        internal string? Directory { get; private init; }
        internal string? OutputPath { get; private init; }
        internal bool KeepDatabase { get; private init; }
        internal bool IngestOnly { get; private init; }
        internal bool ReadersOnly { get; private init; }
        internal bool SortOnly { get; private init; }
        internal bool ScanOnly { get; private init; }
        internal bool OpenOnly { get; private init; }
        internal string? DatabasePath { get; private init; }
        internal string IngestLayout { get; private init; } = "two-index";
        internal bool RandomKeys { get; private init; }
        internal long ExternalSortThresholdBytes { get; private init; } = -1;

        internal static ScaleOptions Parse(string[] args)
        {
            long rows = 1_000_000;
            int batch = 10_000;
            int payload = 128;
            int pointOperations = 5_000;
            int openOperations = 100;
            int concurrentReads = 8_000;
            int concurrentWrites = 800;
            int readers = 8;
            int writers = 8;
            int cachePages = 0;
            int readerCachePages = 0;
            string? directory = null;
            string? output = null;
            bool keep = false;
            bool ingestOnly = false;
            bool readersOnly = false;
            bool sortOnly = false;
            bool scanOnly = false;
            bool openOnly = false;
            string? databasePath = null;
            string ingestLayout = "two-index";
            bool randomKeys = false;
            long externalSortThresholdBytes = -1;
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--rows" && i + 1 < args.Length) long.TryParse(args[++i], out rows);
                else if (args[i] == "--batch-size" && i + 1 < args.Length) int.TryParse(args[++i], out batch);
                else if (args[i] == "--payload-bytes" && i + 1 < args.Length) int.TryParse(args[++i], out payload);
                else if (args[i] == "--point-operations" && i + 1 < args.Length) int.TryParse(args[++i], out pointOperations);
                else if (args[i] == "--open-operations" && i + 1 < args.Length) int.TryParse(args[++i], out openOperations);
                else if (args[i] == "--concurrent-read-operations" && i + 1 < args.Length) int.TryParse(args[++i], out concurrentReads);
                else if (args[i] == "--concurrent-write-operations" && i + 1 < args.Length) int.TryParse(args[++i], out concurrentWrites);
                else if (args[i] == "--readers" && i + 1 < args.Length) int.TryParse(args[++i], out readers);
                else if (args[i] == "--writers" && i + 1 < args.Length) int.TryParse(args[++i], out writers);
                else if (args[i] == "--cache-pages" && i + 1 < args.Length) int.TryParse(args[++i], out cachePages);
                else if (args[i] == "--reader-cache-pages" && i + 1 < args.Length) int.TryParse(args[++i], out readerCachePages);
                else if (args[i] == "--directory" && i + 1 < args.Length) directory = args[++i];
                else if (args[i] == "--output" && i + 1 < args.Length) output = args[++i];
                else if (args[i] == "--keep-database") keep = true;
                else if (args[i] == "--ingest-only") ingestOnly = true;
                else if (args[i] == "--readers-only") readersOnly = true;
                else if (args[i] == "--sort-only") sortOnly = true;
                else if (args[i] == "--scan-only") scanOnly = true;
                else if (args[i] == "--open-only") openOnly = true;
                else if (args[i] == "--database" && i + 1 < args.Length) databasePath = args[++i];
                else if (args[i] == "--ingest-layout" && i + 1 < args.Length)
                    ingestLayout = args[++i].ToLowerInvariant();
                else if (args[i] == "--random-keys") randomKeys = true;
                else if (args[i] == "--external-sort-threshold-bytes" && i + 1 < args.Length)
                    long.TryParse(args[++i], out externalSortThresholdBytes);
            }
            if (ingestLayout is not ("heap" or "primary-key" or "one-index" or "two-index"))
                throw new ArgumentException(
                    "--ingest-layout must be heap, primary-key, one-index, or two-index.");
            if (readersOnly && string.IsNullOrWhiteSpace(databasePath))
                throw new ArgumentException(
                    "--readers-only requires --database <existing-path>.");
            if (readersOnly && (ingestOnly || sortOnly || scanOnly || openOnly))
                throw new ArgumentException(
                    "--readers-only cannot be combined with another qualification mode.");
            if (sortOnly && string.IsNullOrWhiteSpace(databasePath))
                throw new ArgumentException(
                    "--sort-only requires --database <existing-path>.");
            if (sortOnly && (readersOnly || ingestOnly || scanOnly || openOnly))
                throw new ArgumentException(
                    "--sort-only cannot be combined with another qualification mode.");
            if (scanOnly && string.IsNullOrWhiteSpace(databasePath))
                throw new ArgumentException(
                    "--scan-only requires --database <existing-path>.");
            if (scanOnly && (readersOnly || sortOnly || ingestOnly || openOnly))
                throw new ArgumentException(
                    "--scan-only cannot be combined with another qualification mode.");
            if (openOnly && string.IsNullOrWhiteSpace(databasePath))
                throw new ArgumentException(
                    "--open-only requires --database <existing-path>.");
            if (openOnly && (readersOnly || sortOnly || scanOnly || ingestOnly))
                throw new ArgumentException(
                    "--open-only cannot be combined with another qualification mode.");
            return new ScaleOptions
            {
                Rows = Math.Max(1, rows),
                BatchSize = Math.Max(1, batch),
                PayloadBytes = Math.Clamp(payload, 0, 1_048_576),
                PointOperations = Math.Max(1, pointOperations),
                OpenOperations = Math.Clamp(openOperations, 1, 10_000),
                ConcurrentReadOperations = Math.Max(1, concurrentReads),
                ConcurrentWriteOperations = Math.Max(1, concurrentWrites),
                ReaderCount = Math.Clamp(readers, 1, 64),
                WriterCount = Math.Clamp(writers, 1, 64),
                CachePages = cachePages <= 0 ? 0 : Math.Clamp(cachePages, 1, 1_000_000),
                ReaderCachePages = readerCachePages <= 0
                    ? 0
                    : Math.Clamp(readerCachePages, 1, 1_000_000),
                Directory = directory,
                OutputPath = output,
                KeepDatabase = keep,
                IngestOnly = ingestOnly,
                ReadersOnly = readersOnly,
                SortOnly = sortOnly,
                ScanOnly = scanOnly,
                OpenOnly = openOnly,
                DatabasePath = databasePath,
                IngestLayout = ingestLayout,
                RandomKeys = randomKeys,
                ExternalSortThresholdBytes = Math.Max(-1, externalSortThresholdBytes),
            };
        }
    }

    private sealed class ScaleReport
    {
        public string Status { get; set; } = "running";
        public string? Error { get; set; }
        public DateTimeOffset StartedUtc { get; set; }
        public DateTimeOffset CompletedUtc { get; set; }
        public long Rows { get; set; }
        public int BatchSize { get; set; }
        public int ReaderCount { get; set; }
        public int WriterCount { get; set; }
        public string DatabasePath { get; set; } = string.Empty;
        public bool ReadersOnly { get; set; }
        public bool SortOnly { get; set; }
        public bool ScanOnly { get; set; }
        public bool OpenOnly { get; set; }
        public bool IngestOnly { get; set; }
        public string IngestLayout { get; set; } = string.Empty;
        public string KeyOrder { get; set; } = string.Empty;
        public int CachePages { get; set; }
        public int ReaderCachePages { get; set; }
        public long DatabaseBytes { get; set; }
        public long WalBytes { get; set; }
        public List<string> Plans { get; } = [];
        public List<ScaleMeasurement> Measurements { get; } = [];
    }

    private sealed class ScaleMeasurement
    {
        public string Scenario { get; set; } = string.Empty;
        public long Operations { get; set; }
        public long Rows { get; set; }
        public double ElapsedMilliseconds { get; set; }
        public double MeanMilliseconds { get; set; }
        public double MedianMilliseconds { get; set; }
        public double P95Milliseconds { get; set; }
        public double P99Milliseconds { get; set; }
        public double OperationsPerSecond { get; set; }
        public double RowsPerSecond { get; set; }
        public long AllocatedBytes { get; set; }
        public int Gen0Collections { get; set; }
        public int Gen1Collections { get; set; }
        public int Gen2Collections { get; set; }
        public long WorkingSetDeltaBytes { get; set; }
        public long ReadCalls { get; set; }
        public long WriteCalls { get; set; }
        public long SyncCalls { get; set; }
        public long BytesRead { get; set; }
        public long BytesWritten { get; set; }
        public long WalBytes { get; set; }
        public long WalBytesAppended { get; set; }
        public long LockContentions { get; set; }
        public long LockWaitMilliseconds { get; set; }
        public long WriterQueueWaitMilliseconds { get; set; }
        public long WriterQueueWaitMicroseconds { get; set; }
        public long WalLockHoldMicroseconds { get; set; }
        public long CacheHits { get; set; }
        public long CacheMisses { get; set; }
        public long CacheEvictions { get; set; }
        public int DirtyPages { get; set; }
        public int CachedPages { get; set; }
        public long BTreeSplits { get; set; }
        public long CheckpointPages { get; set; }
        public long SorterSpillBytes { get; set; }
        public long TemporaryFileBytesRead { get; set; }
        public long TemporaryFileBytesWritten { get; set; }
        public long SorterRuns { get; set; }
        public List<ScaleBatchSample> BatchSamples { get; } = [];
        public long Checksum { get; set; }
    }

    private sealed class ScaleBatchSample
    {
        public long CumulativeRows { get; set; }
        public int Rows { get; set; }
        public double ElapsedMilliseconds { get; set; }
        public double RowsPerSecond { get; set; }
        public long AllocatedBytes { get; set; }
        public long ReadCalls { get; set; }
        public long WriteCalls { get; set; }
        public long BytesRead { get; set; }
        public long BytesWritten { get; set; }
        public long WalBytesAppended { get; set; }
        public long CacheHits { get; set; }
        public long CacheMisses { get; set; }
        public long CacheEvictions { get; set; }
        public long BTreeSplits { get; set; }
    }
}
