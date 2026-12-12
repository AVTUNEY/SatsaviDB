using SatsaviDB.Execution;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private readonly List<(string OrphanQuery, Mem[] Key)> _statementForeignKeys = new();
    private readonly List<(string OrphanQuery, Mem[] Key)> _deferredForeignKeys = new();

    public int DeferredFkViolations => _deferredForeignKeys.Count;

    internal void RecheckForeignKey(string orphanQuery, Mem[] key, bool deferred)
        => (deferred || DeferForeignKeys ? _deferredForeignKeys : _statementForeignKeys).Add((orphanQuery, key));

    internal bool ForeignKeysHoldAfterStatement() => KeysHold(_statementForeignKeys);

    internal bool DeferredForeignKeysHold() => KeysHold(_deferredForeignKeys);

    internal void ForgetStatementForeignKeys()
    {
        _statementForeignKeys.Clear();
        if (!InExplicitTransaction)
            _deferredForeignKeys.Clear();
    }

    private bool KeysHold(List<(string OrphanQuery, Mem[] Key)> keys)
    {
        if (keys.Count == 0)
            return true;
        var queries = new Dictionary<string, SatsaviStatement>(StringComparer.Ordinal);
        try
        {
            foreach (var (orphanQuery, key) in keys)
            {
                if (!queries.TryGetValue(orphanQuery, out SatsaviStatement? query))
                {
                    query = Prepare(orphanQuery);
                    queries.Add(orphanQuery, query);
                }

                if (FindsOrphan(query, key))
                    return false;
            }
        }
        finally
        {
            foreach (SatsaviStatement query in queries.Values)
                query.Dispose();
        }

        keys.Clear();
        return true;
    }

    private static bool FindsOrphan(SatsaviStatement query, Mem[] key)
    {
        query.Reset();
        query.Vdbe.NoAutoCommit = true;
        for (int i = 0; i < key.Length; i++)
            query.Vdbe.AVar[i] = Mem.CloneMem(key[i]);
        return query.Step() == StepResult.Row;
    }
}
