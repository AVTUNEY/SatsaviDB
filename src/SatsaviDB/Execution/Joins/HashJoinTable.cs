using System;
using System.Buffers;
using System.Collections.Generic;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal class HashJoinTable
{
    private static readonly ArrayPool<object?> s_valuesPool = ArrayPool<object?>.Shared;
    private static readonly ArrayPool<RowData> s_rowPool = ArrayPool<RowData>.Shared;
    private static readonly ArrayPool<int> s_indexPool = ArrayPool<int>.Shared;

    private readonly Dictionary<ulong, BucketState> _buckets;
    private RowData[] _rows;
    private int[] _next;
    private int _rowCapacity;
    private long _rowCount;
    private long _memoryUsage;
    private ExecutionMemoryBudget? _memoryBudget;
    private long _reservedBytes;

    private BucketState? _currentMatchBucket;
    private int _currentMatchNode;
    private int _currentMatchOrdinal;
    private ulong _currentHashKey;

    private HashSet<(ulong hashKey, int index)>? _matchedRows;
    private bool _isOuterJoin;

    public long RowCount => _rowCount;
    public long MemoryUsage => _memoryUsage;
    private static readonly IReadOnlySet<(ulong hashKey, int index)> s_emptyMatchedRows =
        new HashSet<(ulong, int)>(0);

    public IReadOnlySet<(ulong hashKey, int index)> MatchedRows => _matchedRows ?? s_emptyMatchedRows;
    public bool IsOuterJoin
    {
        get => _isOuterJoin;
        set
        {
            _isOuterJoin = value;
            if (value)
                _matchedRows ??= new HashSet<(ulong, int)>();
        }
    }

    public HashJoinTable(int estimatedRows = 10_000)
    {
        _rowCapacity = Math.Max(estimatedRows, 16);
        _buckets = new Dictionary<ulong, BucketState>(_rowCapacity);
        _rows = s_rowPool.Rent(_rowCapacity);
        _next = s_indexPool.Rent(_rowCapacity);
        _currentMatchBucket = null;
        _currentMatchNode = -1;
        _currentMatchOrdinal = -1;
        _isOuterJoin = false;
    }

    public void Insert(ulong hashKey, RowData row)
    {
        long rowBytes = Math.Max(row.EstimatedMemoryUsage, 1);
        _memoryBudget?.Reserve(rowBytes, "hash table row");
        _reservedBytes += rowBytes;
        try
        {
            EnsureRowCapacity();
            int node = (int)_rowCount;
            _rows[node] = row;
            _next[node] = -1;

            if (_buckets.TryGetValue(hashKey, out var bucket))
            {
                _next[bucket.Tail] = node;
                _buckets[hashKey] = new BucketState(bucket.Head, node, bucket.Count + 1);
            }
            else
            {
                _buckets[hashKey] = new BucketState(node);
            }

            _rowCount++;
            _memoryUsage += row.EstimatedMemoryUsage;
        }
        catch
        {
            _memoryBudget?.Release(rowBytes);
            _reservedBytes -= rowBytes;
            throw;
        }
    }

    public static object?[] RentValues(int count) => s_valuesPool.Rent(count);
    internal static void ReturnValues(object?[] values) =>
        s_valuesPool.Return(values, clearArray: true);

    public IReadOnlyList<RowData>? Lookup(ulong hashKey)
    {
        return _buckets.TryGetValue(hashKey, out var bucket) ? new BucketView(this, bucket) : null;
    }

    public bool TryProbeFirst(ulong hashKey, out long rowid)
    {
        _currentHashKey = hashKey;
        if (!_buckets.TryGetValue(hashKey, out var bucket) || bucket.Count == 0)
        {
            _currentMatchBucket = null;
            _currentMatchNode = -1;
            _currentMatchOrdinal = -1;
            rowid = 0;
            return false;
        }

        _currentMatchBucket = bucket;
        _currentMatchNode = bucket.Head;
        _currentMatchOrdinal = 0;

        if (_isOuterJoin)
            _matchedRows!.Add((hashKey, 0));

        rowid = _rows[_currentMatchNode].RowId;
        return true;
    }

    public bool TryProbeNext(out long rowid)
    {
        rowid = 0;
        if (_currentMatchBucket == null || _currentMatchNode < 0)
            return false;

        int nextNode = _next[_currentMatchNode];
        if (nextNode < 0)
            return false;

        _currentMatchNode = nextNode;
        _currentMatchOrdinal++;

        if (_isOuterJoin)
            _matchedRows!.Add((_currentHashKey, _currentMatchOrdinal));

        rowid = _rows[_currentMatchNode].RowId;
        return true;
    }

    public void MarkMatched(ulong hashKey, int index)
    {
        (_matchedRows ??= new HashSet<(ulong, int)>()).Add((hashKey, index));
    }

    public IEnumerable<RowData> GetUnmatchedRows()
    {
        foreach (var kvp in _buckets)
        {
            var hashKey = kvp.Key;
            var bucket = kvp.Value;
            int node = bucket.Head;

            for (int i = 0; i < bucket.Count && node >= 0; i++)
            {
                if (_matchedRows == null || !_matchedRows.Contains((hashKey, i)))
                    yield return _rows[node];
                node = _next[node];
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
        int usedRows = (int)_rowCount;
        for (int i = 0; i < usedRows; i++)
        {
            var row = _rows[i];
            if (row.Values is { Length: > 0 })
                s_valuesPool.Return(row.Values, clearArray: true);
        }

        _buckets.Clear();
        _rowCount = 0;
        _memoryUsage = 0;
        _memoryBudget?.Release(_reservedBytes);
        _reservedBytes = 0;
        _memoryBudget = null;
        _currentMatchBucket = null;
        _currentMatchNode = -1;
        _currentMatchOrdinal = -1;
        _currentHashKey = 0;
        _matchedRows?.Clear();
        _isOuterJoin = false;
        Array.Clear(_rows, 0, usedRows);
        Array.Fill(_next, -1, 0, usedRows);
    }

    internal void AttachMemoryBudget(ExecutionMemoryBudget? budget)
    {
        if (_rowCount != 0 || _reservedBytes != 0)
            throw new InvalidOperationException("Cannot replace a hash table memory budget while rows are retained.");
        _memoryBudget = budget;
    }

    private void EnsureRowCapacity()
    {
        if (_rowCount < _rowCapacity)
            return;

        int newCapacity = _rowCapacity * 2;
        var newRows = s_rowPool.Rent(newCapacity);
        var newNext = s_indexPool.Rent(newCapacity);
        Array.Copy(_rows, 0, newRows, 0, _rowCapacity);
        Array.Copy(_next, 0, newNext, 0, _rowCapacity);
        Array.Fill(newNext, -1, _rowCapacity, newCapacity - _rowCapacity);
        s_rowPool.Return(_rows, clearArray: true);
        s_indexPool.Return(_next, clearArray: true);
        _rows = newRows;
        _next = newNext;
        _rowCapacity = newCapacity;
    }
    
    public static ulong HashMem(in Mem m)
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
        else if ((m.Flags & MemFlags.Real) != 0 && IsIntegralInt64(m.R))
        {
            result ^= (ulong)(long)m.R;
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

    private static bool IsIntegralInt64(double value)
        => value >= -9223372036854775808.0 && value < 9223372036854775808.0 && Math.Floor(value) == value;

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

    private readonly struct BucketState
    {
        public readonly int Head;
        public readonly int Tail;
        public readonly int Count;

        public BucketState(int head)
        {
            Head = head;
            Tail = head;
            Count = 1;
        }

        public BucketState(int head, int tail, int count)
        {
            Head = head;
            Tail = tail;
            Count = count;
        }
    }

    private sealed class BucketView : IReadOnlyList<RowData>
    {
        private readonly HashJoinTable _table;
        private readonly BucketState _bucket;

        public BucketView(HashJoinTable table, BucketState bucket)
        {
            _table = table;
            _bucket = bucket;
        }

        public int Count => _bucket.Count;

        public RowData this[int index]
        {
            get
            {
                if ((uint)index >= (uint)_bucket.Count)
                    throw new ArgumentOutOfRangeException(nameof(index));

                int node = _bucket.Head;
                for (int i = 0; i < index; i++)
                    node = _table._next[node];
                return _table._rows[node];
            }
        }

        public IEnumerator<RowData> GetEnumerator()
        {
            int node = _bucket.Head;
            for (int i = 0; i < _bucket.Count && node >= 0; i++)
            {
                yield return _table._rows[node];
                node = _table._next[node];
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}

internal struct RowData
{
    public int Cursor { get; set; }
    public long RowId { get; set; }
    public object?[]? Values { get; set; }
    public int EstimatedMemoryUsage { get; set; }

    public RowData()
    {
        Cursor = 0;
        RowId = 0;
        Values = null;
        EstimatedMemoryUsage = 50;
    }
}

internal class HashJoinTablePool
{
    private readonly Stack<HashJoinTable> _available;
    private readonly int _maxPoolSize;
    private readonly object _gate = new();
    private int _created;

    public HashJoinTablePool(int maxPoolSize = 100)
    {
        _maxPoolSize = maxPoolSize;
        _available = new Stack<HashJoinTable>(maxPoolSize);
    }

    public HashJoinTable Rent(int estimatedRows = 10_000)
    {
        lock (_gate)
        {
            if (_available.TryPop(out var table))
                return table;

            _created++;
        }

        return new HashJoinTable(estimatedRows);
    }

    public void Return(HashJoinTable table)
    {
        table.Clear();

        lock (_gate)
        {
            if (_available.Count < _maxPoolSize)
                _available.Push(table);
        }
    }

    public int PoolSize { get { lock (_gate) return _available.Count; } }
    public int TotalCreated { get { lock (_gate) return _created; } }
}
