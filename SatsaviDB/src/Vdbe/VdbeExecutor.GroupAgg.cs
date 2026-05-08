using SatsaviDB.Functions;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    private sealed class GroupAggEntry
    {
        public required Mem[] Keys { get; init; }
        public required SatsaviAggContext[] Aggs { get; init; }
    }

    private sealed class GroupAggState
    {
        public readonly Dictionary<RowFingerprint, List<GroupAggEntry>> Buckets = new();
        public readonly List<GroupAggEntry> Entries = new();
        public int ReadIndex = -1;
    }

    private readonly Dictionary<int, GroupAggState> _groupAggStates = new();

    private void OpenGroupAgg(GroupAggSpec spec)
    {
        if (_groupAggStates.TryGetValue(spec.StateId, out var existing))
        {
            ClearGroupAggState(existing);
            return;
        }

        _groupAggStates[spec.StateId] = new GroupAggState();
    }

    private void StepGroupAgg(GroupAggSpec spec, Mem[] aMem, int keyBase, int argBase)
    {
        if (!_groupAggStates.TryGetValue(spec.StateId, out var state))
        {
            state = new GroupAggState();
            _groupAggStates[spec.StateId] = state;
        }

        var keys = aMem.AsSpan(keyBase, spec.KeyCount);
        var fp = MakeRowFingerprint(keys);
        GroupAggEntry? entry = null;
        if (state.Buckets.TryGetValue(fp, out var bucket))
        {
            foreach (var candidate in bucket)
            {
                if (GroupAggKeysEqual(candidate.Keys, keys))
                {
                    entry = candidate;
                    break;
                }
            }
        }
        else
        {
            bucket = new List<GroupAggEntry>(1);
            state.Buckets[fp] = bucket;
        }

        if (entry == null)
        {
            var keyCopies = new Mem[spec.KeyCount];
            for (int i = 0; i < spec.KeyCount; i++)
                BuiltinFunctions.Copy(keys[i], ref keyCopies[i]);

            var aggs = new SatsaviAggContext[spec.Functions.Length];
            for (int i = 0; i < aggs.Length; i++)
                aggs[i] = AggregateContextPool.Rent();

            entry = new GroupAggEntry { Keys = keyCopies, Aggs = aggs };
            bucket.Add(entry);
            state.Entries.Add(entry);
        }

        for (int i = 0; i < spec.Functions.Length; i++)
        {
            var fn = spec.Functions[i];
            var func = FunctionRegistry.Lookup(fn.FunctionName);
            if (func?.Step == null)
                continue;

            var stepArgsBuf = RentArgsBuf(fn.ArgCount);
            for (int ai = 0; ai < fn.ArgCount; ai++)
                stepArgsBuf[ai] = aMem[argBase + fn.ArgOffset + ai];

            entry.Aggs[i].ArgCount = fn.ArgCount;
            func.Step(entry.Aggs[i], stepArgsBuf);
        }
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
                BuiltinFunctions.Copy(entry.Keys[i], ref aMem[resultBase + resultCol]);
        }

        for (int i = 0; i < spec.Functions.Length; i++)
        {
            var fn = spec.Functions[i];
            var func = FunctionRegistry.Lookup(fn.FunctionName);
            if (func?.Final == null)
            {
                aMem[resultBase + fn.ResultColumnIndex].SetNull();
                continue;
            }

            _funcCtx.Reset(aMem, resultBase + fn.ResultColumnIndex, 0, _v.Db);
            func.Final(entry.Aggs[i], _funcCtx);
        }
    }

    private void CleanupGroupAggStates()
    {
        foreach (var state in _groupAggStates.Values)
            ClearGroupAggState(state);
        _groupAggStates.Clear();
    }

    private static bool GroupAggKeysEqual(Mem[] storedKeys, ReadOnlySpan<Mem> currentKeys)
    {
        if (storedKeys.Length != currentKeys.Length)
            return false;

        for (int i = 0; i < storedKeys.Length; i++)
        {
            if (BuiltinFunctions.MemCompare(storedKeys[i], currentKeys[i]) != 0)
                return false;
        }

        return true;
    }

    private static void ClearGroupAggState(GroupAggState state)
    {
        foreach (var entry in state.Entries)
        {
            for (int i = 0; i < entry.Keys.Length; i++)
                entry.Keys[i].Release();
            for (int i = 0; i < entry.Aggs.Length; i++)
                AggregateContextPool.Return(entry.Aggs[i]);
        }

        state.Buckets.Clear();
        state.Entries.Clear();
        state.ReadIndex = -1;
    }
}
