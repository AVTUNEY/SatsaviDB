using System.Buffers;
using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Vdbe;

public class EphemeralRowList : List<byte[]>, IPoolable
{
    public void Reset()
    {
        for (int i = 0; i < Count; i++)
            ArrayPool<byte>.Shared.Return(this[i]);
        Clear();
    }

    public void ClearNoReturn() => this.Clear();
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

