using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed class EphemeralCursorStore
{
    private int _referenceCount;
    private ExecutionMemoryBudget? _memoryBudget;

    internal EphemeralCursorStore()
    {
        Rows = null!;
    }

    internal void Initialize(List<byte[]> rows)
    {
        Rows = rows;
        Volatile.Write(ref _referenceCount, 1);
    }

    internal List<byte[]> Rows { get; set; }
    internal EphemeralRecordArena? Arena { get; private set; }
    internal List<RowFingerprint>? RowFingerprints { get; set; }
    internal HashSet<string>? ValueSet { get; set; }
    internal HashSet<RowFingerprint>? FingerprintSet { get; set; }
    internal int ReferenceCount => Volatile.Read(ref _referenceCount);
    internal int RowCount => Arena?.Count ?? Rows.Count;
    internal SatsaviStatement? PendingRows { get; set; }
    internal RecursionQueue? Queue { get; set; }

    internal bool HasRow(int index)
    {
        while (index >= RowCount)
        {
            if (PendingRows == null || !VdbeExecutor.ReadPendingRow(this))
                return false;
        }

        return true;
    }

    internal void ReadAllPendingRows()
    {
        while (PendingRows != null)
            VdbeExecutor.ReadPendingRow(this);
    }

    internal EphemeralRecordArena EnableArena()
    {
        if (Arena != null)
            return Arena;
        if (Rows.Count != 0)
            throw new InvalidOperationException("Cannot enable arena storage after list rows have been added.");
        Arena = EphemeralRecordArenaPool.Rent();
        Arena.AttachMemoryBudget(_memoryBudget);
        return Arena;
    }

    internal void AttachMemoryBudget(ExecutionMemoryBudget? budget)
    {
        _memoryBudget = budget;
        Arena?.AttachMemoryBudget(budget);
    }

    internal ReadOnlySpan<byte> GetRowSpan(int index)
        => Arena != null ? Arena.GetSpan(index) : Rows[index];

    internal void ClearRows()
    {
        if (Arena != null)
            Arena.Reset();
        else if (Rows is EphemeralRowList pooledRows)
            pooledRows.Reset();
        else
            Rows.Clear();
    }

    internal EphemeralCursorStore AddReference()
    {
        while (true)
        {
            int count = Volatile.Read(ref _referenceCount);
            if (count == 0)
                throw new ObjectDisposedException(nameof(EphemeralCursorStore));
            if (Interlocked.CompareExchange(ref _referenceCount, count + 1, count) == count)
                return this;
        }
    }

    internal void Release()
    {
        int count = Interlocked.Decrement(ref _referenceCount);
        if (count > 0)
            return;
        if (count < 0)
            throw new InvalidOperationException("Ephemeral cursor store released more than once.");

        PendingRows = null;
        Queue = null;
        EphemeralRowListPool.Return(Rows);
        Rows = null!;
        EphemeralRecordArenaPool.Return(Arena);
        Arena = null;
        _memoryBudget = null;
        EphemeralRowFingerprintListPool.Return(RowFingerprints as EphemeralRowFingerprintList);
        RowFingerprints = null;
        EphemeralSetPool.Return(ValueSet as EphemeralStringSet);
        ValueSet = null;
        EphemeralRowFingerprintSetPool.Return(FingerprintSet as EphemeralRowFingerprintSet);
        FingerprintSet = null;
        EphemeralCursorStorePool.Return(this);
    }
}

internal static class EphemeralCursorStorePool
{
    private const int MaximumPoolSize = 256;
    private static readonly Stack<EphemeralCursorStore> Pool = new(MaximumPoolSize);
    private static readonly object Sync = new();

    internal static EphemeralCursorStore Rent(List<byte[]> rows)
    {
        EphemeralCursorStore store;
        lock (Sync)
            store = Pool.Count == 0 ? new EphemeralCursorStore() : Pool.Pop();
        store.Initialize(rows);
        return store;
    }

    internal static void Return(EphemeralCursorStore store)
    {
        lock (Sync)
        {
            if (Pool.Count < MaximumPoolSize)
                Pool.Push(store);
        }
    }
}
