using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Utils.Memory;

public sealed class EphemeralRowFingerprintSet : HashSet<RowFingerprint>, IPoolable
{
    public void Reset() => Clear();
}

public static class EphemeralRowFingerprintSetPool
{
    private static readonly ObjectPool<EphemeralRowFingerprintSet> _pool = new(maxPoolSize: 256);

    public static EphemeralRowFingerprintSet Rent() => _pool.Rent();

    public static void Return(EphemeralRowFingerprintSet? set)
    {
        if (set != null)
            _pool.Return(set);
    }

    public static int PooledCount => _pool.PooledCount;

    public static void Clear() => _pool.Clear();
}
