using System;
using System.Collections.Generic;
using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Compiler;

internal class WindowSpecDictionary : Dictionary<string, WindowSpec>, IPoolable
{
    public void Reset()
    {
        this.Clear();
    }
}

internal static class WindowDictionaryPool
{
    private static readonly ObjectPool<WindowSpecDictionary> _pool = new(maxPoolSize: 128);

    public static Dictionary<string, WindowSpec> Rent()
    {
        return _pool.Rent();
    }

    public static void Return(Dictionary<string, WindowSpec> dict)
    {
        if (dict is WindowSpecDictionary poolable)
        {
            _pool.Return(poolable);
        }
    }

    public static int PooledCount => _pool.PooledCount;

    public static void Clear()
    {
        _pool.Clear();
    }
}

