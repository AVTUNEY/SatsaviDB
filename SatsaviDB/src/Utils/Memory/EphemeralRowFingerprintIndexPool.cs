using SatsaviDB.Vdbe;

namespace SatsaviDB.Utils.Memory;

internal sealed class EphemeralRowFingerprintIndex : Dictionary<RowFingerprint, int>, IPoolable
{
    internal const int MaximumRetainedCapacity = 32_768;

    public void Reset()
    {
        Clear();
        if (EnsureCapacity(0) > MaximumRetainedCapacity)
            TrimExcess();
    }
}

internal static class EphemeralRowFingerprintIndexPool
{
    private static readonly ObjectPool<EphemeralRowFingerprintIndex> s_pool = new(maxPoolSize: 256);

    internal static EphemeralRowFingerprintIndex Rent() => s_pool.Rent();

    internal static void Return(EphemeralRowFingerprintIndex? index)
    {
        if (index != null)
            s_pool.Return(index);
    }
}

internal sealed class EphemeralRowFingerprintList : List<RowFingerprint>, IPoolable
{
    internal const int MaximumRetainedCapacity = 32_768;

    public void Reset()
    {
        Clear();
        if (Capacity > MaximumRetainedCapacity)
            Capacity = 0;
    }
}

internal static class EphemeralRowFingerprintListPool
{
    private static readonly ObjectPool<EphemeralRowFingerprintList> s_pool = new(maxPoolSize: 256);

    internal static EphemeralRowFingerprintList Rent() => s_pool.Rent();

    internal static void Return(EphemeralRowFingerprintList? list)
    {
        if (list != null)
            s_pool.Return(list);
    }
}
