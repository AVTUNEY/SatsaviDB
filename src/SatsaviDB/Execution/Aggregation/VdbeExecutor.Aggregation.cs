using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Functions;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Common;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Infrastructure.Statistics;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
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
        foreach (var hashTable in _frame.HashTables.Values)
        {
            HashTablePool.Return(hashTable);
        }

        _frame.HashTables.Clear();
    }

    private void ExecuteTableAgg(TableAggSpec spec, int cursor, int resultBase)
    {
        if (TryExecuteFilteredInt64Count(spec, cursor, resultBase))
            return;
        if (TryExecuteFusedInt64TableAgg(spec, cursor, resultBase))
            return;

        var cur = _v.Cursor(cursor);
        int nFunc = spec.Functions.Length;
        var contexts = ArrayPool<SatsaviAggContext>.Shared.Rent(nFunc);
        int argSlotCount = spec.ColumnIndexes.Length;
        var argBuf = ArrayPool<Mem>.Shared.Rent(Math.Max(1, argSlotCount));

        try
        {
            for (int i = 0; i < nFunc; i++)
                contexts[i] = AggregateContextPool.Rent();

            if (cur?.PBtCursor != null)
            {
                var rc = cur.PBtCursor.First(out int pRes);
                while (rc == ResultCode.OK && pRes == 0 && !cur.PBtCursor.Eof())
                {
                    cur.NullRow = false;
                    InvalidateCursorRowCache(cur);

                    for (int i = 0; i < argSlotCount; i++)
                    {
                        argBuf[i].Release();
                        if (!TryReadColumnFast(cur, spec.ColumnIndexes[i], ref argBuf[i], _v.CacheCtr))
                            argBuf[i].SetNull();
                    }

                    for (int i = 0; i < nFunc; i++)
                    {
                        var fn = spec.Functions[i];
                        TryStepAggFast(fn.FastKind, fn.ArgCount, argBuf, fn.ArgSlot < 0 ? 0 : fn.ArgSlot, contexts[i]);
                    }

                    rc = cur.PBtCursor.Next(0);
                }
            }
            else if (cur?.IsEphemeral == true && cur.EphRows != null)
            {
                int rowLimit = Math.Min(cur.EphScanEnd, cur.EphRowCount);
                for (int rowIdx = 0; rowIdx < rowLimit; rowIdx++)
                {
                    cur.LoadEphemeralRow(rowIdx);
                    var rowBytes = cur.ARow!;
                    cur.EphReadIdx = rowIdx;
                    cur.NullRow = false;
                    cur.ARow = rowBytes;
                    ParseRowHeader(cur, rowBytes);
                    cur.CacheStatus = uint.MaxValue;

                    for (int i = 0; i < argSlotCount; i++)
                    {
                        argBuf[i].Release();
                        int col = spec.ColumnIndexes[i];
                        if (cur.AType != null && cur.AOffset != null && col >= 0 && col < cur.NField)
                            VdbeMem.SerialGet(rowBytes.AsSpan((int)cur.AOffset[col]), cur.AType[col], ref argBuf[i]);
                        else
                            argBuf[i].SetNull();
                    }

                    for (int i = 0; i < nFunc; i++)
                    {
                        var fn = spec.Functions[i];
                        TryStepAggFast(fn.FastKind, fn.ArgCount, argBuf, fn.ArgSlot < 0 ? 0 : fn.ArgSlot, contexts[i]);
                    }
                }

                cur.NullRow = true;
            }

            for (int i = 0; i < nFunc; i++)
            {
                var fn = spec.Functions[i];
                TryFinalAggFast(fn.FastKind, contexts[i], ref _v.AMem[resultBase + fn.ResultColumnIndex]);
            }
        }
        finally
        {
            for (int i = 0; i < argSlotCount; i++)
                argBuf[i].Release();
            ArrayPool<Mem>.Shared.Return(argBuf, clearArray: true);
            for (int i = 0; i < nFunc; i++)
                AggregateContextPool.Return(contexts[i]);
            ArrayPool<SatsaviAggContext>.Shared.Return(contexts, clearArray: true);
        }
    }

    private bool TryExecuteFilteredInt64Count(TableAggSpec spec, int cursor, int resultBase)
    {
        if (spec.FilterOp == TableAggFilterOp.None ||
            spec.FilterColumnIndex < 0 ||
            spec.Functions is not [{ FastKind: SatsaviAggFastKind.Count, ArgCount: 0 }])
            return false;

        var cur = _v.Cursor(cursor);
        if (cur?.PBtCursor == null)
            return false;

        long count = 0;
        ResultCode rc = cur.PBtCursor.First(out int result);
        while (rc == ResultCode.OK && result == 0 && !cur.PBtCursor.Eof())
        {
            bool read;
            bool isNull;
            long value;
            if (cur.PBtCursor.TryGetLocalPayload(out var payload))
            {
                read = TryReadTwoInt64ColumnsLocalNoCache(
                    payload,
                    spec.FilterColumnIndex,
                    spec.FilterColumnIndex,
                    out isNull,
                    out value,
                    out _,
                    out _);
            }
            else
            {
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                read = TryReadInt64ColumnFast(
                    cur, spec.FilterColumnIndex, _v.CacheCtr, out isNull, out value);
            }

            if (!read)
                return false;
            if (!isNull && MatchesFilter(value, spec.FilterInt64, spec.FilterOp))
                count++;

            rc = cur.PBtCursor.Next(0);
        }

        _v.AMem[resultBase].SetInt64(count);
        return true;
    }

    private static bool MatchesFilter(long value, long filter, TableAggFilterOp op)
        => op switch
        {
            TableAggFilterOp.Equal => value == filter,
            TableAggFilterOp.Less => value < filter,
            TableAggFilterOp.LessOrEqual => value <= filter,
            TableAggFilterOp.Greater => value > filter,
            TableAggFilterOp.GreaterOrEqual => value >= filter,
            _ => false,
        };

    private bool TryExecuteFusedInt64TableAgg(TableAggSpec spec, int cursor, int resultBase)
    {
        if (!CanUseFusedInt64TableAgg(spec, out int columnIndex))
            return false;

        var cur = _v.Cursor(cursor);
        if (cur?.PBtCursor == null)
            return false;

        long rowCount = 0;
        long nonNullCount = 0;
        long sumLong = 0;
        double sumDouble = 0.0;
        bool sumOverflowed = false;
        bool hasValue = false;
        long min = 0;
        long max = 0;

        var rc = cur.PBtCursor.First(out int pRes);
        while (rc == ResultCode.OK && pRes == 0 && !cur.PBtCursor.Eof())
        {
            cur.NullRow = false;
            rowCount++;

            bool read;
            bool isNull;
            long value;
            if (cur.PBtCursor.TryGetLocalPayload(out var payload))
            {
                read = TryReadTwoInt64ColumnsLocalNoCache(
                    payload,
                    columnIndex,
                    columnIndex,
                    out isNull,
                    out value,
                    out _,
                    out _);
            }
            else
            {
                InvalidateCursorRowCache(cur);
                read = TryReadInt64ColumnFast(cur, columnIndex, _v.CacheCtr, out isNull, out value);
            }

            if (!read)
                return false;

            if (!isNull)
            {
                nonNullCount++;
                if (!sumOverflowed)
                {
                    try
                    {
                        sumLong = checked(sumLong + value);
                    }
                    catch (OverflowException)
                    {
                        sumOverflowed = true;
                    }
                }

                sumDouble += value;

                if (!hasValue)
                {
                    hasValue = true;
                    min = value;
                    max = value;
                }
                else
                {
                    if (value < min)
                        min = value;
                    if (value > max)
                        max = value;
                }
            }

            rc = cur.PBtCursor.Next(0);
        }

        for (int i = 0; i < spec.Functions.Length; i++)
        {
            var fn = spec.Functions[i];
            ref var dest = ref _v.AMem[resultBase + fn.ResultColumnIndex];
            switch (fn.FastKind)
            {
                case SatsaviAggFastKind.Count:
                    dest.SetInt64(fn.ArgCount == 0 ? rowCount : nonNullCount);
                    break;
                case SatsaviAggFastKind.Sum:
                    if (!hasValue)
                        dest.SetNull();
                    else if (sumOverflowed)
                        throw SumIntegerOverflow();
                    else
                        dest.SetInt64(sumLong);
                    break;
                case SatsaviAggFastKind.Total:
                    dest.SetDouble(hasValue ? sumDouble : 0.0);
                    break;
                case SatsaviAggFastKind.Avg:
                    if (nonNullCount == 0)
                        dest.SetNull();
                    else
                        dest.SetDouble(sumDouble / nonNullCount);
                    break;
                case SatsaviAggFastKind.Min:
                    if (!hasValue)
                        dest.SetNull();
                    else
                        dest.SetInt64(min);
                    break;
                case SatsaviAggFastKind.Max:
                    if (!hasValue)
                        dest.SetNull();
                    else
                        dest.SetInt64(max);
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private static bool CanUseFusedInt64TableAgg(TableAggSpec spec, out int columnIndex)
    {
        columnIndex = -1;
        if (spec.ColumnIndexes.Length != 1)
            return false;

        columnIndex = spec.ColumnIndexes[0];
        foreach (var fn in spec.Functions)
        {
            switch (fn.FastKind)
            {
                case SatsaviAggFastKind.Count:
                    if (fn.ArgCount == 0)
                        continue;
                    if (fn.ArgCount == 1 && fn.ColumnIndex == columnIndex)
                        continue;
                    return false;
                case SatsaviAggFastKind.Sum:
                case SatsaviAggFastKind.Total:
                case SatsaviAggFastKind.Avg:
                case SatsaviAggFastKind.Min:
                case SatsaviAggFastKind.Max:
                    if (fn.ArgCount == 1 && fn.ColumnIndex == columnIndex)
                        continue;
                    return false;
                default:
                    return false;
            }
        }

        return true;
    }

    private void ExecuteRowidJoinSum(VdbeCursor outer, VdbeCursor inner, int resultReg, int[] spec)
    {
        int joinColumn = spec[0];
        int sumColumn = spec[1];
        int lowerReg = spec[2];
        bool lowerStrict = spec[3] != 0;
        int upperReg = spec[4];
        int upperMode = spec[5];
        bool useSmallInnerRowidSet = spec.Length > 6 && spec[6] != 0;

        var outerBt = outer.PBtCursor!;
        var innerBt = inner.PBtCursor!;
        ref var dest = ref _v.AMem[resultReg];
        var key = new Mem();
        var value = new Mem();
        byte[]? smallInnerRowids = null;
        long smallInnerRowidBase = 0;
        int smallInnerRowidLength = 0;
        bool smallInnerRowidsDense = false;
        bool hasSmallInnerRowidSet = false;
        long sumInt = 0;
        double sumDouble = 0;
        bool hasReal = false;
        bool hasValue = false;
        bool overflow = false;

        try
        {
            if (useSmallInnerRowidSet)
            {
                hasSmallInnerRowidSet = TryBuildSmallRowidSet(
                    inner,
                    innerBt,
                    out smallInnerRowids,
                    out smallInnerRowidBase,
                    out smallInnerRowidLength,
                    out smallInnerRowidsDense);
            }

            ResultCode rc;
            bool found;
            if (lowerReg > 0)
            {
                long lower = IntVal(_v.AMem[lowerReg]);
                rc = outerBt.TableSeekLowerBound(lower, lowerStrict, out found);
            }
            else
            {
                rc = outerBt.First(out int pRes);
                found = rc == ResultCode.OK && pRes == 0 && !outerBt.Eof();
            }

            long upper = upperReg > 0 ? IntVal(_v.AMem[upperReg]) : 0;
            while (rc == ResultCode.OK && found && !outerBt.Eof())
            {
                bool hasLocalPayload = outerBt.TryGetLocalPayloadAndIntegerKey(out long rowid, out var localPayload);
                if (!hasLocalPayload)
                    rowid = outerBt.IntegerKey();
                if (upperMode == 1)
                {
                    if (rowid >= upper)
                        break;
                }
                else if (upperMode == 2)
                {
                    if (rowid > upper)
                        break;
                }

                outer.NullRow = false;

                bool keyNull = false;
                long innerRowid = 0;
                bool valueNull = false;
                long intValue = 0;
                bool hasIntPair = hasLocalPayload &&
                                  TryReadTwoInt64ColumnsLocalNoCache(localPayload, joinColumn, sumColumn,
                                      out keyNull, out innerRowid, out valueNull, out intValue);
                if (!hasIntPair)
                {
                    InvalidateCursorRowCache(outer);
                    hasIntPair = TryReadTwoInt64ColumnsFast(outer, joinColumn, sumColumn, _v.CacheCtr,
                        out keyNull, out innerRowid, out valueNull, out intValue);
                }

                if (hasIntPair)
                {
                    if (!keyNull)
                    {
                        bool exists;
                        if (hasSmallInnerRowidSet)
                        {
                            exists = SmallRowidSetContains(
                                smallInnerRowids,
                                smallInnerRowidBase,
                                smallInnerRowidLength,
                                smallInnerRowidsDense,
                                innerRowid);
                        }
                        else
                        {
                            exists = RowidExistsWithCache(inner, innerBt, innerRowid);
                        }

                        if (exists && !valueNull)
                        {
                            StepRowidJoinSumInt64(intValue, hasReal, ref sumInt, ref sumDouble, ref hasValue, ref overflow);
                        }
                    }
                }
                else
                {
                    InvalidateCursorRowCache(outer);
                    key.Release();
                    value.Release();
                    if (TryReadTwoColumnsFast(outer, joinColumn, ref key, sumColumn, ref value, _v.CacheCtr) &&
                        (key.Flags & MemFlags.Null) == 0)
                    {
                        long fallbackInnerRowid = IntVal(key);
                        bool exists;
                        if (hasSmallInnerRowidSet)
                        {
                            exists = SmallRowidSetContains(
                                smallInnerRowids,
                                smallInnerRowidBase,
                                smallInnerRowidLength,
                                smallInnerRowidsDense,
                                fallbackInnerRowid);
                        }
                        else
                        {
                            exists = RowidExistsWithCache(inner, innerBt, fallbackInnerRowid);
                        }

                        if (exists)
                        {
                            StepRowidJoinSumValue(in value, ref sumInt, ref sumDouble, ref hasReal, ref hasValue, ref overflow);
                        }
                    }
                }

                AdvanceAggregateCursor(outerBt, out rc, out found);
            }

            if (!hasValue)
                dest.SetNull();
            else if (overflow)
                throw SumIntegerOverflow();
            else if (!hasReal)
                dest.SetInt64(sumInt);
            else
                dest.SetDouble(sumDouble);
            outer.NullRow = true;
        }
        finally
        {
            key.Release();
            value.Release();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RowidExistsWithCache(VdbeCursor cursor, BtCursor btCursor, long rowid)
    {
        if (TryGetRowidExistsCache(cursor, rowid, out bool exists))
            return exists;

        var seekRc = btCursor.TableMoveto(rowid, 0, out int pRes);
        exists = seekRc == ResultCode.OK && pRes == 0;
        StoreRowidExistsCache(cursor, rowid, exists);
        return exists;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool RowidExistsWithCache(VdbeCursor cursor, BtCursor btCursor, long rowid, out bool positioned)
    {
        if (TryGetRowidExistsCache(cursor, rowid, out bool exists))
        {
            positioned = false;
            return exists;
        }

        var seekRc = btCursor.TableMoveto(rowid, 0, out int pRes);
        exists = seekRc == ResultCode.OK && pRes == 0;
        positioned = exists;
        StoreRowidExistsCache(cursor, rowid, exists);
        return exists;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool PositionRowid(VdbeCursor cursor, BtCursor btCursor, long rowid)
    {
        var seekRc = btCursor.TableMoveto(rowid, 0, out int pRes);
        bool exists = seekRc == ResultCode.OK && pRes == 0;
        cursor.NullRow = !exists;
        if (exists)
            InvalidateCursorRowCache(cursor);
        return exists;
    }

    private static bool TryBuildSmallRowidSet(
        VdbeCursor vdbeCursor,
        BtCursor cursor,
        out byte[]? rowidSet,
        out long rowidBase,
        out int rowidSpan,
        out bool dense)
    {
        const int MaxRows = 1024;
        const int MaxSpan = 4096;

        if (vdbeCursor.SmallRowidSetValid)
        {
            rowidSet = vdbeCursor.SmallRowidSet;
            rowidBase = vdbeCursor.SmallRowidSetBase;
            rowidSpan = vdbeCursor.SmallRowidSetLength;
            dense = vdbeCursor.SmallRowidSetDense;
            return true;
        }

        var rc = cursor.First(out int pRes);
        if (rc != ResultCode.OK)
        {
            rowidSet = null;
            rowidBase = 0;
            rowidSpan = 0;
            dense = false;
            return false;
        }
        if (pRes != 0 || cursor.Eof())
        {
            vdbeCursor.SmallRowidSet = null;
            vdbeCursor.SmallRowidSetBase = 0;
            vdbeCursor.SmallRowidSetLength = 0;
            vdbeCursor.SmallRowidSetValid = true;
            vdbeCursor.SmallRowidSetDense = false;
            rowidSet = null;
            rowidBase = 0;
            rowidSpan = 0;
            dense = false;
            return true;
        }

        long min = long.MaxValue;
        long max = long.MinValue;
        int count = 0;
        Span<long> rowids = stackalloc long[MaxRows];
        while (rc == ResultCode.OK && !cursor.Eof())
        {
            long rowid = cursor.IntegerKey();
            if (rowid < min) min = rowid;
            if (rowid > max) max = rowid;
            if (count >= MaxRows)
            {
                rowidSet = null;
                rowidBase = 0;
                rowidSpan = 0;
                dense = false;
                return false;
            }
            rowids[count++] = rowid;

            rc = cursor.Next(0);
        }

        if (rc != ResultCode.OK || min == long.MaxValue || max < min)
        {
            rowidSet = null;
            rowidBase = 0;
            rowidSpan = 0;
            dense = false;
            return false;
        }
        ulong span64 = (ulong)(max - min) + 1UL;
        if (span64 > MaxSpan)
        {
            rowidSet = null;
            rowidBase = 0;
            rowidSpan = 0;
            dense = false;
            return false;
        }

        rowidBase = min;
        rowidSpan = (int)span64;
        dense = rowidSpan == count;
        if (dense)
        {
            rowidSet = null;
            vdbeCursor.SmallRowidSetBase = rowidBase;
            vdbeCursor.SmallRowidSetLength = rowidSpan;
            vdbeCursor.SmallRowidSetDense = true;
            vdbeCursor.SmallRowidSetValid = true;
            return true;
        }

        rowidSet = vdbeCursor.SmallRowidSet;
        if (rowidSet == null || rowidSet.Length < rowidSpan)
        {
            rowidSet = new byte[rowidSpan];
            vdbeCursor.SmallRowidSet = rowidSet;
        }
        Array.Clear(rowidSet, 0, rowidSpan);

        for (int i = 0; i < count; i++)
            rowidSet[(int)(rowids[i] - rowidBase)] = 1;

        vdbeCursor.SmallRowidSetBase = rowidBase;
        vdbeCursor.SmallRowidSetLength = rowidSpan;
        vdbeCursor.SmallRowidSetDense = false;
        vdbeCursor.SmallRowidSetValid = true;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SmallRowidSetContains(byte[]? rowidSet, long rowidBase, int rowidSpan, bool dense, long rowid)
    {
        long offset = rowid - rowidBase;
        if (dense)
            return (ulong)offset < (uint)rowidSpan;

        if (rowidSet == null)
            return false;

        return (ulong)offset < (uint)rowidSpan && rowidSet[(int)offset] != 0;
    }

    private static readonly ObjectPool<RowidJoinGroupDictionary> s_rowidJoinGroupDictionaryPool = new(maxPoolSize: 128);
    private static readonly ObjectPool<RowidJoinLabelCache> s_rowidJoinLabelCachePool = new(maxPoolSize: 128);
    private static readonly ObjectPool<RowidJoinGroupState> s_rowidJoinGroupStatePool = new(maxPoolSize: 512);

    private sealed class RowidJoinGroupDictionary : Dictionary<string, RowidJoinGroupState>, IPoolable
    {
        public RowidJoinGroupDictionary() : base(StringComparer.Ordinal) { }
        public void Reset() => Clear();
    }

    private sealed class RowidJoinLabelCache : Dictionary<long, string?>, IPoolable
    {
        public void Reset() => Clear();
    }

    private sealed class RowidJoinGroupState : IPoolable
    {
        public string? Label;
        public long Count;
        public long SumInt;
        public double SumDouble;
        public bool HasReal;
        public bool HasValue;
        public bool Overflow;

        public void Reset()
        {
            Label = null;
            Count = 0;
            SumInt = 0;
            SumDouble = 0;
            HasReal = false;
            HasValue = false;
            Overflow = false;
        }
    }

    private sealed class RowidJoinGroupResultState
    {
        public readonly List<RowidJoinGroupState> Entries = new();
        public int ReadIndex = -1;
    }

    private readonly Dictionary<int, RowidJoinGroupResultState> _rowidJoinGroupResultStates = new();

    private RowidJoinGroupResultState OpenRowidJoinGroupResultState(int stateId)
    {
        if (!_rowidJoinGroupResultStates.TryGetValue(stateId, out var state))
        {
            state = new RowidJoinGroupResultState();
            _rowidJoinGroupResultStates[stateId] = state;
            return state;
        }

        ClearRowidJoinGroupResultState(state);
        return state;
    }

    private bool RewindRowidJoinGroupResult(int stateId)
    {
        if (!_rowidJoinGroupResultStates.TryGetValue(stateId, out var state) || state.Entries.Count == 0)
            return false;

        state.ReadIndex = 0;
        return true;
    }

    private bool NextRowidJoinGroupResult(int stateId)
    {
        if (!_rowidJoinGroupResultStates.TryGetValue(stateId, out var state))
            return false;

        state.ReadIndex++;
        return state.ReadIndex >= 0 && state.ReadIndex < state.Entries.Count;
    }

    private void LoadRowidJoinGroupResult(int stateId, int resultBase)
    {
        if (!_rowidJoinGroupResultStates.TryGetValue(stateId, out var state))
            return;
        if (state.ReadIndex < 0 || state.ReadIndex >= state.Entries.Count)
            return;

        var group = state.Entries[state.ReadIndex];
        SetRowidJoinGroupLabel(ref _v.AMem[resultBase], group.Label);
        _v.AMem[resultBase + 1].SetInt64(group.Count);
        if (!group.HasValue)
            _v.AMem[resultBase + 2].SetNull();
        else if (group.Overflow)
            throw SumIntegerOverflow();
        else if (!group.HasReal)
            _v.AMem[resultBase + 2].SetInt64(group.SumInt);
        else
            _v.AMem[resultBase + 2].SetDouble(group.SumDouble);
    }

    private void CleanupRowidJoinGroupResultStates()
    {
        foreach (var state in _rowidJoinGroupResultStates.Values)
            ClearRowidJoinGroupResultState(state);
        _rowidJoinGroupResultStates.Clear();
    }

    private static void ClearRowidJoinGroupResultState(RowidJoinGroupResultState state)
    {
        foreach (var group in state.Entries)
            s_rowidJoinGroupStatePool.Return(group);
        state.Entries.Clear();
        state.ReadIndex = -1;
    }

    private static int CompareRowidJoinGroups(RowidJoinGroupState left, RowidJoinGroupState right)
    {
        if (left.Label == null)
            return right.Label == null ? 0 : -1;
        if (right.Label == null)
            return 1;
        return string.CompareOrdinal(left.Label, right.Label);
    }

    private void ExecuteRowidJoinGroupLabelCountSum(VdbeCursor outer, VdbeCursor inner, int output, int[] spec)
    {
        bool outputToState = spec[0] < 0;
        int labelColumn = spec[1];
        int joinColumn = spec[2];
        int sumColumn = spec[3];
        int lowerReg = spec[4];
        bool lowerStrict = spec[5] != 0;
        int upperReg = spec[6];
        int upperMode = spec[7];
        bool useSmallInnerRowidSet = spec.Length > 8 && spec[8] != 0;

        SorterState? sorter = null;
        RowidJoinGroupResultState? resultState = null;
        if (outputToState)
        {
            resultState = OpenRowidJoinGroupResultState(output);
        }
        else
        {
            int sorterCursor = spec[0];
            sorter = _v.Cursor(sorterCursor)?.PSorter;
            if (sorter == null)
                return;
            sorter.ProjectFirstKeyAsData = true;
        }

        var outerBt = outer.PBtCursor!;
        var innerBt = inner.PBtCursor!;
        var groups = s_rowidJoinGroupDictionaryPool.Rent();
        RowidJoinGroupState? nullGroup = null;
        var labelCache = s_rowidJoinLabelCachePool.Rent();
        string?[]? denseLabelCache = null;
        byte[]? denseLabelSeen = null;
        var key = new Mem();
        var value = new Mem();
        var labelMem = new Mem();
        byte[]? smallInnerRowids = null;
        long smallInnerRowidBase = 0;
        int smallInnerRowidLength = 0;
        bool smallInnerRowidsDense = false;
        bool hasSmallInnerRowidSet = false;

        try
        {
            if (useSmallInnerRowidSet)
            {
                hasSmallInnerRowidSet = TryBuildSmallRowidSet(
                    inner,
                    innerBt,
                    out smallInnerRowids,
                    out smallInnerRowidBase,
                    out smallInnerRowidLength,
                    out smallInnerRowidsDense);
                if (hasSmallInnerRowidSet && smallInnerRowidLength > 0)
                {
                    denseLabelCache = ArrayPool<string?>.Shared.Rent(smallInnerRowidLength);
                    denseLabelSeen = ArrayPool<byte>.Shared.Rent(smallInnerRowidLength);
                    Array.Clear(denseLabelSeen, 0, smallInnerRowidLength);
                }
            }

            ResultCode rc;
            bool found;
            if (lowerReg > 0)
            {
                long lower = IntVal(_v.AMem[lowerReg]);
                rc = outerBt.TableSeekLowerBound(lower, lowerStrict, out found);
            }
            else
            {
                rc = outerBt.First(out int pRes);
                found = rc == ResultCode.OK && pRes == 0 && !outerBt.Eof();
            }

            long upper = upperReg > 0 ? IntVal(_v.AMem[upperReg]) : 0;
            while (rc == ResultCode.OK && found && !outerBt.Eof())
            {
                bool hasLocalPayload = outerBt.TryGetLocalPayloadAndIntegerKey(out long rowid, out var localPayload);
                if (!hasLocalPayload)
                    rowid = outerBt.IntegerKey();
                if (upperMode == 1)
                {
                    if (rowid >= upper)
                        break;
                }
                else if (upperMode == 2)
                {
                    if (rowid > upper)
                        break;
                }

                outer.NullRow = false;

                bool keyNull = false;
                long innerRowid = 0;
                bool valueNull = false;
                long intValue = 0;
                bool hasIntPair = hasLocalPayload &&
                                  TryReadTwoInt64ColumnsLocalNoCache(localPayload, joinColumn, sumColumn,
                                      out keyNull, out innerRowid, out valueNull, out intValue);
                if (!hasIntPair)
                {
                    InvalidateCursorRowCache(outer);
                    hasIntPair = TryReadTwoInt64ColumnsFast(outer, joinColumn, sumColumn, _v.CacheCtr,
                        out keyNull, out innerRowid, out valueNull, out intValue);
                }

                if (!hasIntPair)
                {
                    InvalidateCursorRowCache(outer);
                    key.Release();
                    value.Release();
                    if (!TryReadTwoColumnsFast(outer, joinColumn, ref key, sumColumn, ref value, _v.CacheCtr) ||
                        (key.Flags & MemFlags.Null) != 0)
                    {
                        AdvanceAggregateCursor(outerBt, out rc, out found);
                        continue;
                    }

                    innerRowid = IntVal(key);
                    valueNull = (value.Flags & MemFlags.Null) != 0;
                    intValue = 0;
                }
                else if (keyNull)
                {
                    AdvanceAggregateCursor(outerBt, out rc, out found);
                    continue;
                }

                bool innerPositioned = false;
                bool exists;
                if (hasSmallInnerRowidSet)
                {
                    exists = SmallRowidSetContains(
                        smallInnerRowids,
                        smallInnerRowidBase,
                        smallInnerRowidLength,
                        smallInnerRowidsDense,
                        innerRowid);
                }
                else
                {
                    exists = RowidExistsWithCache(inner, innerBt, innerRowid, out innerPositioned);
                }

                if (exists)
                {
                    string? label;
                    long labelOffset = innerRowid - smallInnerRowidBase;
                    bool useDenseLabelCache = denseLabelCache != null &&
                                              denseLabelSeen != null &&
                                              (ulong)labelOffset < (uint)smallInnerRowidLength;
                    var labelCacheArray = denseLabelCache;
                    var labelSeenArray = denseLabelSeen;
                    if (useDenseLabelCache && labelSeenArray![(int)labelOffset] != 0)
                    {
                        label = labelCacheArray![(int)labelOffset];
                    }
                    else if (!useDenseLabelCache && labelCache.TryGetValue(innerRowid, out label))
                    {
                    }
                    else
                    {
                        if (!innerPositioned && !PositionRowid(inner, innerBt, innerRowid))
                        {
                            AdvanceAggregateCursor(outerBt, out rc, out found);
                            continue;
                        }

                        if (innerPositioned)
                        {
                            inner.NullRow = false;
                            InvalidateCursorRowCache(inner);
                        }

                        labelMem.Release();
                        if (!TryReadColumnFast(inner, labelColumn, ref labelMem, _v.CacheCtr) ||
                            (labelMem.Flags & MemFlags.Null) != 0)
                        {
                            label = null;
                        }
                        else if ((labelMem.Flags & MemFlags.Str) != 0)
                        {
                            label = labelMem.Z != null ? Encoding.UTF8.GetString(labelMem.Z, 0, labelMem.N) : string.Empty;
                        }
                        else
                        {
                            label = labelMem.ToObject()?.ToString();
                        }

                        if (useDenseLabelCache)
                        {
                            int offset = (int)labelOffset;
                            denseLabelCache![offset] = label;
                            denseLabelSeen![offset] = 1;
                        }
                        else
                        {
                            labelCache[innerRowid] = label;
                        }
                    }

                    RowidJoinGroupState group;
                    if (label == null)
                    {
                        group = nullGroup ??= s_rowidJoinGroupStatePool.Rent();
                    }
                    else if (!groups.TryGetValue(label, out group!))
                    {
                        group = s_rowidJoinGroupStatePool.Rent();
                        group.Label = label;
                        groups[label] = group;
                    }

                    group.Count++;
                    if (hasIntPair)
                    {
                        if (!valueNull)
                            StepRowidJoinGroupInt64(group, intValue);
                    }
                    else
                    {
                        StepRowidJoinGroupValue(group, in value);
                    }
                }

                AdvanceAggregateCursor(outerBt, out rc, out found);
            }

            if (outputToState)
            {
                if (nullGroup != null)
                    resultState!.Entries.Add(nullGroup);

                foreach (var group in groups.Values)
                    resultState!.Entries.Add(group);

                resultState!.Entries.Sort(CompareRowidJoinGroups);
            }
            else
            {
                if (nullGroup != null)
                    AddRowidJoinGroupSorterRow(sorter!, output, nullGroup);

                foreach (var group in groups.Values)
                    AddRowidJoinGroupSorterRow(sorter!, output, group);
            }

            outer.NullRow = true;
            inner.NullRow = true;
        }
        finally
        {
            key.Release();
            value.Release();
            labelMem.Release();
            if (!outputToState && nullGroup != null)
                s_rowidJoinGroupStatePool.Return(nullGroup);
            if (!outputToState)
            {
                foreach (var group in groups.Values)
                    s_rowidJoinGroupStatePool.Return(group);
            }
            s_rowidJoinGroupDictionaryPool.Return(groups);
            s_rowidJoinLabelCachePool.Return(labelCache);
            if (denseLabelCache != null)
                ArrayPool<string?>.Shared.Return(denseLabelCache, clearArray: true);
            if (denseLabelSeen != null)
                ArrayPool<byte>.Shared.Return(denseLabelSeen);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void AdvanceAggregateCursor(BtCursor cursor, out ResultCode rc, out bool found)
    {
        if (cursor.TryNextOnCurrentLeaf())
        {
            rc = ResultCode.OK;
            found = true;
            return;
        }

        rc = cursor.Next(0);
        found = rc == ResultCode.OK && !cursor.Eof();
    }

    private static void SetRowidJoinGroupLabel(ref Mem dest, string? label)
    {
        if (label == null)
        {
            dest.SetNull();
            return;
        }

        int byteCount = Encoding.UTF8.GetByteCount(label);
        byte[]? rented = null;
        Span<byte> scratch = byteCount <= 256
            ? stackalloc byte[byteCount]
            : rented = ArrayPool<byte>.Shared.Rent(byteCount);
        try
        {
            int written = Encoding.UTF8.GetBytes(label.AsSpan(), scratch);
            dest.SetStringSpan(scratch[..written]);
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void AddRowidJoinGroupSorterRow(SorterState sorter, int tempBase, RowidJoinGroupState group)
    {
        SetRowidJoinGroupLabel(ref _v.AMem[tempBase], group.Label);
        _v.AMem[tempBase + 1].SetInt64(group.Count);
        if (!group.HasValue)
            _v.AMem[tempBase + 2].SetNull();
        else if (group.Overflow)
            throw SumIntegerOverflow();
        else if (!group.HasReal)
            _v.AMem[tempBase + 2].SetInt64(group.SumInt);
        else
            _v.AMem[tempBase + 2].SetDouble(group.SumDouble);

        sorter.AddRow(_v.AMem, tempBase, 3);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepRowidJoinGroupInt64(RowidJoinGroupState group, long value)
    {
        group.HasValue = true;
        if (group.HasReal || group.Overflow)
        {
            group.SumDouble += value;
        }
        else
        {
            if (WillInt64AddOverflow(group.SumInt, value))
            {
                group.Overflow = true;
                group.SumDouble = (double)group.SumInt + value;
            }
            else
            {
                group.SumInt += value;
            }
        }
    }

    private static void StepRowidJoinGroupValue(RowidJoinGroupState group, in Mem value)
    {
        if ((value.Flags & MemFlags.Null) != 0)
            return;

        if ((value.Flags & MemFlags.Str) != 0 &&
            SqlNumericText.NumericType(in value, out long textInteger, out _) == SqlNumericKind.Integer)
        {
            StepRowidJoinGroupInt64(group, textInteger);
            return;
        }

        group.HasValue = true;
        if ((value.Flags & MemFlags.Real) != 0)
        {
            if (!group.HasReal)
            {
                group.SumDouble = group.Overflow ? group.SumDouble : group.SumInt;
                group.HasReal = true;
            }

            group.Overflow = false;
            group.SumDouble += value.R;
        }
        else if ((value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (group.HasReal || group.Overflow)
            {
                group.SumDouble += value.I;
            }
            else
            {
                if (WillInt64AddOverflow(group.SumInt, value.I))
                {
                    group.Overflow = true;
                    group.SumDouble = (double)group.SumInt + value.I;
                }
                else
                {
                    group.SumInt += value.I;
                }
            }
        }
        else
        {
            if (!group.HasReal)
            {
                group.SumDouble = group.Overflow ? group.SumDouble : group.SumInt;
                group.HasReal = true;
            }

            group.Overflow = false;
            group.SumDouble += BuiltinFunctions.ParseDouble(in value);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepRowidJoinSumInt64(
        long value,
        bool hasReal,
        ref long sumInt,
        ref double sumDouble,
        ref bool hasValue,
        ref bool overflow)
    {
        hasValue = true;
        if (overflow || hasReal)
        {
            sumDouble += value;
        }
        else
        {
            if (WillInt64AddOverflow(sumInt, value))
            {
                overflow = true;
                sumDouble = (double)sumInt + value;
            }
            else
            {
                sumInt += value;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StepRowidJoinSumValue(
        in Mem value,
        ref long sumInt,
        ref double sumDouble,
        ref bool hasReal,
        ref bool hasValue,
        ref bool overflow)
    {
        if ((value.Flags & MemFlags.Null) != 0)
            return;

        if ((value.Flags & MemFlags.Str) != 0 &&
            SqlNumericText.NumericType(in value, out long textInteger, out _) == SqlNumericKind.Integer)
        {
            StepRowidJoinSumInt64(textInteger, hasReal, ref sumInt, ref sumDouble, ref hasValue, ref overflow);
            return;
        }

        hasValue = true;
        if ((value.Flags & MemFlags.Real) != 0)
        {
            if (!hasReal)
            {
                sumDouble = overflow ? sumDouble : sumInt;
                hasReal = true;
            }

            overflow = false;
            sumDouble += value.R;
        }
        else if ((value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (hasReal || overflow)
            {
                sumDouble += value.I;
            }
            else
            {
                if (WillInt64AddOverflow(sumInt, value.I))
                {
                    overflow = true;
                    sumDouble = (double)sumInt + value.I;
                }
                else
                {
                    sumInt += value.I;
                }
            }
        }
        else
        {
            if (!hasReal)
            {
                sumDouble = overflow ? sumDouble : sumInt;
                hasReal = true;
            }

            overflow = false;
            sumDouble += BuiltinFunctions.ParseDouble(in value);
        }
    }

    internal static SatsaviException SumIntegerOverflow() => new("integer overflow");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool WillInt64AddOverflow(long left, long right)
        => right > 0 ? left > long.MaxValue - right
           : right < 0 && left < long.MinValue - right;

    private void AddRowToHashTable(int hashTableId, ulong hashKey, Mem[] aMem, int firstValReg, int valueCount)
    {
        if (!_frame.HashTables.TryGetValue(hashTableId, out var hashTable))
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

        try
        {
            hashTable.Insert(hashKey, rowData);
        }
        catch
        {
            HashJoinTable.ReturnValues(valuesArr);
            throw;
        }
    }

    private static bool TryStepAggFast(SatsaviAggFastKind kind, int argCount, Mem[] aMem, int argBase, SatsaviAggContext agg)
    {
        switch (kind)
        {
            case SatsaviAggFastKind.Count:
                if (argCount == 0 || (aMem[argBase].Flags & MemFlags.Null) == 0)
                    agg.Long0++;
                return true;

            case SatsaviAggFastKind.Sum:
            case SatsaviAggFastKind.Total:
                if (argCount != 1)
                    return false;
                StepFastSum(agg, in aMem[argBase]);
                return true;

            case SatsaviAggFastKind.Avg:
                if (argCount != 1)
                    return false;
                StepFastAvg(agg, in aMem[argBase]);
                return true;

            case SatsaviAggFastKind.Min:
                if (argCount != 1)
                    return false;
                return TryStepFastNumericMinMax(agg, in aMem[argBase], isMax: false);

            case SatsaviAggFastKind.Max:
                if (argCount != 1)
                    return false;
                return TryStepFastNumericMinMax(agg, in aMem[argBase], isMax: true);

            default:
                return false;
        }
    }

    private static bool TryFinalAggFast(SatsaviAggFastKind kind, SatsaviAggContext agg, ref Mem dest)
    {
        switch (kind)
        {
            case SatsaviAggFastKind.Count:
                dest.SetInt64(agg.Long0);
                return true;

            case SatsaviAggFastKind.Sum:
                if (!agg.Bool1)
                    dest.SetNull();
                else if (agg.Bool2)
                    throw SumIntegerOverflow();
                else if (!agg.Bool0)
                    dest.SetInt64(agg.Long0);
                else
                    dest.SetDouble(agg.Double0);
                return true;

            case SatsaviAggFastKind.Total:
                double total = 0.0;
                if (agg.Bool1)
                    total = (!agg.Bool0 && !agg.Bool2) ? agg.Long0 : agg.Double0;
                dest.SetDouble(total);
                return true;

            case SatsaviAggFastKind.Avg:
                if (agg.Long0 == 0)
                    dest.SetNull();
                else
                    dest.SetDouble(agg.Double0 / agg.Long0);
                return true;

            case SatsaviAggFastKind.Min:
            case SatsaviAggFastKind.Max:
                if (agg.UserData is FastMinMaxState { HasBest: true } state)
                    BuiltinFunctions.Copy(state.Best, ref dest);
                else if (!agg.Bool1)
                    dest.SetNull();
                else if (agg.Bool0)
                    dest.SetDouble(agg.Double0);
                else
                    dest.SetInt64(agg.Long0);
                return true;

            default:
                return false;
        }
    }

    private static void StepFastSum(SatsaviAggContext agg, in Mem arg)
        => AggregateFunctions.StepSum(agg, in arg);

    private static void StepFastAvg(SatsaviAggContext agg, in Mem arg)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
            return;

        agg.Double0 += (arg.Flags & MemFlags.Real) != 0 ? arg.R :
            (arg.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? arg.I :
            BuiltinFunctions.ParseDouble(in arg);
        agg.Long0++;
    }

    private static bool TryStepFastNumericMinMax(SatsaviAggContext agg, in Mem arg, bool isMax)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
            return true;

        if (agg.UserData is FastMinMaxState state)
        {
            StepFastMinMaxState(state, in arg, isMax);
            return true;
        }

        if ((arg.Flags & MemFlags.Real) != 0)
        {
            if (!agg.Bool1)
            {
                agg.Bool1 = true;
                agg.Bool0 = true;
                agg.Double0 = arg.R;
                return true;
            }

            int cmp = agg.Bool0 ? arg.R.CompareTo(agg.Double0) : -VdbeMem.CompareIntegerToReal(agg.Long0, arg.R);
            if ((isMax && cmp > 0) || (!isMax && cmp < 0))
            {
                agg.Bool0 = true;
                agg.Double0 = arg.R;
            }
            return true;
        }

        if ((arg.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (!agg.Bool1)
            {
                agg.Bool1 = true;
                agg.Bool0 = false;
                agg.Long0 = arg.I;
                return true;
            }

            int cmp = agg.Bool0 ? VdbeMem.CompareIntegerToReal(arg.I, agg.Double0) : arg.I.CompareTo(agg.Long0);
            if ((isMax && cmp > 0) || (!isMax && cmp < 0))
            {
                agg.Bool0 = false;
                agg.Long0 = arg.I;
            }
            return true;
        }

        state = new FastMinMaxState();
        if (agg.Bool1)
        {
            state.HasBest = true;
            if (agg.Bool0)
                state.Best.SetDouble(agg.Double0);
            else
                state.Best.SetInt64(agg.Long0);
        }

        StepFastMinMaxState(state, in arg, isMax);
        agg.UserData = state;
        return true;
    }

    private static void StepFastMinMaxState(FastMinMaxState state, in Mem arg, bool isMax)
    {
        if (!state.HasBest)
        {
            state.HasBest = true;
            BuiltinFunctions.Copy(arg, ref state.Best);
            return;
        }

        int cmp = BuiltinFunctions.MemCompare(arg, state.Best);
        if ((isMax && cmp > 0) || (!isMax && cmp < 0))
            BuiltinFunctions.Copy(arg, ref state.Best);
    }

    private sealed class FastMinMaxState : IDisposable
    {
        public Mem Best = new() { Flags = MemFlags.Null };
        public bool HasBest;

        public void Dispose()
        {
            Best.Release();
        }
    }
}
