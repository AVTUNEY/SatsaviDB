using System;
using System.Collections.Generic;

namespace SatsaviDB.Vdbe;

public class HashJoinTable
{
    private readonly Dictionary<ulong, List<RowData>> _buckets;
    private readonly int _bucketCount;
    private long _rowCount;
    private long _memoryUsage;

    private List<RowData>? _currentMatchList;
    private int _currentMatchIndex;
    
    private readonly HashSet<(ulong hashKey, int index)> _matchedRows;
    private bool _isOuterJoin;

    public long RowCount => _rowCount;
    public long MemoryUsage => _memoryUsage;
    public IReadOnlySet<(ulong hashKey, int index)> MatchedRows => _matchedRows;
    public bool IsOuterJoin
    {
        get => _isOuterJoin;
        set => _isOuterJoin = value;
    }

    public HashJoinTable(int estimatedRows = 10_000)
    {
        // Optimal load factor is typically 0.75, but we use 0.5 for better performance
        // This reduces collision chains and improves cache locality
        _bucketCount = RoundToPowerOfTwo(Math.Max(Math.Max(estimatedRows / 2, 512), 256));
        _buckets = new Dictionary<ulong, List<RowData>>(_bucketCount);
        _currentMatchList = null;
        _currentMatchIndex = 0;
        _matchedRows = new HashSet<(ulong, int)>();
        _isOuterJoin = false;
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

    public long ProbeFirst(ulong hashKey)
    {
        _currentMatchList = Lookup(hashKey);
        _currentMatchIndex = 0;
        
        if (_currentMatchList == null || _currentMatchList.Count == 0)
            return 0; // No matches
        
        if (_isOuterJoin)
        {
            _matchedRows.Add((hashKey, _currentMatchIndex));
        }
        
        return _currentMatchList[0].RowId;
    }
    public long ProbeNext()
    {
        if (_currentMatchList == null || _currentMatchIndex >= _currentMatchList.Count - 1)
            return 0; // No more matches
        
        _currentMatchIndex++;
        
        if (_isOuterJoin && _currentMatchList != null)
        {
            var hashKey = _currentMatchList[_currentMatchIndex].RowId; // Will be updated by caller
            _matchedRows.Add((0, _currentMatchIndex)); // Placeholder - actual hash key from ProbeFirst context
        }
        
        return _currentMatchList[_currentMatchIndex].RowId;
    }
    public void MarkMatched(ulong hashKey, int index)
    {
        _matchedRows.Add((hashKey, index));
    }
    public IEnumerable<RowData> GetUnmatchedRows()
    {
        foreach (var kvp in _buckets)
        {
            var hashKey = kvp.Key;
            var rows = kvp.Value;
            
            for (int i = 0; i < rows.Count; i++)
            {
                if (!_matchedRows.Contains((hashKey, i)))
                {
                    yield return rows[i];
                }
            }
        }
    }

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
        _matchedRows.Clear();
        _isOuterJoin = false;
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

        if (value is object?[] compositeValues)
        {
            ulong hash = 0;
            foreach (var v in compositeValues)
            {
                ulong componentHash = Hash(v); // Recursively hash each component
                hash = (hash ^ componentHash) * 0x00000100000001B3;
            }
            hash ^= hash >> 33;
            hash *= 0xFF51AFD7ED558CCD;
            return hash;
        }

        ulong result = 14695981039346656037; // FNV-1a offset basis

        if (value is long longVal)
        {
            result ^= (ulong)longVal;
            result *= 0x00000100000001B3;
            result ^= result >> 33;
        }
        else if (value is int intVal)
        {
            result ^= (uint)intVal;
            result *= 0x00000100000001B3;
            result ^= result >> 33;
        }
        else if (value is string str)
        {
            for (int i = 0; i < str.Length; i++)
            {
                result ^= (ulong)str[i];
                result *= 0x00000100000001B3;
            }
            result ^= result >> 33;
        }
        else if (value is double doubleVal)
        {
            var longBits = BitConverter.DoubleToInt64Bits(doubleVal);
            result ^= (ulong)longBits;
            result *= 0x00000100000001B3;
            result ^= result >> 33;
        }
        else
        {
            result ^= (ulong)value.GetHashCode();
            result *= 0x00000100000001B3;
            result ^= result >> 33;
        }

        return result;
    }

    public static ulong CombineHashes(params ulong[] hashes)
    {
        ulong combined = 14695981039346656037; // FNV-1a offset basis
        foreach (var h in hashes)
        {
            combined ^= h;
            combined *= 0x00000100000001B3;
        }
        combined ^= combined >> 33;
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
