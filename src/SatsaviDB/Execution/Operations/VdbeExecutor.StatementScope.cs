using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool _statementScopeOpen;
    private bool _statementJoinedWriteTransaction;
    private string? _statementSavepoint;
    private int _haltConstraintAction;

    private void BeginStatementScope(bool write, int transactionStateBefore)
    {
        if (_statementScopeOpen)
            return;
        _statementScopeOpen = true;
        _statementJoinedWriteTransaction = transactionStateBefore == (int)TransactionStatePublic.Write;
        if (!write || _v.SkipsStatementJournal || _v.Btree == null || _v.Db is not SatsaviConnection connection)
            return;
        if (!_statementJoinedWriteTransaction && !connection.InExplicitTransaction)
            return;

        string name = connection.PushStatementSavepoint();
        var rc = _v.Btree.BeginSavepoint(name);
        if (rc != ResultCode.OK)
        {
            connection.PopStatementSavepoint();
            throw new SatsaviException($"cannot open statement savepoint: {rc}", rc);
        }
        _statementSavepoint = name;
        connection.BeginAttachedSavepoint(name);
    }

    private bool OwnsAutocommitTransaction()
    {
        if (_v.NoAutoCommit || _statementJoinedWriteTransaction)
            return false;
        return _v.Db is not SatsaviConnection { InExplicitTransaction: true };
    }

    private void CompleteStatementScope()
    {
        if (!_statementScopeOpen)
            return;
        string? savepoint = _statementSavepoint;
        ClearStatementScope();
        if (savepoint == null)
            return;
        _v.Btree?.ReleaseSavepoint(savepoint);
        if (_v.Db is SatsaviConnection connection)
        {
            connection.ReleaseAttachedSavepoint(savepoint);
            connection.PopStatementSavepoint();
        }
    }

    private bool EndFailedStatementScope()
    {
        bool violatesForeignKey = false;
        int action = TakeFailureAction();
        if (action == ConstraintAction.Fail &&
            (!ForeignKeysHoldAtStatementEnd() || (OwnsAutocommitTransaction() && _v.Db is SatsaviConnection { IsRunningNestedStatement: false } owner && !owner.DeferredForeignKeysHold())))
        {
            ReportForeignKeyFailure();
            violatesForeignKey = true;
            action = ConstraintAction.Abort;
        }
        ForgetForeignKeysOfFailedStatement();
        if (action == ConstraintAction.Fail)
            KeepFailedStatementChanges();
        else if (action == ConstraintAction.Rollback)
            RollbackTransactionAfterConstraint();
        else
            AbortStatementScope(_v.Rc);
        PublishRowChanges(action == ConstraintAction.Fail ? _v.NChange : 0);
        return violatesForeignKey;
    }

    private int TakeFailureAction()
    {
        int action = _haltConstraintAction;
        _haltConstraintAction = ConstraintAction.Abort;
        if (_v.Db is not SatsaviConnection connection)
            return action;
        if (action == ConstraintAction.Abort)
            action = connection.PendingConstraintAction;

        bool nested = connection.IsRunningNestedStatement;
        connection.PendingConstraintAction = nested ? action : ConstraintAction.Abort;
        return nested && action == ConstraintAction.Rollback ? ConstraintAction.Abort : action;
    }

    private bool EndStatementScopeAfterException()
    {
        if (_v.Db is SatsaviConnection { PendingConstraintAction: not ConstraintAction.Abort })
            return EndFailedStatementScope();

        ForgetForeignKeysOfFailedStatement();
        AbortStatementScopeAfterException();
        PublishRowChanges(0);
        return false;
    }

    private void ForgetForeignKeysOfFailedStatement()
    {
        if (_v.Db is SatsaviConnection { IsRunningNestedStatement: false } connection)
            connection.ForgetStatementForeignKeys();
    }

    private void KeepFailedStatementChanges()
    {
        bool ownsTransaction = OwnsAutocommitTransaction();
        CompleteStatementScope();
        if (!ownsTransaction || _v.Btree == null || _v.Btree.TxnState() != (int)TransactionStatePublic.Write)
            return;
        CloseBtreeCursorsBeforeRollback();
        var connection = _v.Db as SatsaviConnection;
        var rc = connection?.CommitDatabases() ?? _v.Btree.Commit();
        if (rc == ResultCode.OK)
            return;
        _v.Btree.Rollback((int)rc, 0);
        connection?.ReloadIndexesAfterStorageRollback();
    }

    private void RollbackTransactionAfterConstraint()
    {
        if (_v.Db is not SatsaviConnection { InExplicitTransaction: true } connection)
        {
            AbortStatementScope(_v.Rc);
            return;
        }

        if (_statementSavepoint != null)
            connection.PopStatementSavepoint();
        ClearStatementScope();
        CloseBtreeCursorsBeforeRollback();
        connection.RollbackTransactionDirect();
    }

    private void AbortStatementScope(int resultCode)
    {
        string? savepoint = _statementSavepoint;
        bool scopeOpen = _statementScopeOpen;
        bool ownsTransaction = OwnsAutocommitTransaction();
        ClearStatementScope();
        var connection = _v.Db as SatsaviConnection;
        CloseBtreeCursorsBeforeRollback();

        if (savepoint != null)
        {
            var rc = _v.Btree?.RollbackSavepoint(savepoint) ?? ResultCode.OK;
            if (rc == ResultCode.OK && connection != null)
                rc = connection.RollbackAttachedSavepoint(savepoint);
            _v.Btree?.ReleaseSavepoint(savepoint);
            connection?.ReleaseAttachedSavepoint(savepoint);
            connection?.PopStatementSavepoint();
            if (rc != ResultCode.OK)
                throw new SatsaviException($"cannot roll back statement: {rc}", rc);
            connection?.ReloadIndexesAfterStorageRollback();
            return;
        }

        if (!ownsTransaction || (!scopeOpen && connection?.InExplicitTransaction == true))
            return;
        connection?.RollbackAttachedDatabases();
        if (_v.Btree == null || _v.Btree.TxnState() == (int)TransactionStatePublic.None)
            return;
        bool wroteData = _v.Btree.TxnState() == (int)TransactionStatePublic.Write;
        _v.Btree.Rollback(resultCode, 0);
        if (wroteData)
            connection?.ReloadIndexesAfterStorageRollback();
        else
            connection?.MarkVirtualTablesStale();
    }

    private void CloseBtreeCursorsBeforeRollback()
    {
        var cursors = _v.ApCsr;
        for (int i = 0; i < cursors.Length; i++)
        {
            var cursor = cursors[i];
            if (cursor?.PBtCursor == null)
                continue;
            cursor.CloseBtreeCursor(_v.CursorPool);
            InvalidateCursorRowCache(cursor);
        }
    }

    private void ClearStatementScope()
    {
        _statementScopeOpen = false;
        _statementJoinedWriteTransaction = false;
        _statementSavepoint = null;
    }

    private void AbortStatementScopeAfterException()
    {
        try
        {
            AbortStatementScope((int)ResultCode.Abort);
        }
        catch (Exception cleanup) when (!SatsaviErrorHandling.IsCritical(cleanup))
        {
            (_v.Db as SatsaviConnection)?.ReportSuppressedCleanupFailure(cleanup, "statement-rollback");
        }
    }
}
