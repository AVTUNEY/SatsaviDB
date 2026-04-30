using System;
using System.Collections.Concurrent;

namespace SatsaviDB.Utils.Memory;

/// <summary>
/// Interface for objects that can be pooled and reused.
/// </summary>
public interface IPoolable
{
    /// <summary>
    /// Resets the object to its initial state for reuse.
    /// </summary>
    void Reset();
}

/// <summary>
/// Generic object pool for reusing frequently allocated objects.
/// Reduces GC pressure by reusing instances instead of creating new ones.
/// Thread-safe implementation using ConcurrentBag.
/// </summary>
/// <typeparam name="T">Type of object to pool (must be class with parameterless ctor)</typeparam>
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

    /// <summary>
    /// Rents an object from the pool. Creates new if pool is empty.
    /// </summary>
    public T Rent()
    {
        if (_pool.TryTake(out var item))
        {
            return item;
        }
        return new T();
    }

    /// <summary>
    /// Returns an object to the pool after resetting it.
    /// </summary>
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

    /// <summary>
    /// Gets current count of pooled objects.
    /// </summary>
    public int PooledCount => _pool.Count;

    /// <summary>
    /// Clears all pooled objects.
    /// </summary>
    public void Clear()
    {
        while (_pool.TryTake(out _))
        {
            _poolCount--;
        }
    }
}

/// <summary>
/// Disposable rental pattern for automatic return to pool.
/// Usage: using (var rental = new PooledObjectRental<T>(pool)) { var item = rental.Item; }
/// </summary>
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
