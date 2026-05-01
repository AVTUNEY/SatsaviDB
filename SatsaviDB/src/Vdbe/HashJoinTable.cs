using System;
using System.Collections.Generic;

namespace SatsaviDB.Vdbe;

public class HashJoinTable
{
    private readonly Dictionary<ulong, List<RowData>> _buckets;
    private readonly int _bucketCount;
    private long _rowCount;
    private long _memoryUsage;

    // Iteration state per hash table
    private List<RowData>? _currentMatchList;
    private int _currentMatchIndex;

    public long RowCount => _rowCount;
    public long MemoryUsage => _memoryUsage;

    public HashJoinTable(int estimatedRows = 10_000)
    {
        _bucketCount = RoundToPowerOfTwo(Math.Max(estimatedRows / 4, 256));
        _buckets = new Dictionary<ulong, List<RowData>>(_bucketCount);
        _currentMatchList = null;
        _currentMatchIndex = 0;
    }

    public void Insert(ulong hashKey, RowData row)
    {
        var bucket = hashKey % (ulong)_bucketCount;

        if (!_buckets.TryGetValue(hashKey, out var list))
        {
            list = new List<RowData>();
            _buckets[hashKey] = list;
        }

        list.Add(row);
        _rowCount++;
        _memoryUsage += row.EstimatedMemoryUsage;
    }

    public List<RowData>? Lookup(ulong hashKey)
    {
        return _buckets.TryGetValue(hashKey, out var list) ? list : null;
    }

    /// <summary>
    /// Get the first matching rowid for a hash key, and initialize iteration state
    /// </summary>
    public long ProbeFirst(ulong hashKey)
    {
        _currentMatchList = Lookup(hashKey);
        _currentMatchIndex = 0;
        
        if (_currentMatchList == null || _currentMatchList.Count == 0)
            return 0; // No matches
        
        return _currentMatchList[0].RowId;
    }

    /// <summary>
    /// Get the next matching rowid, advancing iteration state
    /// </summary>
    public long ProbeNext()
    {
        if (_currentMatchList == null || _currentMatchIndex >= _currentMatchList.Count - 1)
            return 0; // No more matches
        
        _currentMatchIndex++;
        return _currentMatchList[_currentMatchIndex].RowId;
    }

    /// <summary>
    /// Phase 13E: Check if a value or composite key contains any NULL values
    /// SQL standard: NULL values in join keys don't match anything
    /// </summary>
    public static bool ContainsNull(object? value)
    {
        if (value == null)
            return true;

        // Check composite keys (arrays of objects)
        if (value is object?[] compositeValues)
        {
            foreach (var component in compositeValues)
            {
                if (component == null)
                    return true;
            }
        }

        return false;
    }

    public void Clear()
    {
        _buckets.Clear();
        _rowCount = 0;
        _memoryUsage = 0;
        _currentMatchList = null;
        _currentMatchIndex = 0;
    }

    private static int RoundToPowerOfTwo(int value)
    {
        int power = 1;
        while (power < value)
            power *= 2;
        return power;
    }
    
    public static ulong Hash(object? value)
    {
        if (value == null)
            return 0;

        ulong hash = 5381;

        // Phase 13D: Handle composite keys (array of objects)
        if (value is object?[] compositeValues)
        {
            foreach (var v in compositeValues)
            {
                ulong componentHash = Hash(v); // Recursively hash each component
                hash = ((hash << 5) + hash) ^ componentHash;
            }
            return hash;
        }

        if (value is long longVal)
        {
            hash = ((hash << 5) + hash) ^ (ulong)(longVal >> 32) & 0xFFFFFFFF;
            hash = ((hash << 5) + hash) ^ (ulong)longVal & 0xFFFFFFFF;
        }
        else if (value is int intVal)
        {
            hash = ((hash << 5) + hash) ^ (uint)intVal;
        }
        else if (value is string str)
        {
            foreach (var c in str)
            {
                hash = ((hash << 5) + hash) ^ c;
            }
        }
        else if (value is double doubleVal)
        {
            var bytes = BitConverter.GetBytes(doubleVal);
            foreach (var b in bytes)
            {
                hash = ((hash << 5) + hash) ^ b;
            }
        }
        else
        {
            hash = ((hash << 5) + hash) ^ (ulong)value.GetHashCode();
        }

        return hash;
    }

    public static ulong CombineHashes(params ulong[] hashes)
    {
        ulong combined = 0;
        foreach (var h in hashes)
        {
            combined = ((combined << 5) + combined) ^ h;
        }
        return combined;
    }
}

public struct RowData
{
    public int Cursor { get; set; }
    public long RowId { get; set; }
    public object?[] Values { get; set; }
    public int EstimatedMemoryUsage { get; set; }

    public RowData()
    {
        Cursor = 0;
        RowId = 0;
        Values = Array.Empty<object>();
        EstimatedMemoryUsage = 50; // Base overhead
    }
}

public class HashJoinTablePool
{
    private readonly Stack<HashJoinTable> _available;
    private readonly int _maxPoolSize;
    private int _created;

    public HashJoinTablePool(int maxPoolSize = 100)
    {
        _maxPoolSize = maxPoolSize;
        _available = new Stack<HashJoinTable>(maxPoolSize);
    }

    public HashJoinTable Rent(int estimatedRows = 10_000)
    {
        if (_available.TryPop(out var table))
        {
            return table;
        }

        _created++;
        return new HashJoinTable(estimatedRows);
    }

    public void Return(HashJoinTable table)
    {
        table.Clear();

        if (_available.Count < _maxPoolSize)
        {
            _available.Push(table);
        }
    }

    public int PoolSize => _available.Count;
    public int TotalCreated => _created;
}
