using System;
using System.Collections.Generic;

namespace SatsaviDB.Infrastructure.Memory;


internal class EphemeralStringSet : HashSet<string>, IPoolable
{
    public void Reset()
    {
        this.Clear();
    }
}


internal static class EphemeralSetPool
{
    private static readonly ObjectPool<EphemeralStringSet> _pool = new(maxPoolSize: 512);




    public static EphemeralStringSet Rent()
    {
        return _pool.Rent();
    }




    public static void Return(EphemeralStringSet? set)
    {
        if (set != null)
        {
            _pool.Return(set);
        }
    }




    public static int PooledCount => _pool.PooledCount;




    public static void Clear()
    {
        _pool.Clear();
    }
}
