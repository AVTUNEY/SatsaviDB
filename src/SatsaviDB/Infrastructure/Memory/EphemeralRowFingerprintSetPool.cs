using System.Collections.Generic;
using SatsaviDB.Execution;

namespace SatsaviDB.Infrastructure.Memory;

internal sealed class EphemeralRowFingerprintSet : HashSet<RowFingerprint>, IPoolable
{
    // HashSet capacity is prime-rounded; 100k entries currently require
    // roughly 156k slots, so retain that common workspace but not larger ones.
    private const int MaximumRetainedCapacity = 200_000;

    public void Reset()
    {
        Clear();
        if (EnsureCapacity(0) > MaximumRetainedCapacity)
            TrimExcess();
    }
}

internal static class EphemeralRowFingerprintSetPool
{
    private static readonly ObjectPool<EphemeralRowFingerprintSet> _pool = new(maxPoolSize: 2);

    public static EphemeralRowFingerprintSet Rent() => _pool.Rent();

    public static void Return(EphemeralRowFingerprintSet? set)
    {
        if (set != null)
            _pool.Return(set);
    }

    public static int PooledCount => _pool.PooledCount;

    public static void Clear() => _pool.Clear();
}
