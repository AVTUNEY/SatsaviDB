using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure;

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
            throw new SatsaviException($"Cannot begin transaction: {rc}.", rc);

        OnExplicitTransactionStarted(level);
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
                _btree?.Rollback(0, 0);
                RollbackIndexChanges();
                _transactionContext?.MarkFailed();
                throw new SatsaviException("FOREIGN KEY constraint failed",
                    (int)ResultCode.Constraint,
                    ExtendedResultCode.ConstraintForeignKey);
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
            _btree?.Rollback(0, 0);
            RollbackIndexChanges();
            _transactionContext?.MarkFailed();
            throw new SatsaviException($"Cannot commit transaction: {rc}.", rc);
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

        try
        {
            _transactionContext?.BeginRollback();
            DeferredFkViolations = 0;
            _btree?.Rollback(0, 0);
            RollbackIndexChanges();
            _transactionContext?.MarkRolledBack();
        }
        finally
        {
            OnExplicitTransactionEnded();
            ReleaseWriterOwnership();
        }
    }

    internal void RecordIndexInsert(IndexInfo index, IndexEntry entry)
        => _transactionContext?.RecordInsert(index, entry);

    internal void RecordIndexDelete(IndexInfo index, IndexEntry entry)
        => _transactionContext?.RecordDelete(index, entry);

    private void RollbackIndexChanges()
        => _transactionContext?.RollbackIndexChanges();
}
