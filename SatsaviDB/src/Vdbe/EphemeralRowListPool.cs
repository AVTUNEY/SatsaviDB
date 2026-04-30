using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Vdbe;

/// <summary>
/// Poolable List<byte[]> for ephemeral cursor row storage.
/// Ephemeral cursors are temporary in-memory tables created during query execution
/// (e.g., for DISTINCT, GROUP BY, set operations). Each creates a row list.
/// 
/// Expected impact: 20-30% Gen0 allocation reduction for cursor-heavy queries.
/// </summary>
public class EphemeralRowList : List<byte[]>, IPoolable
{
    public void Reset()
    {
        this.Clear();
    }
}

/// <summary>
/// Thread-safe pool for EphemeralRowList instances.
/// Used by VdbeExecutor for temporary cursor storage.
/// </summary>
public static class EphemeralRowListPool
{
    private static readonly ObjectPool<EphemeralRowList> _pool = new(maxPoolSize: 256);

    /// <summary>
    /// Rents a cleared row list from the pool.
    /// </summary>
    public static List<byte[]> Rent()
    {
        return _pool.Rent();
    }

    /// <summary>
    /// Returns a row list to the pool for reuse.
    /// </summary>
    public static void Return(List<byte[]> list)
    {
        if (list is EphemeralRowList poolable)
        {
            _pool.Return(poolable);
        }
    }

    /// <summary>
    /// Gets the number of pooled lists available.
    /// </summary>
    public static int PooledCount => _pool.PooledCount;

    /// <summary>
    /// Clears all pooled objects (useful for cleanup/shutdown).
    /// </summary>
    public static void Clear()
    {
        _pool.Clear();
    }
}
