using System;
using System.Collections.Generic;

namespace SatsaviDB.Infrastructure.Memory;

internal static class RowSetPool
{
    private static readonly Stack<SortedSet<long>> _pool = new(capacity: 16);
    private static readonly object _syncLock = new object();
    private const int MaxPoolSize = 16;

    public static SortedSet<long> Rent()
    {
        lock (_syncLock)
        {
            if (_pool.Count > 0)
                return _pool.Pop();
        }
        return new SortedSet<long>();
    }

    public static void Return(SortedSet<long> set)
    {
        if (set == null) return;

        set.Clear();

        lock (_syncLock)
        {
            if (_pool.Count < MaxPoolSize)
                _pool.Push(set);
        }
    }

    public static int PooledCount
    {
        get
        {
            lock (_syncLock)
                return _pool.Count;
        }
    }

    public static void Clear()
    {
        lock (_syncLock)
            _pool.Clear();
    }
}
