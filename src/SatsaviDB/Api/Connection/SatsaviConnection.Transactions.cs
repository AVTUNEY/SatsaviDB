using SatsaviDB.Compiler;
using SatsaviDB.Storage;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    public SatsaviCommand CreateCommand()
    {
        EnsureOpen();
        return new SatsaviCommand { Connection = this };
    }

    public SatsaviCommand CreateCommand(string sql)
    {
        EnsureOpen();
        ArgumentNullException.ThrowIfNull(sql);
        return new SatsaviCommand(sql, this);
    }

    public SatsaviTransaction BeginTransaction(
        TransactionIsolationLevel level = TransactionIsolationLevel.Deferred)
    {
        EnsureOpen();
        if ((uint)level > (uint)TransactionIsolationLevel.Exclusive)
            throw new ArgumentOutOfRangeException(
                nameof(level), level, "Unsupported transaction isolation level.");
        SatsaviApiGuard.ThrowIfTransactionAlreadyActive(
            InExplicitTransaction || _currentTransaction?.IsActive == true);

        BeginTransactionDirect(level);
        _currentTransaction = new SatsaviTransaction(this, level);
        return _currentTransaction;
    }

    internal void ClearTransaction() => _currentTransaction = null;

    internal void OnExplicitTransactionStarted(
        TransactionIsolationLevel level = TransactionIsolationLevel.Deferred)
    {
        _transactionContext = new TransactionContext(
            level, _btree?.WalSnapshotVersion ?? 0);
        InExplicitTransaction = true;
    }

    internal void OnExplicitTransactionEnded()
    {
        _schemaChangedInTransaction = false;
        InExplicitTransaction = false;
        _transactionContext = null;
        _currentTransaction?.CompleteExternally();
        _currentTransaction = null;
    }

    internal void BeginTransactionDirect(TransactionIsolationLevel level)
    {
        EnsureOpen();
        SatsaviApiGuard.ThrowIfTransactionAlreadyActive(
            InExplicitTransaction || _currentTransaction?.IsActive == true);

        int wrflag = level switch
        {
            TransactionIsolationLevel.Immediate => 1,
            TransactionIsolationLevel.Exclusive => 2,
            _ => 0,
        };

        if (wrflag != 0)
            RetainWriterGate();

        var rc = _btree?.BeginTrans(wrflag, out _) ?? ResultCode.OK;
        if (rc != ResultCode.OK)
        {
            _btree?.ReleaseIdleReadSnapshot();
            ReleaseWriterOwnership();
            throw new SatsaviException($"Cannot begin transaction: {rc}.", rc);
        }

        OnExplicitTransactionStarted(level);
        try
        {
            SynchronizeExplicitTransactionSnapshot();
            if (wrflag != 0)
                JoinAllAttachedForWrite();
        }
        catch (SatsaviException)
        {
            AbandonExplicitTransactionStart();
            throw;
        }
    }

    private void AbandonExplicitTransactionStart()
    {
        try
        {
            RollbackTransactionDirect();
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            ReportSuppressedCleanupFailure(exception, "transaction-begin-rollback");
        }
    }

    internal void CommitTransactionDirect()
    {
        EnsureOpen();
        SatsaviApiGuard.ThrowIfNoActiveTransaction(
            InExplicitTransaction || _currentTransaction?.IsActive == true);
        if (!DeferredForeignKeysHold())
        {
            throw new SatsaviException(
                "FOREIGN KEY constraint failed",
                (int)ResultCode.Constraint,
                ExtendedResultCode.ConstraintForeignKey);
        }

        try
        {
            _transactionContext?.BeginCommit();
            var rc = CommitDatabases();
            if (rc == ResultCode.OK)
            {
                AutoCheckpointWalIfNeeded();
                _deferredForeignKeys.Clear();
                _transactionContext?.ClearIndexUndo();
                _transactionContext?.MarkCommitted();
                return;
            }

            _deferredForeignKeys.Clear();
            throw CompleteFailedCommit(CreateStorageException(
                $"Cannot commit transaction: {rc}.", rc, "commit"));
        }
        catch (SatsaviException)
        {
            throw;
        }
        catch (PagerCrashInjectionException)
        {
            throw;
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            _transactionContext?.MarkFailed();
            var wrapped = CreateStorageException(
                "An unexpected failure occurred while committing the transaction.",
                ResultCode.IoErr, "commit", exception);
            MarkConnectionPoisoned(wrapped, "commit");
            throw wrapped;
        }
        finally
        {
            OnExplicitTransactionEnded();
            ReleaseWriterOwnership();
        }
    }

    internal void RollbackTransactionDirect()
    {
        EnsureOpen();
        SatsaviApiGuard.ThrowIfNoActiveTransaction(
            InExplicitTransaction || _currentTransaction?.IsActive == true);

        bool restoreSchema = false;
        try
        {
            _transactionContext?.BeginRollback();
            _deferredForeignKeys.Clear();
            bool wroteStorage = HasOpenWriteTransaction();
            RollbackAttachedDatabases();
            ResultCode rc = _btree?.Rollback(0, 0) ?? ResultCode.OK;
            if (rc != ResultCode.OK)
            {
                _transactionContext?.MarkFailed();
                var failure = CreateStorageException(
                    $"Cannot roll back transaction: {rc}.", rc, "rollback");
                MarkConnectionPoisoned(failure, "rollback");
                throw failure;
            }
            RollbackIndexChanges(wroteStorage);
            _transactionContext?.MarkRolledBack();
            restoreSchema = _schemaChangedInTransaction;
        }
        catch (SatsaviException)
        {
            throw;
        }
        catch (PagerCrashInjectionException)
        {
            throw;
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            _transactionContext?.MarkFailed();
            var wrapped = CreateStorageException(
                "An unexpected failure occurred while rolling back the transaction.",
                ResultCode.IoErr, "rollback", exception);
            MarkConnectionPoisoned(wrapped, "rollback");
            throw wrapped;
        }
        finally
        {
            OnExplicitTransactionEnded();
            ReleaseWriterOwnership();
        }

        if (restoreSchema)
            RestoreSchemaAfterFailedDdl();
    }

    internal void RecordIndexInsert(IndexInfo index, IndexEntry entry)
        => _transactionContext?.RecordInsert(index, entry);

    internal void RecordIndexDelete(IndexInfo index, IndexEntry entry)
        => _transactionContext?.RecordDelete(index, entry);

    private bool HasOpenWriteTransaction()
    {
        if (_btree?.TxnState() == (int)TransactionStatePublic.Write)
            return true;
        foreach (AttachedDatabase database in _attachedDatabases)
        {
            if (database.Storage.Btree?.TxnState() == (int)TransactionStatePublic.Write)
                return true;
        }
        return false;
    }

    private void RollbackIndexChanges(bool wroteStorage)
    {
        _nextRowidCache.Clear();
        _transactionContext?.RollbackIndexChanges();
        MarkVirtualTablesStale();
        if (wroteStorage)
            DiscardLoadedIndexes();
    }

    private void DiscardLoadedIndexes()
    {
        foreach (IndexInfo index in Schema.AllIndexes())
        {
            if (index.RootPage > 0)
                index.MarkStorageStale();
        }
    }

    private SatsaviException CompleteFailedCommit(SatsaviException commitFailure)
    {
        ResultCode rollbackRc;
        try
        {
            RollbackAttachedDatabases();
            rollbackRc = _btree?.Rollback(0, 0) ?? ResultCode.OK;
            if (rollbackRc == ResultCode.OK)
                RollbackIndexChanges(wroteStorage: true);
        }
        catch (PagerCrashInjectionException)
        {
            throw;
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            var ambiguous = new SatsaviException(
                "The commit failed and the automatic rollback also threw an exception. The connection is unusable.",
                (int)ResultCode.Abort, ExtendedResultCode.AbortRollback,
                exception, "commit-rollback", _openedDataSource,
                _openedVfs?.GetLastError() ?? 0);
            _transactionContext?.MarkFailed();
            MarkConnectionPoisoned(ambiguous, "commit-rollback");
            return ambiguous;
        }

        _transactionContext?.MarkFailed();
        if (rollbackRc == ResultCode.OK)
            return commitFailure;

        var rollbackFailure = new SatsaviException(
            $"The commit failed and automatic rollback returned {rollbackRc}. The connection is unusable.",
            (int)ResultCode.Abort, ExtendedResultCode.AbortRollback,
            commitFailure, "commit-rollback", _openedDataSource,
            _openedVfs?.GetLastError() ?? 0);
        MarkConnectionPoisoned(rollbackFailure, "commit-rollback");
        return rollbackFailure;
    }

    private SatsaviException CreateStorageException(string message, ResultCode code,
        string operation, Exception? innerException = null)
        => new(message, (int)code, 0, innerException, operation,
            _openedDataSource, _openedVfs?.GetLastError() ?? 0);

    private void MarkConnectionPoisoned(SatsaviException failure, string operation)
    {
        Interlocked.CompareExchange(ref _poisonCause, failure, null);
        ReportDiagnostic(SatsaviDiagnosticKind.OperationFailed, failure.Message,
            failure.ResultCode, failure.SatsaviExtendedErrorCode, operation);
        ReportDiagnostic(SatsaviDiagnosticKind.ConnectionPoisoned,
            "The connection must be disposed and reopened.", ResultCode.Abort,
            ExtendedResultCode.AbortRollback, operation);
    }

    internal void ReportSuppressedCleanupFailure(Exception exception, string operation)
    {
        ResultCode code = exception is SatsaviException satsavi
            ? satsavi.ResultCode
            : ResultCode.IoErr;
        int extended = exception is SatsaviException detailed
            ? detailed.SatsaviExtendedErrorCode
            : 0;
        ReportDiagnostic(SatsaviDiagnosticKind.CleanupFailed, exception.Message,
            code, extended, operation);
    }
}
