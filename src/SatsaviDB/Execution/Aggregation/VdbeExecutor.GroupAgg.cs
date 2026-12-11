using System.Buffers;
using SatsaviDB.Functions;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private static readonly ArrayPool<SatsaviAggContext> s_groupAggContextArrayPool = ArrayPool<SatsaviAggContext>.Shared;
    private const int MaxGroupAggEntryPoolSize = 2048;
    private const int MaxGroupAggStatePoolSize = 64;
    private const int MaxPooledGroupAggStateCapacity = 1024;
    private const int MaxRetainedGroupAggBufferLength = 32;
    private static readonly Stack<GroupAggEntry> s_groupAggEntryPool = new();
    private static readonly Stack<GroupAggState> s_groupAggStatePool = new();
    private static readonly object s_groupAggEntryPoolLock = new();
    private static readonly object s_groupAggStatePoolLock = new();

    private sealed class GroupAggEntry
    {
        public Mem[]? Keys;
        public int KeyCount;
        public SatsaviAggContext[]? Aggs;
        public int AggCount;
        public int InitializedAggCount;
        public GroupAggEntry? CollisionNext;
    }

    private sealed class GroupAggState
    {
        public readonly Dictionary<RowFingerprint, GroupAggEntry> Buckets = new();
        public readonly Dictionary<long, GroupAggEntry> IntegerBuckets = new();
        public readonly List<GroupAggEntry> Entries = new();
        public int ReadIndex = -1;
        public ExecutionMemoryBudget? MemoryBudget;
        public long ReservedBytes;
    }

    private sealed class GroupAggMinMaxState
    {
        public Mem Best = new() { Flags = MemFlags.Null };
        public bool HasBest;
    }

    private readonly Dictionary<int, GroupAggState> _groupAggStates = new();

    private void OpenGroupAgg(GroupAggSpec spec)
    {
        if (_groupAggStates.TryGetValue(spec.StateId, out var existing))
        {
            ClearGroupAggState(existing);
            existing.MemoryBudget = ExecutionMemory;
            return;
        }

        _groupAggStates[spec.StateId] = NewGroupAggState();
    }

    private void StepGroupAgg(GroupAggSpec spec, Mem[] aMem, int keyBase, int argBase)
    {
        if (!_groupAggStates.TryGetValue(spec.StateId, out var state))
        {
            state = NewGroupAggState();
            _groupAggStates[spec.StateId] = state;
        }

        if (spec.DirectCursor >= 0 &&
            TryStepDirectSingleIntegerGroupAgg(spec, state, aMem, keyBase, argBase))
        {
            return;
        }

        StepGroupAggCore(spec, state, aMem, keyBase, argBase);
    }

    private void StepGroupAggCore(
        GroupAggSpec spec,
        GroupAggState state,
        Mem[] aMem,
        int keyBase,
        int argBase)
    {

        var keys = aMem.AsSpan(keyBase, spec.KeyCount);
        var fp = MakeRowFingerprint(keys);
        GroupAggEntry? entry = null;
        if (state.Buckets.TryGetValue(fp, out var head))
        {
            for (var candidate = head; candidate != null; candidate = candidate.CollisionNext)
            {
                if (GroupAggKeysEqual(candidate.Keys!, candidate.KeyCount, keys))
                {
                    entry = candidate;
                    break;
                }
            }
        }

        if (entry == null)
        {
            long entryBytes = EstimateGroupEntryBytes(keys, spec.Functions.Length);
            state.MemoryBudget?.Reserve(entryBytes, "group aggregation entry");
            state.ReservedBytes += entryBytes;
            entry = RentGroupAggEntry();
            PrepareGroupAggEntry(entry, spec.KeyCount, spec.Functions.Length);

            var keyCopies = entry.Keys!;
            for (int i = 0; i < spec.KeyCount; i++)
                BuiltinFunctions.Copy(keys[i], ref keyCopies[i]);

            var aggs = entry.Aggs!;
            entry.KeyCount = spec.KeyCount;
            entry.AggCount = spec.Functions.Length;

            if (head != null)
            {
                entry.CollisionNext = head;
                state.Buckets[fp] = entry;
            }
            else
            {
                state.Buckets[fp] = entry;
            }

            state.Entries.Add(entry);
        }

        var entryAggs = entry.Aggs!;
        if (TryStepFusedGroupAgg(spec, entryAggs, aMem, argBase))
            return;

        for (int i = 0; i < spec.Functions.Length; i++)
        {
            var fn = spec.Functions[i];
            if (fn.DerivedFromFunctionIndex >= 0)
                continue;
            var agg = entryAggs[i];
            if (TryStepGroupAggFast(fn, agg, aMem, argBase))
                continue;

            var func = fn.ResolvedFunction ??= FunctionRegistry.LookupAggregate(fn.FunctionName);
            if (func?.Step == null)
                continue;

            var stepArgsBuf = RentArgsBuf(fn.ArgCount);
            for (int ai = 0; ai < fn.ArgCount; ai++)
                stepArgsBuf[ai] = aMem[argBase + fn.ArgOffset + ai];

            agg.ArgCount = fn.ArgCount;
            func.Step(agg, stepArgsBuf);
        }
    }

    private bool TryStepDirectSingleIntegerGroupAgg(
        GroupAggSpec spec,
        GroupAggState state,
        Mem[] registers,
        int keyBase,
        int argumentBase)
    {
        var cursor = _v.Cursor(spec.DirectCursor);
        if (cursor == null || cursor.NullRow)
            return false;

        if (!TryReadTwoInt64ColumnsLocalNoCache(
                cursor,
                spec.DirectKeyColumn,
                spec.DirectArgumentColumn,
                out bool keyNull,
                out long key,
                out bool argumentNull,
                out long argument))
        {
            if (!TryReadTwoColumnsFast(
                    cursor,
                    spec.DirectKeyColumn,
                    ref registers[keyBase],
                    spec.DirectArgumentColumn,
                    ref registers[argumentBase],
                    _v.CacheCtr))
            {
                return false;
            }

            StepGroupAggCore(spec, state, registers, keyBase, argumentBase);
            return true;
        }

        if (keyNull)
        {
            registers[keyBase].SetNull();
            if (argumentNull) registers[argumentBase].SetNull();
            else registers[argumentBase].SetInt64(argument);
            StepGroupAggCore(spec, state, registers, keyBase, argumentBase);
            return true;
        }

        if (!state.IntegerBuckets.TryGetValue(key, out var entry))
        {
            registers[keyBase].SetInt64(key);
            if (argumentNull) registers[argumentBase].SetNull();
            else registers[argumentBase].SetInt64(argument);
            StepGroupAggCore(spec, state, registers, keyBase, argumentBase);

            var fingerprint = MakeRowFingerprint(registers.AsSpan(keyBase, 1));
            if (!state.Buckets.TryGetValue(fingerprint, out entry))
                return true;
            while (entry != null &&
                   !GroupAggKeysEqual(entry.Keys!, entry.KeyCount,
                       registers.AsSpan(keyBase, 1)))
            {
                entry = entry.CollisionNext;
            }
            if (entry == null)
                return true;
            state.IntegerBuckets[key] = entry;
            return true;
        }

        switch (spec.FastShape)
        {
            case GroupAggFastShape.CountSumDerivedAvg:
                entry.Aggs![0].Long0++;
                if (!argumentNull)
                    StepGroupAggSumInt64(entry.Aggs[1], argument);
                return true;

            case GroupAggFastShape.CountAvgMinMaxSum:
                entry.Aggs![0].Long0++;
                if (!argumentNull)
                {
                    ref Mem argumentMem = ref registers[argumentBase];
                    argumentMem.SetInt64(argument);
                    StepGroupAggAvg(entry.Aggs[1], in argumentMem);
                    StepGroupAggMinMax(entry.Aggs[2], in argumentMem, isMax: false);
                    StepGroupAggMinMax(entry.Aggs[3], in argumentMem, isMax: true);
                    StepGroupAggSumInt64(entry.Aggs[4], argument);
                }
                return true;
        }

        return false;
    }

    private static void StepGroupAggSumInt64(SatsaviAggContext aggregate, long value)
    {
        aggregate.Bool1 = true;
        aggregate.Long1++;
        if (!aggregate.Bool2)
        {
            try
            {
                aggregate.Long0 = checked(aggregate.Long0 + value);
            }
            catch (OverflowException)
            {
                aggregate.Bool2 = true;
            }
        }
        aggregate.Double0 += value;
    }

    private bool RewindGroupAgg(int stateId)
    {
        if (!_groupAggStates.TryGetValue(stateId, out var state) || state.Entries.Count == 0)
            return false;

        state.ReadIndex = 0;
        return true;
    }

    private bool NextGroupAgg(int stateId)
    {
        if (!_groupAggStates.TryGetValue(stateId, out var state))
            return false;

        state.ReadIndex++;
        return state.ReadIndex >= 0 && state.ReadIndex < state.Entries.Count;
    }

    private void LoadGroupAgg(GroupAggSpec spec, Mem[] aMem, int resultBase)
    {
        if (!_groupAggStates.TryGetValue(spec.StateId, out var state))
            return;
        if (state.ReadIndex < 0 || state.ReadIndex >= state.Entries.Count)
            return;

        var entry = state.Entries[state.ReadIndex];
        for (int i = 0; i < spec.GroupKeyResultColumns.Length; i++)
        {
            int resultCol = spec.GroupKeyResultColumns[i];
            if (resultCol >= 0)
                BuiltinFunctions.Copy(entry.Keys![i], ref aMem[resultBase + resultCol]);
        }

        for (int i = 0; i < spec.Functions.Length; i++)
        {
            var fn = spec.Functions[i];
            if (fn.DerivedFromFunctionIndex >= 0)
            {
                var source = entry.Aggs![fn.DerivedFromFunctionIndex];
                ref Mem derivedDestination = ref aMem[resultBase + fn.ResultColumnIndex];
                if (source.Long1 == 0)
                    derivedDestination.SetNull();
                else
                    derivedDestination.SetDouble(source.Double0 / source.Long1);
                continue;
            }
            var agg = entry.Aggs![i];
            if (TryLoadGroupAggFast(fn, agg, ref aMem[resultBase + fn.ResultColumnIndex]))
                continue;

            var func = fn.ResolvedFunction ??= FunctionRegistry.LookupAggregate(fn.FunctionName);
            if (func?.Final == null)
            {
                aMem[resultBase + fn.ResultColumnIndex].SetNull();
                continue;
            }

            _frame.FunctionContext.Reset(aMem, resultBase + fn.ResultColumnIndex, 0, _v.Db);
            func.Final(agg, _frame.FunctionContext);
        }
    }

    private void CleanupGroupAggStates()
    {
        foreach (var state in _groupAggStates.Values)
        {
            ClearGroupAggState(state);
            ReturnGroupAggState(state);
        }
        _groupAggStates.Clear();
    }

    private GroupAggState NewGroupAggState()
    {
        lock (s_groupAggStatePoolLock)
        {
            if (s_groupAggStatePool.TryPop(out var state))
            {
                state.MemoryBudget = ExecutionMemory;
                return state;
            }
        }

        return new GroupAggState { MemoryBudget = ExecutionMemory };
    }

    private static long EstimateGroupEntryBytes(ReadOnlySpan<Mem> keys, int aggregateCount)
    {
        long bytes = 96L + keys.Length * 64L + aggregateCount * 64L;
        for (int i = 0; i < keys.Length; i++)
            bytes += Math.Max(keys[i].N, 0);
        return bytes;
    }

    private static bool GroupAggKeysEqual(Mem[] storedKeys, int storedKeyCount, ReadOnlySpan<Mem> currentKeys)
    {
        if (storedKeyCount != currentKeys.Length)
            return false;

        for (int i = 0; i < storedKeyCount; i++)
        {
            if (BuiltinFunctions.MemCompare(storedKeys[i], currentKeys[i]) != 0)
                return false;
        }

        return true;
    }

    private static bool TryStepGroupAggFast(GroupAggFuncSpec fn, SatsaviAggContext agg, Mem[] aMem, int argBase)
    {
        switch (ResolveGroupAggFastKind(fn))
        {
            case GroupAggFastKind.CountAll:
                agg.Long0++;
                return true;

            case GroupAggFastKind.CountNonNull:
                if ((aMem[argBase + fn.ArgOffset].Flags & MemFlags.Null) == 0)
                    agg.Long0++;
                return true;

            case GroupAggFastKind.Sum:
                StepGroupAggSum(agg, in aMem[argBase + fn.ArgOffset]);
                return true;

            case GroupAggFastKind.Avg:
                StepGroupAggAvg(agg, in aMem[argBase + fn.ArgOffset]);
                return true;

            case GroupAggFastKind.Min:
                StepGroupAggMinMax(agg, in aMem[argBase + fn.ArgOffset], isMax: false);
                return true;

            case GroupAggFastKind.Max:
                StepGroupAggMinMax(agg, in aMem[argBase + fn.ArgOffset], isMax: true);
                return true;

            default:
                return false;
        }
    }

    private static bool TryLoadGroupAggFast(GroupAggFuncSpec fn, SatsaviAggContext agg, ref Mem dest)
    {
        switch (ResolveGroupAggFastKind(fn))
        {
            case GroupAggFastKind.CountAll:
            case GroupAggFastKind.CountNonNull:
                dest.SetInt64(agg.Long0);
                return true;

            case GroupAggFastKind.Sum:
                if (!agg.Bool1)
                    dest.SetNull();
                else if (!agg.Bool0 && !agg.Bool2)
                    dest.SetInt64(agg.Long0);
                else
                    dest.SetDouble(agg.Double0);
                return true;

            case GroupAggFastKind.Avg:
                if (agg.Long0 == 0)
                    dest.SetNull();
                else
                    dest.SetDouble(agg.Double0 / agg.Long0);
                return true;

            case GroupAggFastKind.Min:
            case GroupAggFastKind.Max:
                if (agg.UserData is GroupAggMinMaxState { HasBest: true } state)
                    BuiltinFunctions.Copy(state.Best, ref dest);
                else if (agg.Bool1)
                {
                    if (agg.Bool0)
                        dest.SetDouble(agg.Double0);
                    else
                        dest.SetInt64(agg.Long0);
                }
                else
                    dest.SetNull();
                return true;

            default:
                return false;
        }
    }

    private static GroupAggFastKind ResolveGroupAggFastKind(GroupAggFuncSpec fn)
    {
        var kind = fn.FastKind;
        if (kind != GroupAggFastKind.Unresolved)
            return kind;

        kind = GroupAggFastKind.None;
        if (string.Equals(fn.FunctionName, "count", StringComparison.OrdinalIgnoreCase))
        {
            kind = fn.ArgCount == 0 ? GroupAggFastKind.CountAll :
                fn.ArgCount == 1 ? GroupAggFastKind.CountNonNull : GroupAggFastKind.None;
        }
        else if (fn.ArgCount == 1 && string.Equals(fn.FunctionName, "sum", StringComparison.OrdinalIgnoreCase))
        {
            kind = GroupAggFastKind.Sum;
        }
        else if (fn.ArgCount == 1 && string.Equals(fn.FunctionName, "avg", StringComparison.OrdinalIgnoreCase))
        {
            kind = GroupAggFastKind.Avg;
        }
        else if (fn.ArgCount == 1 && string.Equals(fn.FunctionName, "min", StringComparison.OrdinalIgnoreCase))
        {
            kind = GroupAggFastKind.Min;
        }
        else if (fn.ArgCount == 1 && string.Equals(fn.FunctionName, "max", StringComparison.OrdinalIgnoreCase))
        {
            kind = GroupAggFastKind.Max;
        }

        fn.FastKind = kind;
        return kind;
    }

    private static void StepGroupAggSum(SatsaviAggContext agg, in Mem arg)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
            return;

        agg.Bool1 = true;
        agg.Long1++;
        if ((arg.Flags & MemFlags.Real) != 0)
        {
            agg.Bool0 = true;
            agg.Double0 += arg.R;
        }
        else if ((arg.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            if (!agg.Bool2)
            {
                try
                {
                    agg.Long0 = checked(agg.Long0 + arg.I);
                }
                catch (OverflowException)
                {
                    agg.Bool2 = true;
                }
            }

            agg.Double0 += (double)arg.I;
        }
        else
        {
            agg.Bool0 = true;
            agg.Double0 += BuiltinFunctions.ParseDouble(in arg);
        }
    }

    private static void StepGroupAggAvg(SatsaviAggContext agg, in Mem arg)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
            return;

        agg.Double0 += (arg.Flags & MemFlags.Real) != 0 ? arg.R :
            (arg.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? (double)arg.I :
            BuiltinFunctions.ParseDouble(in arg);
        agg.Long0++;
    }

    private static void StepGroupAggMinMax(SatsaviAggContext agg, in Mem arg, bool isMax)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
            return;

        var state = agg.UserData as GroupAggMinMaxState;
        if (state == null && TryStepGroupAggNumericMinMax(agg, in arg, isMax))
            return;

        if (state == null)
        {
            state = new GroupAggMinMaxState();
            agg.UserData = state;
            if (agg.Bool1)
            {
                state.HasBest = true;
                if (agg.Bool0)
                    state.Best.SetDouble(agg.Double0);
                else
                    state.Best.SetInt64(agg.Long0);
            }
        }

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

    private static bool TryStepGroupAggNumericMinMax(SatsaviAggContext agg, in Mem arg, bool isMax)
    {
        if ((arg.Flags & MemFlags.Real) != 0)
        {
            if (!agg.Bool1)
            {
                agg.Bool1 = true;
                agg.Bool0 = true;
                agg.Double0 = arg.R;
                return true;
            }

            double best = agg.Bool0 ? agg.Double0 : agg.Long0;
            if ((isMax && arg.R > best) || (!isMax && arg.R < best))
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

            double best = agg.Bool0 ? agg.Double0 : agg.Long0;
            if ((isMax && arg.I > best) || (!isMax && arg.I < best))
            {
                agg.Bool0 = false;
                agg.Long0 = arg.I;
            }
            return true;
        }

        return false;
    }

    private static void ClearGroupAggState(GroupAggState state)
    {
        foreach (var entry in state.Entries)
        {
            var keys = entry.Keys!;
            for (int i = 0; i < entry.KeyCount; i++)
                keys[i].Release();
            Array.Clear(keys, 0, entry.KeyCount);

            var aggs = entry.Aggs!;
            for (int i = 0; i < entry.AggCount; i++)
            {
                if (aggs[i].UserData is GroupAggMinMaxState minMaxState)
                    minMaxState.Best.Release();
                aggs[i].Reset();
            }
            ReturnGroupAggEntry(entry);
        }

        state.Buckets.Clear();
        state.IntegerBuckets.Clear();
        state.Entries.Clear();
        state.ReadIndex = -1;
        state.MemoryBudget?.Release(state.ReservedBytes);
        state.ReservedBytes = 0;
        state.MemoryBudget = null;
    }

    private static GroupAggEntry RentGroupAggEntry()
    {
        lock (s_groupAggEntryPoolLock)
        {
            if (s_groupAggEntryPool.TryPop(out var entry))
                return entry;
        }

        return new GroupAggEntry();
    }

    private static void PrepareGroupAggEntry(GroupAggEntry entry, int keyCount, int aggregateCount)
    {
        if (entry.Keys == null || entry.Keys.Length < keyCount)
        {
            if (entry.Keys != null)
                MemArrayPool.Return(entry.Keys, clearBuffer: false);
            entry.Keys = MemArrayPool.Rent(keyCount);
        }

        if (entry.Aggs == null || entry.Aggs.Length < aggregateCount)
        {
            ReleaseGroupAggContexts(entry);
            entry.Aggs = s_groupAggContextArrayPool.Rent(aggregateCount);
        }

        for (int i = entry.InitializedAggCount; i < aggregateCount; i++)
            entry.Aggs[i] = AggregateContextPool.Rent();
        if (entry.InitializedAggCount < aggregateCount)
            entry.InitializedAggCount = aggregateCount;
    }

    private static void ReturnGroupAggEntry(GroupAggEntry entry)
    {
        entry.KeyCount = 0;
        entry.AggCount = 0;
        entry.CollisionNext = null;

        if (entry.Keys is { Length: > MaxRetainedGroupAggBufferLength } ||
            entry.Aggs is { Length: > MaxRetainedGroupAggBufferLength })
        {
            ReleaseGroupAggEntryBuffers(entry);
            return;
        }

        lock (s_groupAggEntryPoolLock)
        {
            if (s_groupAggEntryPool.Count < MaxGroupAggEntryPoolSize)
            {
                s_groupAggEntryPool.Push(entry);
                return;
            }
        }

        ReleaseGroupAggEntryBuffers(entry);
    }

    private static void ReleaseGroupAggEntryBuffers(GroupAggEntry entry)
    {
        if (entry.Keys != null)
        {
            MemArrayPool.Return(entry.Keys, clearBuffer: false);
            entry.Keys = null;
        }

        ReleaseGroupAggContexts(entry);
        entry.Aggs = null;
    }

    private static void ReleaseGroupAggContexts(GroupAggEntry entry)
    {
        if (entry.Aggs == null)
        {
            entry.InitializedAggCount = 0;
            return;
        }

        for (int i = 0; i < entry.InitializedAggCount; i++)
        {
            AggregateContextPool.Return(entry.Aggs[i]);
            entry.Aggs[i] = null!;
        }
        entry.InitializedAggCount = 0;
        Array.Clear(entry.Aggs);
        s_groupAggContextArrayPool.Return(entry.Aggs, clearArray: false);
    }

    private static void ReturnGroupAggState(GroupAggState state)
    {
        if (state.Entries.Capacity > MaxPooledGroupAggStateCapacity ||
            state.Buckets.EnsureCapacity(0) > MaxPooledGroupAggStateCapacity)
            return;

        lock (s_groupAggStatePoolLock)
        {
            if (s_groupAggStatePool.Count < MaxGroupAggStatePoolSize)
                s_groupAggStatePool.Push(state);
        }
    }

    private static bool TryStepFusedGroupAgg(
        GroupAggSpec spec,
        SatsaviAggContext[] aggregates,
        Mem[] registers,
        int argumentBase)
    {
        switch (spec.FastShape)
        {
            case GroupAggFastShape.CountSumDerivedAvg:
                aggregates[0].Long0++;
                StepGroupAggSum(aggregates[1],
                    in registers[argumentBase + spec.Functions[1].ArgOffset]);
                return true;

            case GroupAggFastShape.CountAvgMinMaxSum:
                ref readonly Mem argument = ref registers[
                    argumentBase + spec.Functions[1].ArgOffset];
                aggregates[0].Long0++;
                StepGroupAggAvg(aggregates[1], in argument);
                StepGroupAggMinMax(aggregates[2], in argument, isMax: false);
                StepGroupAggMinMax(aggregates[3], in argument, isMax: true);
                StepGroupAggSum(aggregates[4], in argument);
                return true;

            default:
                return false;
        }
    }
}
