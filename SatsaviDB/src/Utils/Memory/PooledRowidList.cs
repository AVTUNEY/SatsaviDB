using System.Buffers;

namespace SatsaviDB.Utils.Memory;

internal sealed class PooledRowidList
{
    private const int InitialCapacity = 64;
    private const int MaxRetainedCapacity = 16 * 1024;
    private long[] _items = Array.Empty<long>();
    private int _count;
    private int _readIndex;

    internal int Count => _count;

    internal void Add(long rowid)
    {
        if (_count == _items.Length)
            Grow();
        _items[_count++] = rowid;
    }

    internal bool TryRead(out long rowid)
    {
        if (_readIndex >= _count)
        {
            rowid = 0;
            return false;
        }

        rowid = _items[_readIndex++];
        return true;
    }

    internal void ResetForPool()
    {
        _count = 0;
        _readIndex = 0;
        if (_items.Length > MaxRetainedCapacity)
            ReleaseBuffer();
    }

    internal void ReleaseBuffer()
    {
        if (_items.Length != 0)
            ArrayPool<long>.Shared.Return(_items);
        _items = Array.Empty<long>();
    }

    private void Grow()
    {
        int capacity = _items.Length == 0 ? InitialCapacity : checked(_items.Length * 2);
        long[] replacement = ArrayPool<long>.Shared.Rent(capacity);
        if (_count != 0)
            _items.AsSpan(0, _count).CopyTo(replacement);
        if (_items.Length != 0)
            ArrayPool<long>.Shared.Return(_items);
        _items = replacement;
    }
}

internal static class PooledRowidListPool
{
    private const int MaxPoolSize = 32;
    private static readonly Stack<PooledRowidList> Pool = new(MaxPoolSize);
    private static readonly object Sync = new();

    internal static PooledRowidList Rent()
    {
        lock (Sync)
            return Pool.Count == 0 ? new PooledRowidList() : Pool.Pop();
    }

    internal static void Return(PooledRowidList list)
    {
        list.ResetForPool();
        lock (Sync)
        {
            if (Pool.Count < MaxPoolSize)
            {
                Pool.Push(list);
                return;
            }
        }
        list.ReleaseBuffer();
    }
}
