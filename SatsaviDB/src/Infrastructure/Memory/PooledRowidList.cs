using System.Buffers;

namespace SatsaviDB.Infrastructure.Memory;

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

    internal void Clear()
    {
        _count = 0;
        _readIndex = 0;
    }

    internal void ResetForPool()
    {
        Clear();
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

/// <summary>
/// Statement-scoped row-id set used by RowSet opcodes.  The hash table stores
/// one-based indexes into the contiguous row-id buffer, so every <see langword="long"/>
/// value (including zero) remains representable without a separate occupancy array.
/// </summary>
internal sealed class PooledRowidSet
{
    private const int InitialCapacity = 128;
    private const int MaxRetainedCapacity = 32 * 1024;
    private long[] _entries = Array.Empty<long>();
    private int[] _slots = Array.Empty<int>();
    private int _slotCapacity;
    private int _count;
    private int _readIndex;
    private bool _sorted;

    internal int Count => _count;

    internal bool TryAdd(long rowid)
    {
        EnsureCapacityForOneMore();
        int slot = FindSlot(rowid, _slots, _slotCapacity, _entries);
        if (_slots[slot] != 0)
            return false;

        _entries[_count] = rowid;
        _slots[slot] = ++_count;
        _sorted = false;
        return true;
    }

    internal bool Contains(long rowid)
    {
        if (_count == 0)
            return false;
        int slot = FindSlot(rowid, _slots, _slotCapacity, _entries);
        return _slots[slot] != 0;
    }

    internal bool TryReadSmallest(out long rowid)
    {
        if (!_sorted)
        {
            Array.Sort(_entries, 0, _count);
            _sorted = true;
            _readIndex = 0;
        }

        if (_readIndex >= _count)
        {
            rowid = 0;
            return false;
        }

        rowid = _entries[_readIndex++];
        return true;
    }

    internal void ResetForPool()
    {
        if (_slotCapacity != 0)
            Array.Clear(_slots, 0, _slotCapacity);
        _count = 0;
        _readIndex = 0;
        _sorted = false;

        if (_entries.Length > MaxRetainedCapacity || _slotCapacity > MaxRetainedCapacity * 2)
            ReleaseBuffers();
    }

    internal void ReleaseBuffers()
    {
        if (_entries.Length != 0)
            ArrayPool<long>.Shared.Return(_entries);
        if (_slots.Length != 0)
            ArrayPool<int>.Shared.Return(_slots, clearArray: true);
        _entries = Array.Empty<long>();
        _slots = Array.Empty<int>();
        _slotCapacity = 0;
    }

    private void EnsureCapacityForOneMore()
    {
        if (_slotCapacity == 0)
        {
            _entries = ArrayPool<long>.Shared.Rent(InitialCapacity / 2);
            _slots = ArrayPool<int>.Shared.Rent(InitialCapacity);
            _slotCapacity = InitialCapacity;
            Array.Clear(_slots, 0, _slotCapacity);
            return;
        }

        if (_count == _entries.Length)
        {
            long[] replacement = ArrayPool<long>.Shared.Rent(checked(_entries.Length * 2));
            _entries.AsSpan(0, _count).CopyTo(replacement);
            ArrayPool<long>.Shared.Return(_entries);
            _entries = replacement;
        }

        if ((_count + 1) * 2 < _slotCapacity)
            return;

        int newCapacity = checked(_slotCapacity * 2);
        int[] replacementSlots = ArrayPool<int>.Shared.Rent(newCapacity);
        Array.Clear(replacementSlots, 0, newCapacity);
        for (int i = 0; i < _count; i++)
        {
            int slot = FindSlot(_entries[i], replacementSlots, newCapacity, _entries);
            replacementSlots[slot] = i + 1;
        }
        ArrayPool<int>.Shared.Return(_slots, clearArray: true);
        _slots = replacementSlots;
        _slotCapacity = newCapacity;
    }

    private static int FindSlot(long rowid, int[] slots, int capacity, long[] entries)
    {
        ulong hash = unchecked((ulong)rowid);
        hash ^= hash >> 33;
        hash *= 0xff51afd7ed558ccdUL;
        hash ^= hash >> 33;
        int slot = (int)(hash & (uint)(capacity - 1));
        while (true)
        {
            int entry = slots[slot];
            if (entry == 0 || entries[entry - 1] == rowid)
                return slot;
            slot = (slot + 1) & (capacity - 1);
        }
    }
}

internal static class PooledRowidSetPool
{
    private const int MaxPoolSize = 32;
    private static readonly Stack<PooledRowidSet> Pool = new(MaxPoolSize);
    private static readonly object Sync = new();

    internal static PooledRowidSet Rent()
    {
        lock (Sync)
            return Pool.Count == 0 ? new PooledRowidSet() : Pool.Pop();
    }

    internal static void Return(PooledRowidSet set)
    {
        set.ResetForPool();
        lock (Sync)
        {
            if (Pool.Count < MaxPoolSize)
            {
                Pool.Push(set);
                return;
            }
        }
        set.ReleaseBuffers();
    }
}
