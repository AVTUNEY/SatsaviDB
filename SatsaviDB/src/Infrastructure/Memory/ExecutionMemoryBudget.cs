namespace SatsaviDB.Infrastructure.Memory;

/// <summary>
/// Accounts estimated temporary execution memory owned by one connection.
/// The connection currently permits one top-level operation, so query usage is
/// reset at that operation boundary while connection usage is released by each
/// operator owner.
/// </summary>
internal sealed class ExecutionMemoryBudget
{
    private static long s_globalBytes;
    private readonly SatsaviResourceLimits _limits;
    private long _connectionBytes;
    private long _queryBytes;
    private long _connectionPeakBytes;
    private long _queryPeakBytes;

    internal ExecutionMemoryBudget(SatsaviResourceLimits limits) => _limits = limits;

    internal long ConnectionBytes => Interlocked.Read(ref _connectionBytes);
    internal long QueryBytes => Interlocked.Read(ref _queryBytes);
    internal long ConnectionPeakBytes => Interlocked.Read(ref _connectionPeakBytes);
    internal long QueryPeakBytes => Interlocked.Read(ref _queryPeakBytes);

    internal void BeginQuery()
    {
        if (Interlocked.Read(ref _connectionBytes) != 0)
            throw new InvalidOperationException("Temporary execution memory was not released by the previous operation.");
        Interlocked.Exchange(ref _queryBytes, 0);
        Interlocked.Exchange(ref _queryPeakBytes, 0);
    }

    internal void EndQuery()
    {
        // Operators are expected to release reservations during statement reset.
        // Reset the query counter defensively so an error cannot poison the next
        // operation; the connection counter still exposes ownership leaks.
        Interlocked.Exchange(ref _queryBytes, 0);
    }

    internal void Reserve(long bytes, string owner)
    {
        if (bytes <= 0)
            return;

        long connection = Interlocked.Add(ref _connectionBytes, bytes);
        long query = Interlocked.Add(ref _queryBytes, bytes);
        long global = Interlocked.Add(ref s_globalBytes, bytes);
        long globalLimit = GlobalConfig.Instance.MemoryLimit;
        long connectionLimit = _limits.ConnectionMemoryLimitBytes;
        long queryLimit = _limits.QueryMemoryLimitBytes;

        if ((connectionLimit > 0 && connection > connectionLimit) ||
            (queryLimit > 0 && query > queryLimit) ||
            (globalLimit > 0 && global > globalLimit))
        {
            Interlocked.Add(ref _connectionBytes, -bytes);
            Interlocked.Add(ref _queryBytes, -bytes);
            Interlocked.Add(ref s_globalBytes, -bytes);
            throw new SatsaviException(
                $"Temporary memory limit exceeded while allocating {owner}.", ResultCode.NoMem);
        }
        UpdatePeak(ref _connectionPeakBytes, connection);
        UpdatePeak(ref _queryPeakBytes, query);
    }

    internal void Release(long bytes)
    {
        if (bytes <= 0)
            return;
        long remaining = Interlocked.Add(ref _connectionBytes, -bytes);
        Interlocked.Add(ref _queryBytes, -bytes);
        Interlocked.Add(ref s_globalBytes, -bytes);
        if (remaining < 0)
            throw new InvalidOperationException("Temporary execution memory released more than reserved.");
    }

    private static void UpdatePeak(ref long target, long value)
    {
        long current = Interlocked.Read(ref target);
        while (value > current)
        {
            long observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
                return;
            current = observed;
        }
    }
}
