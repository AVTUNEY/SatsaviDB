using System;
using System.Collections.Concurrent;

namespace SatsaviDB.Utils.Memory;


public interface IPoolable
{



    void Reset();
}


public class ObjectPool<T> where T : class, IPoolable, new()
{
    private readonly ConcurrentBag<T> _pool = new();
    private readonly int _maxPoolSize;
    private int _poolCount;

    public ObjectPool(int maxPoolSize = 256)
    {
        _maxPoolSize = maxPoolSize;
        _poolCount = 0;
    }




    public T Rent()
    {
        if (_pool.TryTake(out var item))
        {
            return item;
        }
        return new T();
    }




    public void Return(T item)
    {
        if (item == null) return;

        item.Reset();

        if (_poolCount < _maxPoolSize)
        {
            _pool.Add(item);
            _poolCount++;
        }
    }




    public int PooledCount => _pool.Count;




    public void Clear()
    {
        while (_pool.TryTake(out _))
        {
            _poolCount--;
        }
    }
}


public struct PooledObjectRental<T> : IDisposable where T : class, IPoolable, new()
{
    private readonly ObjectPool<T> _pool;
    private T _item;
    private bool _disposed;

    public T Item => _item;

    public PooledObjectRental(ObjectPool<T> pool)
    {
        _pool = pool;
        _item = pool.Rent();
        _disposed = false;
    }

    public void Dispose()
    {
        if (!_disposed && _item != null)
        {
            _pool.Return(_item);
            _item = null;
            _disposed = true;
        }
    }
}

