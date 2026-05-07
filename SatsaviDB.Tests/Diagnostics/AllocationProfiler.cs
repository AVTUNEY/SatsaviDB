using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Xunit;

namespace SatsaviDB.Tests
{
    public class AllocationProfiler : IDisposable
    {
        private readonly Dictionary<string, AllocationStats> _stats = new();
        private long _baseline;
        private long _currentTotal;
        private GCStats _gcBefore;
        private GCStats _gcAfter;

        public struct GCStats
        {
            public int Gen0Collections { get; set; }
            public int Gen1Collections { get; set; }
            public int Gen2Collections { get; set; }
        }

        public struct AllocationStats
        {
            public long TotalBytes;
            public long CountOperations;
            public long MaxSingleAlloc;
            public List<long> SnapshotHistory;

            public AllocationStats()
            {
                TotalBytes = 0;
                CountOperations = 0;
                MaxSingleAlloc = 0;
                SnapshotHistory = new();
            }

            public double BytesPerOp => CountOperations > 0 ? (double)TotalBytes / CountOperations : 0;

            public override string ToString()
            {
                var unit = TotalBytes > 1_000_000 ? "MB" : "KB";
                var size = TotalBytes > 1_000_000 ? TotalBytes / 1_000_000.0 : TotalBytes / 1_000.0;
                return $"{size:F2} {unit} ({CountOperations} ops, {BytesPerOp:F0} B/op, max {MaxSingleAlloc} B)";
            }
        }

        public void Start()
        {
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
            _gcBefore = _gcBefore with { Gen0Collections = GC.CollectionCount(0) };
            _baseline = GC.GetAllocatedBytesForCurrentThread();
            _currentTotal = _baseline;
        }

        public void Checkpoint(string label)
        {
            var current = GC.GetAllocatedBytesForCurrentThread();
            var delta = current - _currentTotal;

            if (!_stats.ContainsKey(label))
                _stats[label] = new();

            var stat = _stats[label];
            stat.TotalBytes += Math.Max(0, delta);
            stat.CountOperations++;
            stat.MaxSingleAlloc = Math.Max(stat.MaxSingleAlloc, Math.Max(0, delta));
            stat.SnapshotHistory.Add(delta);
            _stats[label] = stat;

            _currentTotal = current;
        }

        public void Snapshot(string label, int count)
        {
            var current = GC.GetAllocatedBytesForCurrentThread();
            var delta = current - _baseline;

            if (!_stats.ContainsKey(label))
                _stats[label] = new();

            var stat = _stats[label];
            stat.TotalBytes = Math.Max(0, delta);
            stat.CountOperations = count;
            stat.SnapshotHistory.Add(delta);
            _stats[label] = stat;
        }

        public void Reset()
        {
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();
            _stats.Clear();
            _baseline = GC.GetAllocatedBytesForCurrentThread();
            _currentTotal = _baseline;
        }

        public IReadOnlyDictionary<string, AllocationStats> GetStats() => _stats;

        public string Report()
        {
            var lines = new List<string>();
            lines.Add("\n╔════════════════════════════════════════════════════════════════╗");
            lines.Add("║           ALLOCATION PROFILE REPORT                           ║");
            lines.Add("╚════════════════════════════════════════════════════════════════╝\n");

            var sorted = _stats.OrderByDescending(x => x.Value.TotalBytes).ToList();

            foreach (var kvp in sorted)
            {
                var stat = kvp.Value;
                var avgDelta = stat.CountOperations > 0 ? stat.SnapshotHistory.Average() : 0;
                var variance = stat.CountOperations > 1
                    ? Math.Sqrt(stat.SnapshotHistory.Sum(x => Math.Pow(x - avgDelta, 2)) / (stat.CountOperations - 1))
                    : 0;

                lines.Add($"📊 {kvp.Key}");
                lines.Add($"   Total:     {FormatBytes(stat.TotalBytes)}");
                lines.Add($"   Count:     {stat.CountOperations:N0} operations");
                lines.Add($"   Avg/Op:    {stat.BytesPerOp:F0} bytes");
                lines.Add($"   Max:       {FormatBytes(stat.MaxSingleAlloc)}");
                lines.Add($"   Variance:  {FormatBytes((long)variance)}");
                lines.Add("");
            }

            var totalAllocs = _stats.Values.Sum(x => x.TotalBytes);
            var percentages = sorted.Take(5).Select(x =>
                $"{x.Key}: {(x.Value.TotalBytes * 100.0 / totalAllocs):F1}%");

            lines.Add($"🎯 Top 5 Allocation Sources:");
            foreach (var pct in percentages)
                lines.Add($"   {pct}");

            lines.Add($"\n📈 Total Profiled: {FormatBytes(totalAllocs)}");
            return string.Join("\n", lines);
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes > 1_000_000_000) return $"{bytes / 1_000_000_000.0:F2} GB";
            if (bytes > 1_000_000) return $"{bytes / 1_000_000.0:F2} MB";
            if (bytes > 1_000) return $"{bytes / 1_000.0:F2} KB";
            return $"{bytes} B";
        }

        public void Dispose()
        {
            GC.Collect();
        }
    }

    public static class AllocationBench
    {
        public struct BenchResult
        {
            public long ElapsedMs;
            public long AllocatedBytes;
            public long BytesPerOp;
            public int GC0Count;

            public override string ToString() =>
                $"{ElapsedMs} ms | {FormatBytes(AllocatedBytes)} alloc | {BytesPerOp} B/op | GC0: {GC0Count}";

            private static string FormatBytes(long bytes) =>
                bytes > 1_000_000 ? $"{bytes / 1_000_000.0:F2} MB" :
                bytes > 1_000 ? $"{bytes / 1_000.0:F2} KB" :
                $"{bytes} B";
        }

        public static BenchResult MeasureAllocations(
            string label,
            int iterations,
            Action<int> body,
            bool verbose = false)
        {
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();

            var gc0Before = GC.CollectionCount(0);
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < iterations; i++)
                body(i);
            sw.Stop();

            var allocAfter = GC.GetAllocatedBytesForCurrentThread();
            var gc0After = GC.CollectionCount(0);
            var allocated = Math.Max(0, allocAfter - allocBefore);

            var result = new BenchResult
            {
                ElapsedMs = sw.ElapsedMilliseconds,
                AllocatedBytes = allocated,
                BytesPerOp = iterations > 0 ? allocated / iterations : 0,
                GC0Count = gc0After - gc0Before
            };

            if (verbose)
                Console.WriteLine($"✓ {label}: {result}");

            return result;
        }

        public static void CompareAllocations(string name1, string name2, Action body1, Action body2, int iterations = 1)
        {
            var r1 = MeasureAllocations(name1, iterations, _ => body1(), verbose: true);
            var r2 = MeasureAllocations(name2, iterations, _ => body2(), verbose: true);

            var ratio = r2.AllocatedBytes > 0 ? (double)r1.AllocatedBytes / r2.AllocatedBytes : 1.0;
            var diff = ((r1.AllocatedBytes - r2.AllocatedBytes) * 100.0 / Math.Max(1, r2.AllocatedBytes));

            Console.WriteLine($"\n🔍 Comparison:");
            Console.WriteLine($"   {name1} is {ratio:F2}× vs {name2}");
            Console.WriteLine($"   Difference: {(diff > 0 ? "+" : "")}{diff:F1}%");
        }
    }
}
