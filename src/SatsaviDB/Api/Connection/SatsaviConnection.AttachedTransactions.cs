using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    private static readonly List<AttachedDatabase> s_noAttachedDatabases = new(0);
    private List<AttachedDatabase>? _attachedDatabaseList;

    private List<AttachedDatabase> _attachedDatabases => _attachedDatabaseList ?? s_noAttachedDatabases;

    private void AddAttachedDatabase(AttachedDatabase database)
        => (_attachedDatabaseList ??= new List<AttachedDatabase>()).Add(database);
    private bool _simulatedCrashInCommit;

    internal bool HasAttachedDatabases => _attachedDatabases.Count != 0;

    internal IReadOnlyList<AttachedDatabase> AttachedDatabases => _attachedDatabases;

    internal long StorageGeneration { get; private set; }

    internal bool IsMemoryDatabase => _openedDataSource == ":memory:";

    internal AttachedDatabase? FindAttachedDatabase(string schemaName)
    {
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (SqlIdentifier.Equals(database.Name, schemaName))
                return database;
        }
        return null;
    }

    internal AttachedDatabase? FindAttachedDatabase(BTree btree)
    {
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (ReferenceEquals(database.Storage.Btree, btree))
                return database;
        }
        return null;
    }

    internal BTree? GetAttachedBtree(string schemaName)
        => FindAttachedDatabase(schemaName)?.Storage.Btree;

    internal ResultCode JoinAttachedTransaction(AttachedDatabase database, bool write)
    {
        BTree btree = database.Btree;
        int state = btree.TxnState();
        if (state == (int)TransactionStatePublic.Write ||
            (state == (int)TransactionStatePublic.Read && !write))
            return ResultCode.OK;

        if (write)
            AcquireAttachedWriter(database);
        var rc = btree.BeginTrans(write ? 1 : 0, out _);
        if (rc != ResultCode.OK)
        {
            if (state == (int)TransactionStatePublic.None)
                ReleaseAttachedWriter(database);
            return rc;
        }

        if (write)
        {
            foreach (string savepoint in _btree?.Bt?.Pager?.SavepointNames ?? Array.Empty<string>())
            {
                rc = btree.BeginSavepoint(savepoint);
                if (rc != ResultCode.OK)
                    return rc;
            }
        }

        if (_loadingSchema)
            return ResultCode.OK;
        rc = database.Storage.SynchronizeAttachedStorage();
        if (rc != ResultCode.OK)
            return rc;
        rc = btree.ReadSchemaCookie(out uint cookie);
        if (rc != ResultCode.OK)
            return rc;
        if (cookie != database.ObservedSchemaCookie)
        {
            database.SchemaReloadRequired = true;
            return ResultCode.Schema;
        }
        if (database.Storage.StorageGeneration != database.ObservedStorageGeneration)
        {
            database.ObservedStorageGeneration = database.Storage.StorageGeneration;
            RebaseAttachedLogicalState(database);
        }
        return ResultCode.OK;
    }

    private void AcquireAttachedWriter(AttachedDatabase database)
    {
        if (database.WriterLease != null || database.IsMemory)
            return;
        if (database.Btree.TxnState() == (int)TransactionStatePublic.None)
            database.Btree.ReleaseIdleReadSnapshot();
        database.WriterLease = database.Storage.AcquireAttachmentWriterLease();
    }

    private static void ReleaseAttachedWriter(AttachedDatabase database)
    {
        IDisposable? lease = database.WriterLease;
        database.WriterLease = null;
        lease?.Dispose();
    }

    internal IDisposable AcquireAttachmentWriterLease()
    {
        if (_writerOwnership != null || _openedDataSource is not { } path || path == ":memory:")
            return NoopDisposable.Instance;
        RetainWriterGate();
        return new ReleaseWriterOnDispose(this);
    }

    internal void BeginAttachedSavepoint(string name)
    {
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (database.Btree.TxnState() != (int)TransactionStatePublic.Write)
                continue;
            var rc = database.Btree.BeginSavepoint(name);
            if (rc != ResultCode.OK)
                throw new SatsaviException($"cannot open savepoint on database {database.Name}: {rc}", rc);
        }
    }

    internal void ReleaseAttachedSavepoint(string name)
    {
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (database.Btree.TxnState() == (int)TransactionStatePublic.Write)
                database.Btree.ReleaseSavepoint(name);
        }
    }

    internal ResultCode RollbackAttachedSavepoint(string name)
    {
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (database.Btree.TxnState() != (int)TransactionStatePublic.Write)
                continue;
            var rc = database.Btree.RollbackSavepoint(name);
            if (rc != ResultCode.OK)
                return rc;
        }
        return ResultCode.OK;
    }

    internal ResultCode CommitDatabases()
    {
        if (_attachedDatabases.Count == 0)
            return _btree?.Commit() ?? ResultCode.OK;

        var writers = new List<BTree>(_attachedDatabases.Count + 1);
        if (_btree != null && _btree.TxnState() == (int)TransactionStatePublic.Write)
            writers.Add(_btree);
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            BTree btree = database.Btree;
            if (btree.TxnState() != (int)TransactionStatePublic.Write)
                continue;
            var cookieRc = btree.ReadSchemaCookie(out uint cookie);
            if (cookieRc != ResultCode.OK)
            {
                RollbackAttachedDatabases();
                return cookieRc;
            }
            database.CommittingSchemaCookie = cookie;
            writers.Add(btree);
        }

        ResultCode rc = ResultCode.OK;
        string? abandonedSuperJournal = null;
        try
        {
            if (writers.Count > 0)
                rc = MultiDatabaseCommit.Commit(_btree ?? writers[0], writers,
                    ReportCommittedCleanupFailure, out abandonedSuperJournal);
        }
        catch (PagerCrashInjectionException)
        {
            _simulatedCrashInCommit = true;
            throw;
        }
        if (rc != ResultCode.OK)
        {
            RollbackAttachedDatabases();
            if (abandonedSuperJournal != null && _btree != null)
                MultiDatabaseCommit.DeleteAbandonedSuperJournal(_btree, abandonedSuperJournal);
            return rc;
        }

        if (_btree != null && _btree.TxnState() == (int)TransactionStatePublic.Read)
            rc = _btree.Commit();
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (writers.Contains(database.Btree))
                database.ObservedSchemaCookie = database.CommittingSchemaCookie;
            EndAttachedReadTransaction(database);
            ReleaseAttachedWriter(database);
        }
        return rc;
    }

    internal void RollbackAttachedDatabases()
    {
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            try
            {
                BTree btree = database.Btree;
                if (btree.TxnState() != (int)TransactionStatePublic.None)
                    btree.Rollback((int)ResultCode.Abort, 0);
                btree.ReleaseIdleReadSnapshot();
            }
            finally
            {
                ReleaseAttachedWriter(database);
            }
        }
    }

    internal void EndAttachedAutocommitState()
    {
        if (InExplicitTransaction || _attachedDatabases.Count == 0 || _simulatedCrashInCommit)
            return;
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (database.Storage.Btree is not { } btree)
                continue;
            try
            {
                if (btree.TxnState() == (int)TransactionStatePublic.Write)
                    btree.Rollback((int)ResultCode.Abort, 0);
                EndAttachedReadTransaction(database);
            }
            finally
            {
                ReleaseAttachedWriter(database);
            }
        }
    }

    internal void EndAttachedReadTransactions()
    {
        if (InExplicitTransaction || _attachedDatabases.Count == 0)
            return;
        if (_btree?.TxnState() == (int)TransactionStatePublic.Write)
            return;
        foreach (AttachedDatabase database in _attachedDatabases)
            EndAttachedReadTransaction(database);
    }

    private static void EndAttachedReadTransaction(AttachedDatabase database)
    {
        BTree btree = database.Btree;
        if (btree.TxnState() == (int)TransactionStatePublic.Read)
            btree.Commit();
        btree.ReleaseIdleReadSnapshot();
    }

    private void ReportCommittedCleanupFailure(BTree btree, ResultCode rc)
    {
        string name = FindAttachedDatabase(btree)?.Name ?? "main";
        ReportDiagnostic(SatsaviDiagnosticKind.CleanupFailed,
            $"Journal cleanup of database {name} failed after the transaction committed: {rc}.",
            rc, operation: "commit-cleanup");
    }

    private void JoinAllAttachedForWrite()
    {
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            var rc = JoinAttachedTransaction(database, write: true);
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot begin transaction on database {database.Name}: {rc}.", rc);
        }
    }

    private void CloseAttachedDatabases(bool simulateCrash)
    {
        for (int i = _attachedDatabases.Count - 1; i >= 0; i--)
        {
            AttachedDatabase database = _attachedDatabases[i];
            try
            {
                if (simulateCrash)
                {
                    database.WriterLease = null;
                    database.Storage.SimulateCrashCloseForTests();
                }
                else
                {
                    ReleaseAttachedWriter(database);
                }
                database.Storage.Dispose();
            }
            catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
            {
                ReportSuppressedCleanupFailure(exception, "detach-on-close");
            }
        }
        _attachedDatabaseList?.Clear();
    }
}
