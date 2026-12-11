using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure;
using SatsaviDB.Storage;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    /// <summary>
    /// Creates command.
    /// </summary>
    public SatsaviCommand CreateCommand()
    {
        EnsureOpen();
        var cmd = SatsaviCommandPool.Rent();
        cmd.Connection = this;
        return cmd;
    }

    /// <summary>
    /// Creates command.
    /// </summary>
    public SatsaviCommand CreateCommand(string sql)
    {
        EnsureOpen();
        ArgumentNullException.ThrowIfNull(sql);
        var cmd = SatsaviCommandPool.Rent();
        cmd.CommandText = sql;
        cmd.Connection = this;
        return cmd;
    }

    /// <summary>
    /// Performs the begin transaction operation.
    /// </summary>
    /// <remarks>The returned transaction is owned by this connection; only one may be active.</remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="level"/> is not supported.</exception>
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

        try
        {
            _transactionContext?.BeginCommit();
            if (DeferredFkViolations > 0)
            {
                DeferredFkViolations = 0;
                throw CompleteFailedCommit(new SatsaviException(
                    "FOREIGN KEY constraint failed",
                    (int)ResultCode.Constraint,
                    ExtendedResultCode.ConstraintForeignKey));
            }

            var rc = _btree?.Commit() ?? ResultCode.OK;
            if (rc == ResultCode.OK)
            {
                AutoCheckpointWalIfNeeded();
                DeferredFkViolations = 0;
                _transactionContext?.ClearIndexUndo();
                _transactionContext?.MarkCommitted();
                return;
            }

            DeferredFkViolations = 0;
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
            DeferredFkViolations = 0;
            ResultCode rc = _btree?.Rollback(0, 0) ?? ResultCode.OK;
            if (rc != ResultCode.OK)
            {
                _transactionContext?.MarkFailed();
                var failure = CreateStorageException(
                    $"Cannot roll back transaction: {rc}.", rc, "rollback");
                MarkConnectionPoisoned(failure, "rollback");
                throw failure;
            }
            RollbackIndexChanges();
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

    private void RollbackIndexChanges()
    {
        _transactionContext?.RollbackIndexChanges();
        MarkFtsIndexesStale();
    }

    private SatsaviException CompleteFailedCommit(SatsaviException commitFailure)
    {
        ResultCode rollbackRc;
        try
        {
            rollbackRc = _btree?.Rollback(0, 0) ?? ResultCode.OK;
            if (rollbackRc == ResultCode.OK)
                RollbackIndexChanges();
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
