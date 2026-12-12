using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB;

internal enum TransactionLifecycleState
{
    Active,
    Committing,
    Committed,
    RollingBack,
    RolledBack,
    Failed,
}

internal sealed class TransactionContext
{
    private static long s_nextId;
    private readonly List<TransactionIndexUndo> _indexUndo = new();
    private List<string>? _savepoints;

    internal TransactionContext(TransactionIsolationLevel isolationLevel, long baseSnapshotVersion)
    {
        Id = Interlocked.Increment(ref s_nextId);
        IsolationLevel = isolationLevel;
        BaseSnapshotVersion = baseSnapshotVersion;
        State = TransactionLifecycleState.Active;
    }

    internal long Id { get; }
    internal TransactionIsolationLevel IsolationLevel { get; }
    internal long BaseSnapshotVersion { get; }
    internal TransactionLifecycleState State { get; private set; }
    internal bool IsActive => State == TransactionLifecycleState.Active;
    internal bool StartedBySavepoint { get; set; }

    internal int SavepointCount => _savepoints?.Count ?? 0;

    internal void PushSavepoint(string name) => (_savepoints ??= new List<string>()).Add(name);

    internal int FindSavepoint(string name)
    {
        if (_savepoints == null)
            return -1;
        for (int i = _savepoints.Count - 1; i >= 0; i--)
        {
            if (SqlIdentifier.Equals(_savepoints[i], name))
                return i;
        }
        return -1;
    }

    internal void TruncateSavepoints(int count)
    {
        if (_savepoints != null && count < _savepoints.Count)
            _savepoints.RemoveRange(count, _savepoints.Count - count);
    }

    internal void BeginCommit()
    {
        if (State != TransactionLifecycleState.Active)
            throw new InvalidOperationException($"Transaction {Id} cannot commit from state {State}.");
        State = TransactionLifecycleState.Committing;
    }

    internal void MarkCommitted() => State = TransactionLifecycleState.Committed;
    internal void MarkFailed() => State = TransactionLifecycleState.Failed;
    internal void BeginRollback() => State = TransactionLifecycleState.RollingBack;
    internal void MarkRolledBack() => State = TransactionLifecycleState.RolledBack;

    internal void RecordInsert(IndexInfo index, IndexEntry entry)
        => _indexUndo.Add(TransactionIndexUndo.ForInsert(index, entry));

    internal void RecordDelete(IndexInfo index, IndexEntry entry)
        => _indexUndo.Add(TransactionIndexUndo.ForDelete(index, entry));

    internal void ClearIndexUndo() => _indexUndo.Clear();

    internal void RollbackIndexChanges()
    {
        for (int i = _indexUndo.Count - 1; i >= 0; i--)
        {
            var item = _indexUndo[i];
            var index = item.Index;
            var entry = item.Entry;
            if (item.Kind == TransactionIndexUndoKind.Insert)
            {
                int pos = index.FindExact(entry.Keys, entry.Rowid, entry.Keys.Length);
                if (pos >= 0)
                    index.Entries.RemoveAt(pos);
            }
            else
            {
                int existing = index.FindExact(entry.Keys, entry.Rowid, entry.Keys.Length);
                if (existing < 0)
                {
                    int pos = index.FindInsertPos(entry.Keys, entry.Rowid, entry.Keys.Length);
                    if (pos == index.Entries.Count)
                        index.Entries.Add(entry);
                    else
                        index.Entries.Insert(pos, entry);
                }
            }
            index.InvalidateExactKeyCache(suppressRebuild: true);
        }
        _indexUndo.Clear();
    }

    private enum TransactionIndexUndoKind
    {
        Insert,
        Delete,
    }

    private readonly struct TransactionIndexUndo
    {
        private TransactionIndexUndo(
            TransactionIndexUndoKind kind,
            IndexInfo index,
            IndexEntry entry)
        {
            Kind = kind;
            Index = index;
            Entry = entry;
        }

        internal readonly TransactionIndexUndoKind Kind;
        internal readonly IndexInfo Index;
        internal readonly IndexEntry Entry;

        internal static TransactionIndexUndo ForInsert(IndexInfo index, IndexEntry entry)
            => new(TransactionIndexUndoKind.Insert, index, entry);

        internal static TransactionIndexUndo ForDelete(IndexInfo index, IndexEntry entry)
            => new(TransactionIndexUndoKind.Delete, index, entry);
    }
}
