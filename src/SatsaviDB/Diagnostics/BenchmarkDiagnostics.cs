namespace SatsaviDB.Diagnostics;

internal readonly record struct BenchmarkDiagnosticsSnapshot(
    long SorterSpillBytes,
    long TemporaryFileBytesRead,
    long TemporaryFileBytesWritten,
    long SorterRuns)
{
    public static BenchmarkDiagnosticsSnapshot operator -(
        BenchmarkDiagnosticsSnapshot after,
        BenchmarkDiagnosticsSnapshot before)
        => new(
            after.SorterSpillBytes - before.SorterSpillBytes,
            after.TemporaryFileBytesRead - before.TemporaryFileBytesRead,
            after.TemporaryFileBytesWritten - before.TemporaryFileBytesWritten,
            after.SorterRuns - before.SorterRuns);
}

internal static class BenchmarkDiagnostics
{
    private static int s_enabled;
    private static long s_sorterSpillBytes;
    private static long s_temporaryFileBytesRead;
    private static long s_temporaryFileBytesWritten;
    private static long s_sorterRuns;

    internal static bool Enabled
    {
        get => Volatile.Read(ref s_enabled) != 0;
        set => Volatile.Write(ref s_enabled, value ? 1 : 0);
    }

    internal static void RecordSorterRun(long bytes)
    {
        if (!Enabled) return;
        Interlocked.Increment(ref s_sorterRuns);
        Interlocked.Add(ref s_sorterSpillBytes, Math.Max(0, bytes));
    }

    internal static void RecordTemporaryRead(long bytes)
    {
        if (Enabled) Interlocked.Add(ref s_temporaryFileBytesRead, Math.Max(0, bytes));
    }

    internal static void RecordTemporaryWrite(long bytes)
    {
        if (Enabled) Interlocked.Add(ref s_temporaryFileBytesWritten, Math.Max(0, bytes));
    }

    internal static BenchmarkDiagnosticsSnapshot Snapshot()
        => new(
            Interlocked.Read(ref s_sorterSpillBytes),
            Interlocked.Read(ref s_temporaryFileBytesRead),
            Interlocked.Read(ref s_temporaryFileBytesWritten),
            Interlocked.Read(ref s_sorterRuns));

    internal static void Reset()
    {
        Interlocked.Exchange(ref s_sorterSpillBytes, 0);
        Interlocked.Exchange(ref s_temporaryFileBytesRead, 0);
        Interlocked.Exchange(ref s_temporaryFileBytesWritten, 0);
        Interlocked.Exchange(ref s_sorterRuns, 0);
    }
}
