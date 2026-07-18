using System;
using System.Collections.Concurrent;

namespace SatsaviDB.Infrastructure.Memory;


internal interface IPoolable
{



    void Reset();
}


internal class ObjectPool<T> where T : class, IPoolable, new()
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
            Interlocked.Decrement(ref _poolCount);
            return item;
        }
        return new T();
    }




    public void Return(T item)
    {
        if (item == null) return;

        item.Reset();

        while (true)
        {
            int count = Volatile.Read(ref _poolCount);
            if (count >= _maxPoolSize)
                return;
            if (Interlocked.CompareExchange(ref _poolCount, count + 1, count) != count)
                continue;

            _pool.Add(item);
            return;
        }
    }




    public int PooledCount => Volatile.Read(ref _poolCount);




    public void Clear()
    {
        while (_pool.TryTake(out _))
        {
            Interlocked.Decrement(ref _poolCount);
        }
    }
}


internal struct PooledObjectRental<T> : IDisposable where T : class, IPoolable, new()
{
    private readonly ObjectPool<T> _pool;
    private T? _item;
    private bool _disposed;

    public T Item => _item ?? throw new ObjectDisposedException(nameof(PooledObjectRental<T>));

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
