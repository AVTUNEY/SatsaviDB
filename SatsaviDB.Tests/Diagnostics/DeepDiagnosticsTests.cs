using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;
using Xunit.Abstractions;

namespace SatsaviDB.Tests.Diagnostics;

public sealed class DeepDiagnosticsTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly string _tempDir;
    private readonly SatsaviConnection _db;
    private const int Rows = 10_000;

    public DeepDiagnosticsTests(ITestOutputHelper output)
    {
        _out = output;
        _tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"SatsaviDeep_{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_tempDir);
        _db = DbHelper.OpenFile(System.IO.Path.Combine(_tempDir, "deep.db"));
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
            CREATE TABLE wide (
                id      INTEGER PRIMARY KEY,
                i1 INTEGER, i2 INTEGER, i3 INTEGER,
                r1 REAL,    r2 REAL,    r3 REAL,
                s_short TEXT,   -- 6 chars
                s_long  TEXT,   -- 40 chars
                cat     TEXT    -- 20 distinct categories
            )
        """);
        DbHelper.Exec(_db, "CREATE INDEX idx_wide_cat ON wide (cat)");
        DbHelper.Exec(_db, "CREATE INDEX idx_wide_r1  ON wide (r1)");

        DbHelper.Exec(_db, "BEGIN");
        for (int i = 1; i <= Rows; i++)
        {
            string cat = $"Cat_{i % 20}";
            string sh  = $"S_{i:D4}";
            string lg  = $"LongString_{i:D4}_padding_padding_xxx";
            DbHelper.Exec(_db,
                $"INSERT INTO wide VALUES ({i}, {i}, {i*2}, {i*3}, " +
                $"{i * 1.1}, {i * 2.2}, {i * 3.3}, '{sh}', '{lg}', '{cat}')");
        }
        DbHelper.Exec(_db, "COMMIT");
    }

    [Fact(Skip = "bench")]
    public void DeepReport()
    {
        var results = new List<AllocResult>();
        for (int w = 0; w < 3; w++)
            DbHelper.Query(_db, "SELECT id, i1, r1, s_short FROM wide LIMIT 100");
        
        results.Add(MRaw("raw:int64-direct",
            "SELECT id, i1, i2 FROM wide", Rows, MRawMode.Int64));

        results.Add(MRaw("raw:typed-no-stringify",
            "SELECT id, i1, r1, s_short FROM wide", Rows, MRawMode.Typed));

        results.Add(MRaw("raw:getvalue-box",
            "SELECT id, i1, r1, s_short FROM wide", Rows, MRawMode.BoxedObject));
        
        results.Add(MRawCached("raw:int64-cached",
            "SELECT id, i1, i2 FROM wide", Rows, MRawMode.Int64));
        
        foreach (int n in new[] { 10, 100, 1000 })
            results.Add(MRaw($"scale:int64-limit{n}",
                $"SELECT id, i1, i2 FROM wide LIMIT {n}", n, MRawMode.Int64));
        
        results.Add(M("emit:1-int",
            "SELECT id FROM wide", Rows));

        results.Add(M("emit:3-int",
            "SELECT id, i1, i2 FROM wide", Rows));

        results.Add(M("emit:3-int+3-real",
            "SELECT id, i1, i2, r1, r2, r3 FROM wide", Rows));

        results.Add(M("emit:+short-str",
            "SELECT id, i1, r1, s_short FROM wide", Rows));

        results.Add(M("emit:+long-str",
            "SELECT id, i1, r1, s_long FROM wide", Rows));

        results.Add(M("emit:all-9-cols",
            "SELECT id,i1,i2,i3,r1,r2,r3,s_short,s_long FROM wide", Rows));
        
        results.Add(M("sort:int-key",
            "SELECT id, i1 FROM wide ORDER BY i1", Rows));

        results.Add(M("sort:real-key",
            "SELECT id, r1 FROM wide ORDER BY r1", Rows));

        results.Add(M("sort:str-key",
            "SELECT id, s_short FROM wide ORDER BY s_short", Rows));

        results.Add(M("sort:multi-key",
            "SELECT id, cat, r1 FROM wide ORDER BY cat, r1 DESC", Rows));

        results.Add(M("sort:top-k-50",
            "SELECT id, r1 FROM wide ORDER BY r1 DESC LIMIT 50", 50));

        results.Add(M("sort:top-k-500",
            "SELECT id, r1 FROM wide ORDER BY r1 DESC LIMIT 500", 500));
        results.Add(M("group:int-count",
            "SELECT i1 % 100, COUNT(*) FROM wide GROUP BY i1 % 100", 100));

        results.Add(M("group:str-count",
            "SELECT cat, COUNT(*), AVG(r1) FROM wide GROUP BY cat", 20));

        results.Add(M("group:str-sum-min-max",
            "SELECT cat, SUM(r1), MIN(r2), MAX(r3) FROM wide GROUP BY cat", 20));
        
        results.Add(M("window:row_number",
            "SELECT id, ROW_NUMBER() OVER () FROM wide LIMIT 500", 500));

        results.Add(M("window:rank-no-partition",
            "SELECT id, r1, RANK() OVER (ORDER BY r1 DESC) FROM wide LIMIT 500", 500));

        results.Add(M("window:rank-partition",
            "SELECT id, r1, RANK() OVER (PARTITION BY cat ORDER BY r1 DESC) FROM wide LIMIT 500", 500));

        results.Add(M("window:3-funcs",
            "SELECT id, r1, " +
            "ROW_NUMBER() OVER (PARTITION BY cat ORDER BY r1), " +
            "RANK()       OVER (PARTITION BY cat ORDER BY r1), " +
            "SUM(r1)      OVER (PARTITION BY cat) " +
            "FROM wide LIMIT 500", 500));
        
        results.Add(M("string:concat-2",
            "SELECT id || '-' || s_short FROM wide LIMIT 2000", 2000));

        results.Add(M("string:concat-4",
            "SELECT id || '-' || s_short || '-' || cat || '-' || i1 FROM wide LIMIT 2000", 2000));

        results.Add(M("string:like-filter",
            "SELECT id, s_short FROM wide WHERE s_short LIKE 'S_1%'", -1));

        results.Add(M("string:upper",
            "SELECT id, UPPER(s_long) FROM wide LIMIT 2000", 2000));
        
        results.Add(M("scan:full",
            "SELECT id, r1 FROM wide", Rows));

        results.Add(M("scan:index-range",
            "SELECT id, r1 FROM wide WHERE r1 BETWEEN 100 AND 5000", -1));

        results.Add(M("scan:index-point",
            "SELECT id, r1 FROM wide WHERE cat = 'Cat_5'", Rows / 20));
        
        results.Add(M("cte:simple",
            """
            WITH top AS (SELECT id, r1 FROM wide WHERE r1 > 5000)
            SELECT id, r1 FROM top ORDER BY r1 LIMIT 100
            """, 100));

        results.Add(M("subq:in-list",
            "SELECT id, r1 FROM wide WHERE cat IN (SELECT DISTINCT cat FROM wide WHERE i1 % 4 = 0)",
            -1));

        results.Add(M("subq:correlated",
            "SELECT id, r1 FROM wide w WHERE r1 > (SELECT AVG(r1) FROM wide WHERE cat = w.cat) LIMIT 200",
            200));

        results.Add(MInsert("insert:100-rows", 100));

        PrintReport(results);
    }
    
    private enum MRawMode { Int64, Typed, BoxedObject }

    private AllocResult MRaw(string label, string sql, int expectedRows, MRawMode mode)
    {
        const int Runs = 5;

        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);
        RuntimeHelpers.EnsureSufficientExecutionStack();

        // Warm-up
        {
            using var wCmd = _db.CreateCommand(sql);
            using var wRdr = wCmd.ExecuteReader();
            while (wRdr.Read()) { }
        }

        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        int actualRows = 0;

        for (int r = 0; r < Runs; r++)
        {
            using var cmd = _db.CreateCommand(sql);
            using var rdr = cmd.ExecuteReader();
            int n = rdr.FieldCount;
            int rowCount = 0;

            switch (mode)
            {
                case MRawMode.Int64:
                    while (rdr.Read())
                    {
                        for (int i = 0; i < n; i++) _ = rdr.GetInt64(i);
                        rowCount++;
                    }
                    break;

                case MRawMode.Typed:
                    while (rdr.Read())
                    {
                        _ = rdr.GetInt64(0);
                        if (n > 1) _ = rdr.GetInt64(1);
                        if (n > 2) _ = rdr.GetDouble(2);
                        if (n > 3) _ = rdr.GetString(3);
                        rowCount++;
                    }
                    break;

                case MRawMode.BoxedObject:
                    while (rdr.Read())
                    {
                        for (int i = 0; i < n; i++) _ = rdr.GetValue(i);
                        rowCount++;
                    }
                    break;
            }

            if (r == 0) actualRows = rowCount;
        }

        sw.Stop();
        long total = GC.GetTotalAllocatedBytes(precise: true) - before;
        int rc = expectedRows > 0 ? expectedRows : Math.Max(actualRows, 1);

        return new AllocResult
        {
            Label       = label,
            TotalBytes  = total,
            Runs        = Runs,
            Rows        = actualRows,
            ElapsedMs   = sw.ElapsedMilliseconds,
            GC0 = GC.CollectionCount(0) - gc0,
            GC1 = GC.CollectionCount(1) - gc1,
            GC2 = GC.CollectionCount(2) - gc2,
            BytesPerRow = total / Math.Max(rc * Runs, 1),
            BytesPerRun = total / Runs,
        };
    }

    private AllocResult MRawCached(string label, string sql, int expectedRows, MRawMode mode)
    {
        const int Runs = 5;

        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);

        {
            using var wCmd = _db.CreateCommand(sql);
            using var wRdr = wCmd.ExecuteReader();
            while (wRdr.Read()) { }
        }

        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        int actualRows = 0;

        using var cmd = _db.CreateCommand(sql);
        for (int r = 0; r < Runs; r++)
        {
            using var rdr = cmd.ExecuteReader();
            int n = rdr.FieldCount;
            int rowCount = 0;
            switch (mode)
            {
                case MRawMode.Int64:
                    while (rdr.Read()) { for (int i = 0; i < n; i++) _ = rdr.GetInt64(i); rowCount++; }
                    break;
                case MRawMode.Typed:
                    while (rdr.Read())
                    {
                        for (int i = 0; i < n; i++)
                        {
                            var dt = rdr.GetDataTypeName(i);
                            if (dt == "INTEGER") _ = rdr.GetInt64(i);
                            else if (dt == "REAL") _ = rdr.GetDouble(i);
                            else _ = rdr.GetString(i);
                        }
                        rowCount++;
                    }
                    break;
                default:
                    while (rdr.Read()) { for (int i = 0; i < n; i++) _ = rdr.GetValue(i); rowCount++; }
                    break;
            }
            if (r == 0) actualRows = rowCount;
        }

        sw.Stop();
        long total = GC.GetTotalAllocatedBytes(precise: true) - before;
        int rc = expectedRows > 0 ? expectedRows : Math.Max(actualRows, 1);

        return new AllocResult
        {
            Label       = label,
            TotalBytes  = total,
            Runs        = Runs,
            Rows        = actualRows,
            ElapsedMs   = sw.ElapsedMilliseconds,
            GC0 = GC.CollectionCount(0) - gc0,
            GC1 = GC.CollectionCount(1) - gc1,
            GC2 = GC.CollectionCount(2) - gc2,
            BytesPerRow = total / Math.Max(rc * Runs, 1),
            BytesPerRun = total / Runs,
        };
    }


    private AllocResult M(string label, string sql, int expectedRows)
    {
        const int Runs = 5;

        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);
        RuntimeHelpers.EnsureSufficientExecutionStack();

        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();
        int actualRows = 0;

        for (int r = 0; r < Runs; r++)
        {
            var rows = DbHelper.Query(_db, sql);
            if (r == 0) actualRows = rows.Count;
        }

        sw.Stop();
        long total = GC.GetTotalAllocatedBytes(precise: true) - before;
        int rc = expectedRows > 0 ? expectedRows : Math.Max(actualRows, 1);

        return new AllocResult
        {
            Label       = label,
            TotalBytes  = total,
            Runs        = Runs,
            Rows        = actualRows,
            ElapsedMs   = sw.ElapsedMilliseconds,
            GC0 = GC.CollectionCount(0) - gc0,
            GC1 = GC.CollectionCount(1) - gc1,
            GC2 = GC.CollectionCount(2) - gc2,
            BytesPerRow = total / Math.Max(rc * Runs, 1),
            BytesPerRun = total / Runs,
        };
    }

    private AllocResult MInsert(string label, int count)
    {
        DbHelper.Exec(_db, "CREATE TABLE IF NOT EXISTS ins_bench (id INTEGER PRIMARY KEY, v TEXT, n REAL)");
        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced);

        int gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2);
        long before = GC.GetTotalAllocatedBytes(precise: true);
        var sw = Stopwatch.StartNew();

        DbHelper.Exec(_db, "BEGIN");
        for (int i = 1; i <= count; i++)
            DbHelper.Exec(_db, $"INSERT OR REPLACE INTO ins_bench VALUES ({i}, 'v_{i}', {i * 1.1})");
        DbHelper.Exec(_db, "COMMIT");

        sw.Stop();
        long total = GC.GetTotalAllocatedBytes(precise: true) - before;

        return new AllocResult
        {
            Label       = label,
            TotalBytes  = total,
            Runs        = count,
            Rows        = count,
            ElapsedMs   = sw.ElapsedMilliseconds,
            GC0 = GC.CollectionCount(0) - gc0,
            GC1 = GC.CollectionCount(1) - gc1,
            GC2 = GC.CollectionCount(2) - gc2,
            BytesPerRow = total / Math.Max(count, 1),
            BytesPerRun = total / Math.Max(count, 1),
        };
    }

    private void PrintReport(List<AllocResult> results)
    {
        var groups = new Dictionary<string, List<AllocResult>>();
        foreach (var r in results)
        {
            string grp = r.Label.Contains(':') ? r.Label[..r.Label.IndexOf(':')] : "other";
            if (!groups.TryGetValue(grp, out var lst)) groups[grp] = lst = [];
            lst.Add(r);
        }

        const int W = 130;
        _out.WriteLine("");
        _out.WriteLine(new string('═', W));
        _out.WriteLine($"  SATSAVI DEEP DIAGNOSTICS  —  table 'wide' = {Rows:N0} rows");
        _out.WriteLine(new string('═', W));
        _out.WriteLine($"  {"Label",-32}  {"Per-run",10}  {"B/row",8}  {"ms/5runs",10}  {"Rows",6}  GC");
        _out.WriteLine(new string('─', W));

        foreach (var (grp, items) in groups)
        {
            items.Sort((a, b) => b.BytesPerRun.CompareTo(a.BytesPerRun));
            _out.WriteLine($"  ── {grp.ToUpperInvariant()} ──");
            foreach (var r in items)
            {
                string gcStr = r.GC0 + r.GC1 + r.GC2 > 0 ? $"{r.GC0}/{r.GC1}/{r.GC2}" : "-";
                _out.WriteLine(
                    $"  {r.Label,-32}  {Fmt(r.BytesPerRun),10}  {r.BytesPerRow,8:N0}  {r.ElapsedMs,10}  {r.Rows,6:N0}  {gcStr}");
            }
        }

        _out.WriteLine(new string('─', W));

        var byRow = new List<AllocResult>(results);
        byRow.Sort((a, b) => b.BytesPerRow.CompareTo(a.BytesPerRow));
        _out.WriteLine("  TOP 8 — bytes per row (allocation density):");
        for (int i = 0; i < Math.Min(8, byRow.Count); i++)
        {
            var r = byRow[i];
            _out.WriteLine($"    #{i+1,-3} {r.Label,-32}  {r.BytesPerRow,8:N0} B/row  ({Fmt(r.BytesPerRun)}/run)");
        }

        _out.WriteLine(new string('─', W));

        var byRun = new List<AllocResult>(results);
        byRun.Sort((a, b) => b.BytesPerRun.CompareTo(a.BytesPerRun));
        _out.WriteLine("  TOP 8 — bytes per run (total allocation):");
        for (int i = 0; i < Math.Min(8, byRun.Count); i++)
        {
            var r = byRun[i];
            _out.WriteLine($"    #{i+1,-3} {r.Label,-32}  {Fmt(r.BytesPerRun),10}/run   ({r.ElapsedMs}ms)");
        }

        _out.WriteLine(new string('═', W));
    }

    private static string Fmt(long bytes) => bytes switch
    {
        >= 1_000_000_000 => $"{bytes / 1_000_000_000.0:F2} GB",
        >= 1_000_000     => $"{bytes / 1_000_000.0:F2} MB",
        >= 1_000         => $"{bytes / 1_000.0:F1} KB",
        _                => $"{bytes} B",
    };

    private sealed class AllocResult
    {
        public string Label      { get; init; } = "";
        public long   TotalBytes { get; init; }
        public int    Runs       { get; init; }
        public int    Rows       { get; init; }
        public long   ElapsedMs  { get; init; }
        public int    GC0        { get; init; }
        public int    GC1        { get; init; }
        public int    GC2        { get; init; }
        public long   BytesPerRow { get; init; }
        public long   BytesPerRun { get; init; }
    }

    [Fact(Skip = "bench")]
    public void PinpointPerCall()
    {
        const string sql = "SELECT id, i1, i2 FROM wide";
        const int SampleRows = 200;

        for (int w = 0; w < 3; w++)
        {
            using var wc = _db.CreateCommand(sql);
            using var wr = wc.ExecuteReader();
            while (wr.Read())
            {
                _ = wr.GetInt64(0); _ = wr.GetInt64(1); _ = wr.GetInt64(2);
            }
        }

        long readAllocTotal = 0;
        {
            using var cmd = _db.CreateCommand(sql);
            using var rdr = cmd.ExecuteReader();
            int sampled = 0;
            while (rdr.Read() && sampled < SampleRows)
            {
                _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2);

                long before = GC.GetAllocatedBytesForCurrentThread();
                bool hasNext = rdr.Read();
                long after = GC.GetAllocatedBytesForCurrentThread();
                readAllocTotal += after - before;
                if (!hasNext) break;
                _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2);
                sampled++;
            }
        }

        long getAllocTotal = 0;
        {
            using var cmd = _db.CreateCommand(sql);
            using var rdr = cmd.ExecuteReader();
            int sampled = 0;
            while (rdr.Read() && sampled < SampleRows)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2);
                long after = GC.GetAllocatedBytesForCurrentThread();
                getAllocTotal += after - before;
                sampled++;
            }
        }

        long combinedAllocTotal = 0;
        {
            using var cmd = _db.CreateCommand(sql);
            using var rdr = cmd.ExecuteReader();
            int sampled = 0;
            while (sampled < SampleRows)
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                bool ok = rdr.Read();
                if (!ok) break;
                _ = rdr.GetInt64(0); _ = rdr.GetInt64(1); _ = rdr.GetInt64(2);
                long after = GC.GetAllocatedBytesForCurrentThread();
                combinedAllocTotal += after - before;
                sampled++;
            }
        }

        long readAvg     = readAllocTotal / SampleRows;
        long getAvg      = getAllocTotal / SampleRows;
        long combinedAvg = combinedAllocTotal / SampleRows;

        _out.WriteLine("");
        _out.WriteLine("PINPOINT PER-CALL ALLOCATION (steady-state, 200 rows sample)");
        _out.WriteLine($"  Read() alone         : {readAvg,6} B/row");
        _out.WriteLine($"  GetInt64()×3 alone   : {getAvg,6} B/row");
        _out.WriteLine($"  Read()+GetInt64()×3  : {combinedAvg,6} B/row");
        _out.WriteLine($"  (unexplained gap)    : {combinedAvg - readAvg - getAvg,6} B/row");
        
        long stepAllocTotal = 0;
        long colAllocTotal  = 0;
        {
            SatsaviConnection db = (SatsaviConnection)_db;
            var stmt = db.Prepare(sql);
            try
            {
                int sampled = 0;
                while (sampled < SampleRows)
                {
                    long b1 = GC.GetAllocatedBytesForCurrentThread();
                    var sr = stmt.Step();
                    long a1 = GC.GetAllocatedBytesForCurrentThread();
                    if (sr != Vdbe.StepResult.Row) break;

                    long b2 = GC.GetAllocatedBytesForCurrentThread();
                    _ = stmt.ColumnInt64(0); _ = stmt.ColumnInt64(1); _ = stmt.ColumnInt64(2);
                    long a2 = GC.GetAllocatedBytesForCurrentThread();

                    stepAllocTotal += a1 - b1;
                    colAllocTotal  += a2 - b2;
                    sampled++;
                }
            }
            finally { stmt.Dispose(); }
        }

        _out.WriteLine("");
        _out.WriteLine("PINPOINT STMT-LEVEL:");
        _out.WriteLine($"  stmt.Step() alone         : {stepAllocTotal / SampleRows,6} B/row");
        _out.WriteLine($"  stmt.ColumnInt64()×3 alone : {colAllocTotal / SampleRows,6} B/row");
    }
}
