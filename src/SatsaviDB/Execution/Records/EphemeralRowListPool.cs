using System.Buffers;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal class EphemeralRowList : List<byte[]>, IPoolable
{
    private List<bool>? _pooledRows;

    public void AddPooled(byte[] row) => AddTracked(row, pooled: true);

    public void AddUnpooled(byte[] row) => AddTracked(row, pooled: false);

    public void AddTracked(byte[] row, bool pooled)
    {
        Add(row);
        if (_pooledRows != null)
        {
            _pooledRows.Add(pooled);
        }
        else if (!pooled)
        {
            _pooledRows = new List<bool>(Capacity);
            for (int i = 0; i < Count - 1; i++)
                _pooledRows.Add(true);
            _pooledRows.Add(false);
        }
    }

    public bool IsPooled(int index)
        => _pooledRows == null || index >= _pooledRows.Count || _pooledRows[index];

    public void ReturnAndRemoveAt(int index)
    {
        if (IsPooled(index))
            ArrayPool<byte>.Shared.Return(this[index]);
        RemoveAt(index);
        if (_pooledRows != null && index < _pooledRows.Count)
            _pooledRows.RemoveAt(index);
    }

    public void RemoveAtNoReturn(int index)
    {
        RemoveAt(index);
        if (_pooledRows != null && index < _pooledRows.Count)
            _pooledRows.RemoveAt(index);
    }

    public void ReturnAt(int index)
    {
        if (IsPooled(index))
            ArrayPool<byte>.Shared.Return(this[index]);
    }

    public void ReplaceTracked(int index, byte[] row, bool pooled)
    {
        ReturnAt(index);
        this[index] = row;
        if (_pooledRows != null)
        {
            if (index < _pooledRows.Count)
                _pooledRows[index] = pooled;
        }
        else if (!pooled)
        {
            _pooledRows = new List<bool>(Capacity);
            for (int i = 0; i < Count; i++)
                _pooledRows.Add(i != index);
        }
    }

    public void MoveTracked(int sourceIndex, int destinationIndex)
    {
        if (sourceIndex == destinationIndex)
            return;

        this[destinationIndex] = this[sourceIndex];
        if (_pooledRows != null)
            _pooledRows[destinationIndex] = _pooledRows[sourceIndex];
    }

    public void RemoveRangeNoReturn(int index, int count)
    {
        if (count == 0)
            return;

        RemoveRange(index, count);
        _pooledRows?.RemoveRange(index, count);
    }

    public void Reset()
    {
        for (int i = 0; i < Count; i++)
        {
            if (IsPooled(i))
                ArrayPool<byte>.Shared.Return(this[i]);
        }
        Clear();
        _pooledRows?.Clear();
    }

    public void ClearNoReturn()
    {
        Clear();
        _pooledRows?.Clear();
    }
}

internal static class EphemeralRowListPool
{
    private static readonly ObjectPool<EphemeralRowList> _pool = new(maxPoolSize: 256);
    
    public static List<byte[]> Rent()
    {
        return _pool.Rent();
    }
    
    public static void Return(List<byte[]> list)
    {
        if (list is EphemeralRowList poolable)
        {
            _pool.Return(poolable);
        }
    }
    
    public static int PooledCount => _pool.PooledCount;
    
    public static void Clear()
    {
        _pool.Clear();
    }
}
