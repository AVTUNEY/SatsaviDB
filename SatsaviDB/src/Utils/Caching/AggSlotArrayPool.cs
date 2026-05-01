using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Utils.Caching;

public static class AggSlotArrayPool
{
    private static readonly Stack<AggSlot[]>[] _pools;
    private static readonly object[] _locks;
    private static readonly int[] _capacities = new[] { 4, 8, 16, 32, 64 };

    static AggSlotArrayPool()
    {
        _pools = new Stack<AggSlot[]>[_capacities.Length];
        _locks = new object[_capacities.Length];
        for (int i = 0; i < _capacities.Length; i++)
        {
            _pools[i] = new Stack<AggSlot[]>(16);
            _locks[i] = new object();
        }
    }
    
    public static AggSlot[] Rent(int minimumLength)
    {
        int bucketIndex = GetBucketIndex(minimumLength);
        int capacity = _capacities[bucketIndex];

        lock (_locks[bucketIndex])
        {
            if (_pools[bucketIndex].TryPop(out var array))
            {
                return array;
            }
        }

        return new AggSlot[capacity];
    }

    public static void Return(AggSlot[] array)
    {
        if (array == null || array.Length == 0) return;

        int bucketIndex = -1;
        for (int i = 0; i < _capacities.Length; i++)
        {
            if (array.Length == _capacities[i])
            {
                bucketIndex = i;
                break;
            }
        }

        if (bucketIndex < 0) return;

        Array.Clear(array, 0, array.Length);

        lock (_locks[bucketIndex])
        {
            if (_pools[bucketIndex].Count < 16)
            {
                _pools[bucketIndex].Push(array);
            }
        }
    }
    
    public static (int Total, int EstimatedBytes) GetStats()
    {
        int total = 0;
        int estimatedBytes = 0;

        for (int i = 0; i < _pools.Length; i++)
        {
            lock (_locks[i])
            {
                int count = _pools[i].Count;
                total += count;
                estimatedBytes += count * _capacities[i] * sizeof(int) * 2; // Key + Val reference
            }
        }

        return (total, estimatedBytes);
    }

    public static void Clear()
    {
        for (int i = 0; i < _pools.Length; i++)
        {
            lock (_locks[i])
            {
                _pools[i].Clear();
            }
        }
    }

    private static int GetBucketIndex(int minimumLength)
    {
        for (int i = 0; i < _capacities.Length; i++)
        {
            if (minimumLength <= _capacities[i])
            {
                return i;
            }
        }
        return _capacities.Length - 1; // Return largest bucket
    }
}
