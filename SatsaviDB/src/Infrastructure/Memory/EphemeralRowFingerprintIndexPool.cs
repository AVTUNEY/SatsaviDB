using SatsaviDB.Execution;

namespace SatsaviDB.Infrastructure.Memory;

internal sealed class EphemeralRowFingerprintIndex : Dictionary<RowFingerprint, int>, IPoolable
{
    // Dictionary capacity is prime-rounded; 100k entries currently require
    // roughly 156k slots, so retain that common workspace but not larger ones.
    internal const int MaximumRetainedCapacity = 200_000;

    public void Reset()
    {
        Clear();
        if (EnsureCapacity(0) > MaximumRetainedCapacity)
            TrimExcess();
    }
}

internal static class EphemeralRowFingerprintIndexPool
{
    // Compound queries can require two workspaces concurrently. Keeping the pool
    // deliberately small bounds retained memory for unusually large result sets.
    private static readonly ObjectPool<EphemeralRowFingerprintIndex> s_pool = new(maxPoolSize: 2);

    internal static EphemeralRowFingerprintIndex Rent() => s_pool.Rent();

    internal static void Return(EphemeralRowFingerprintIndex? index)
    {
        if (index != null)
            s_pool.Return(index);
    }
}

internal sealed class EphemeralRowFingerprintList : List<RowFingerprint>, IPoolable
{
    internal const int MaximumRetainedCapacity = 131_072;

    public void Reset()
    {
        Clear();
        if (Capacity > MaximumRetainedCapacity)
            Capacity = 0;
    }
}

internal static class EphemeralRowFingerprintListPool
{
    private static readonly ObjectPool<EphemeralRowFingerprintList> s_pool = new(maxPoolSize: 2);

    internal static EphemeralRowFingerprintList Rent() => s_pool.Rent();

    internal static void Return(EphemeralRowFingerprintList? list)
    {
        if (list != null)
            s_pool.Return(list);
    }
}
