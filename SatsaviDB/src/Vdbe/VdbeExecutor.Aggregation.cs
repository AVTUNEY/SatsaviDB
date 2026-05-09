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
    private const int AggIndexPromotionThreshold = 32;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureAggIndex()
    {
        if (_aggCount < AggIndexPromotionThreshold || _aggSlotIndex != null)
            return;

        var index = new Dictionary<int, int>(_aggCount);
        for (int i = 0; i < _aggCount; i++)
            index[_aggSlots[i].Key] = i;
        _aggSlotIndex = index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetAgg(int key, out SatsaviAggContext? agg)
    {
        if (_aggSlots == null)
        {
            agg = null;
            return false;
        }

        if (_aggSlotIndex != null && _aggSlotIndex.TryGetValue(key, out int slotIdx))
        {
            agg = _aggSlots[slotIdx].Val;
            return true;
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
            _aggSlots = AggSlotArrayPool.Rent(8);
            _aggCount = 0;
        }

        if (_aggSlotIndex != null)
        {
            if (_aggSlotIndex.TryGetValue(key, out int slotIdx))
            {
                _aggSlots[slotIdx].Val = val;
                return;
            }
        }
        else
        {
            for (int i = 0; i < _aggCount; i++)
                if (_aggSlots[i].Key == key)
                {
                    _aggSlots[i].Val = val;
                    return;
                }
        }

        if (_aggCount == _aggSlots.Length)
        {
            int newCapacity = (_aggSlots.Length * 3) / 2;
            AggSlot[] newArray = AggSlotArrayPool.Rent(newCapacity);
            _aggSlots.AsSpan(0, _aggCount).CopyTo(newArray);
            AggSlotArrayPool.Return(_aggSlots);
            _aggSlots = newArray;
        }

        _aggSlots[_aggCount] = new AggSlot { Key = key, Val = val };
        if (_aggSlotIndex != null)
            _aggSlotIndex[key] = _aggCount;
        _aggCount++;
        EnsureAggIndex();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveAgg(int key)
    {
        int idx = -1;
        if (_aggSlotIndex != null)
        {
            if (!_aggSlotIndex.TryGetValue(key, out idx))
                return;
        }
        else
        {
            for (int i = 0; i < _aggCount; i++)
            {
                if (_aggSlots[i].Key == key)
                {
                    idx = i;
                    break;
                }
            }
            if (idx < 0)
                return;
        }

        var agg = _aggSlots[idx].Val;
        int lastIdx = --_aggCount;
        if (idx != lastIdx)
        {
            _aggSlots[idx] = _aggSlots[lastIdx];
            if (_aggSlotIndex != null)
                _aggSlotIndex[_aggSlots[idx].Key] = idx;
        }

        _aggSlots[lastIdx] = default;
        if (_aggSlotIndex != null)
        {
            _aggSlotIndex.Remove(key);
            if (_aggCount == 0)
            {
                _aggSlotIndex.Clear();
                _aggSlotIndex = null;
            }
        }

        AggregateContextPool.Return(agg);
    }

    private void ClearAggState()
    {
        if (_aggSlots != null)
        {
            for (int i = 0; i < _aggCount; i++)
            {
                AggregateContextPool.Return(_aggSlots[i].Val);
                _aggSlots[i] = default;
            }
            AggSlotArrayPool.Return(_aggSlots);
            _aggSlots = null!;
        }
        _aggCount = 0;
        _aggSlotIndex?.Clear();
        _aggSlotIndex = null;
    }

    private void CleanupHashTables()
    {
        foreach (var hashTable in _hashTables.Values)
        {
            HashTablePool.Return(hashTable);
        }

        _hashTables.Clear();
    }

    private void ExecuteBuildHashTable(HashJoinSpec spec, Mem[] aMem)
    {
        if (!_hashTables.TryGetValue(spec.HashTableId, out _))
        {
            var hashTable = HashTablePool.Rent(spec.EstimatedRows);
            _hashTables[spec.HashTableId] = hashTable;
        }
    }

    private void AddRowToHashTable(int hashTableId, ulong hashKey, Mem[] aMem, int firstValReg, int valueCount)
    {
        if (!_hashTables.TryGetValue(hashTableId, out var hashTable))
            return;

        var valuesArr = HashJoinTable.RentValues(valueCount);
        var rowData = new RowData
        {
            Values = valuesArr,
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
                objVal = val.Z != null ? Utf8Cache.GetOrCreate(val.Z, 0, val.N) : null;
            else if ((val.Flags & MemFlags.Blob) != 0)
                objVal = val.Z != null ? val.Z[..val.N] : null;

            valuesArr[i] = objVal;
            if (objVal is string str)
                rowData.EstimatedMemoryUsage += str.Length;
            else if (objVal is byte[] bytes)
                rowData.EstimatedMemoryUsage += bytes.Length;
        }

        hashTable.Insert(hashKey, rowData);
    }
}
