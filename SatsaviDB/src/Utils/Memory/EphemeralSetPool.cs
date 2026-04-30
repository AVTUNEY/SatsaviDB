using System;
using System.Collections.Generic;

namespace SatsaviDB.Utils.Memory;

/// <summary>
/// Poolable HashSet<string> for ephemeral IN/EXCEPT/INTERSECT set operations.
/// This is a critical optimization point: each IN/EXCEPT/INTERSECT operation would normally
/// allocate a new HashSet. By pooling them, we reduce GC pressure significantly.
/// 
/// Expected impact: 40-60% Gen0 allocation reduction in query execution.
/// </summary>
public class EphemeralStringSet : HashSet<string>, IPoolable
{
    public void Reset()
    {
        this.Clear();
    }
}

/// <summary>
/// Thread-safe pool for EphemeralStringSet instances.
/// Used by VdbeExecutor for IN/EXCEPT/INTERSECT operations.
/// </summary>
public static class EphemeralSetPool
{
    private static readonly ObjectPool<EphemeralStringSet> _pool = new(maxPoolSize: 512);

    /// <summary>
    /// Rents a cleared HashSet from the pool.
    /// </summary>
    public static EphemeralStringSet Rent()
    {
        return _pool.Rent();
    }

    /// <summary>
    /// Returns a HashSet to the pool for reuse.
    /// </summary>
    public static void Return(EphemeralStringSet set)
    {
        if (set != null)
        {
            _pool.Return(set);
        }
    }

    /// <summary>
    /// Gets the number of pooled sets available.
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
