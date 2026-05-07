using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace SatsaviDB.Tests;

public sealed class PerformanceMetrics
{
    public string Name { get; set; }
    public long ElapsedMs { get; set; }
    public long AllocatedBytes { get; set; }
    public double AllocatedKB => AllocatedBytes / 1024.0;
    public int RowCount { get; set; }
    public double ThroughputRowsPerSecond => RowCount > 0 ? (RowCount * 1000.0) / (ElapsedMs + 1) : 0;
    public long BytesPerRow => RowCount > 0 ? AllocatedBytes / RowCount : 0;

    public override string ToString()
    {
        return $"{Name:50} | Time: {ElapsedMs,6}ms | Alloc: {AllocatedKB,9:N1} KB | Rows: {RowCount,6} | B/row: {BytesPerRow,6} | Throughput: {ThroughputRowsPerSecond,10:F0} rows/sec";
    }
}

public sealed class PerformanceProfiler : IDisposable
{
    private readonly Stopwatch _stopwatch;
    private long _allocatedBefore;
    private readonly string _name;

    private PerformanceProfiler(string name)
    {
        _name = name;
        _stopwatch = new Stopwatch();
    }

    public static PerformanceProfiler Start(string name)
    {
        var profiler = new PerformanceProfiler(name);
        profiler.Begin();
        return profiler;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Begin()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        _allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        _stopwatch.Restart();
    }

    public PerformanceMetrics Stop(int rowCount = 0)
    {
        _stopwatch.Stop();
        long allocatedAfter = GC.GetAllocatedBytesForCurrentThread();

        return new PerformanceMetrics
        {
            Name = _name,
            ElapsedMs = _stopwatch.ElapsedMilliseconds,
            AllocatedBytes = Math.Max(0, allocatedAfter - _allocatedBefore),
            RowCount = rowCount
        };
    }

    public void Dispose()
    {
        // Stopwatch doesn't need disposal
    }
}

public static class PerformanceHelper
{
    public static void PrintMetrics(params PerformanceMetrics[] metrics)
    {
        Console.WriteLine();
        Console.WriteLine(new string('=', 150));
        foreach (var m in metrics)
            Console.WriteLine(m);
        Console.WriteLine(new string('=', 150));
    }

    public static void ProfileAction(string name, Action action, int expectedRows = 0)
    {
        using var profiler = PerformanceProfiler.Start(name);
        action();
        var metrics = profiler.Stop(expectedRows);
        Console.WriteLine(metrics);
    }

    public static T ProfileFunction<T>(string name, Func<T> func, int expectedRows = 0)
    {
        using var profiler = PerformanceProfiler.Start(name);
        var result = func();
        var metrics = profiler.Stop(expectedRows);
        Console.WriteLine(metrics);
        return result;
    }
}
