using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Functions;
using SatsaviDB.Storage;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Utils.Common;
using SatsaviDB.Utils.Memory;
using SatsaviDB.Utils.Statistics;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetAgg(int key, out SatsaviAggContext? agg)
    {
        if (_aggSlots == null)
        {
            agg = null;
            return false;
        }

        for (int i = 0; i < _aggCount; i++)
            if (_aggSlots[i].Key == key)
            {
                agg = _aggSlots[i].Val;
                return true;
            }

        agg = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetAgg(int key, SatsaviAggContext val)
    {

        if (_aggSlots == null)
        {
            // Optimization: Use initial capacity of 8 instead of 4 to reduce array copies
            _aggSlots = AggSlotArrayPool.Rent(8);
            _aggCount = 0;
        }

        for (int i = 0; i < _aggCount; i++)
            if (_aggSlots[i].Key == key)
            {
                _aggSlots[i].Val = val;
                return;
            }

        if (_aggCount == _aggSlots.Length)
        {
            // Optimization: Use growth factor of 1.5x instead of 2x for better memory use
            int newCapacity = (_aggSlots.Length * 3) / 2;
            AggSlot[] newArray = AggSlotArrayPool.Rent(newCapacity);
            Array.Copy(_aggSlots, newArray, _aggCount);
            AggSlotArrayPool.Return(_aggSlots);
            _aggSlots = newArray;
        }

        _aggSlots[_aggCount++] = new AggSlot { Key = key, Val = val };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveAgg(int key)
    {
        for (int i = 0; i < _aggCount; i++)
        {
            if (_aggSlots[i].Key == key)
            {
                var agg = _aggSlots[i].Val;
                _aggSlots[i] = _aggSlots[--_aggCount];
                _aggSlots[_aggCount] = default;
                AggregateContextPool.Return(agg);
                return;
            }
        }
    }

    private void CleanupHashTables()
    {
        foreach (var hashTable in _hashTables.Values)
        {
            _hashTablePool.Return(hashTable);
        }

        _hashTables.Clear();
    }

    private void ExecuteBuildHashTable(HashJoinSpec spec, Mem[] aMem)
    {
        if (!_hashTables.TryGetValue(spec.HashTableId, out _))
        {
            var hashTable = _hashTablePool.Rent(spec.EstimatedRows);
            _hashTables[spec.HashTableId] = hashTable;
        }
    }

    private void AddRowToHashTable(int hashTableId, ulong hashKey, Mem[] aMem, int firstValReg, int valueCount)
    {
        if (!_hashTables.TryGetValue(hashTableId, out var hashTable))
            return;

        var rowData = new RowData
        {
            Values = new object?[valueCount],
            EstimatedMemoryUsage = 50
        };

        for (int i = 0; i < valueCount; i++)
        {
            var val = aMem[firstValReg + i];
            object? objVal = null;

            if ((val.Flags & MemFlags.Int) != 0)
                objVal = val.I;
            else if ((val.Flags & MemFlags.Real) != 0)
                objVal = val.R;
            else if ((val.Flags & MemFlags.Str) != 0)
                objVal = val.Z != null ? _utf8Cache.GetOrCreate(val.Z, 0, val.N) : null;
            else if ((val.Flags & MemFlags.Blob) != 0)
                objVal = val.Z != null ? val.Z[..val.N] : null;

            rowData.Values[i] = objVal;
            if (objVal is string str)
                rowData.EstimatedMemoryUsage += str.Length;
            else if (objVal is byte[] bytes)
                rowData.EstimatedMemoryUsage += bytes.Length;
        }

        hashTable.Insert(hashKey, rowData);
    }
}
