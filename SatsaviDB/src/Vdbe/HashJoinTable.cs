using System;
using System.Buffers;
using System.Collections.Generic;

namespace SatsaviDB.Vdbe;

public class HashJoinTable
{
    private static readonly ArrayPool<object?> s_valuesPool = ArrayPool<object?>.Shared;

    private readonly Dictionary<ulong, List<RowData>> _buckets;
    private readonly int _bucketCount;
    private long _rowCount;
    private long _memoryUsage;

    private List<RowData>? _currentMatchList;
    private int _currentMatchIndex;
    private ulong _currentHashKey;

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
        _buckets = new Dictionary<ulong, List<RowData>>(estimatedRows / 2);
        _currentMatchList = null;
        _currentMatchIndex = 0;
        _matchedRows = new HashSet<(ulong, int)>();
        _isOuterJoin = false;
    }

    public void Insert(ulong hashKey, RowData row)
    {
        if (!_buckets.TryGetValue(hashKey, out var list))
        {
            list = new List<RowData>(4);
            _buckets[hashKey] = list;
        }

        list.Add(row);
        _rowCount++;
        _memoryUsage += row.EstimatedMemoryUsage;
    }

    public static object?[] RentValues(int count) => s_valuesPool.Rent(count);

    public List<RowData>? Lookup(ulong hashKey)
    {
        return _buckets.TryGetValue(hashKey, out var list) ? list : null;
    }

    public long ProbeFirst(ulong hashKey)
    {
        _currentHashKey = hashKey;
        _currentMatchList = Lookup(hashKey);
        _currentMatchIndex = 0;

        if (_currentMatchList == null || _currentMatchList.Count == 0)
            return 0;

        if (_isOuterJoin)
            _matchedRows.Add((hashKey, 0));

        return _currentMatchList[0].RowId;
    }

    public long ProbeNext()
    {
        if (_currentMatchList == null || _currentMatchIndex >= _currentMatchList.Count - 1)
            return 0;

        _currentMatchIndex++;

        if (_isOuterJoin)
            _matchedRows.Add((_currentHashKey, _currentMatchIndex));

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
        foreach (var kvp in _buckets)
            foreach (var row in kvp.Value)
                if (row.Values is { Length: > 0 })
                    s_valuesPool.Return(row.Values, clearArray: true);
        _buckets.Clear();
        _rowCount = 0;
        _memoryUsage = 0;
        _currentMatchList = null;
        _currentMatchIndex = 0;
        _currentHashKey = 0;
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
    
    public static ulong HashMem(Mem m)
    {
        if ((m.Flags & MemFlags.Null) != 0)
            return 0;

        ulong result = 14695981039346656037;

        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            result ^= (ulong)m.I;
            result *= 0x00000100000001B3;
            result ^= result >> 33;
        }
        else if ((m.Flags & MemFlags.Real) != 0)
        {
            result ^= (ulong)BitConverter.DoubleToInt64Bits(m.R);
            result *= 0x00000100000001B3;
            result ^= result >> 33;
        }
        else if ((m.Flags & (MemFlags.Str | MemFlags.Blob)) != 0 && m.Z != null)
        {
            for (int i = 0; i < m.N; i++)
            {
                result ^= m.Z[i];
                result *= 0x00000100000001B3;
            }
            result ^= result >> 33;
        }

        return result;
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
                ulong componentHash = Hash(v);
                hash = (hash ^ componentHash) * 0x00000100000001B3;
            }
            hash ^= hash >> 33;
            hash *= 0xFF51AFD7ED558CCD;
            return hash;
        }

        ulong result = 14695981039346656037;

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

    public static ulong CombineHashes(ulong a, ulong b)
    {
        ulong combined = 14695981039346656037;
        combined ^= a;
        combined *= 0x00000100000001B3;
        combined ^= b;
        combined *= 0x00000100000001B3;
        combined ^= combined >> 33;
        return combined;
    }

    public static ulong CombineHashes(params ulong[] hashes)
    {
        ulong combined = 14695981039346656037;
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
        EstimatedMemoryUsage = 50;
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
