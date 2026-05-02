using System;
using System.Collections.Generic;
using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Vdbe;


public class EphemeralRowList : List<byte[]>, IPoolable
{
    public void Reset()
    {
        this.Clear();
    }
}


public static class EphemeralRowListPool
{
    private static readonly ObjectPool<EphemeralRowList> _pool = new(maxPoolSize: 256);




    public static List<byte[]> Rent()
    {
        return _pool.Rent();
    }




    public static void Return(List<byte[]> list)
    {
        if (list is EphemeralRowList poolable)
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

