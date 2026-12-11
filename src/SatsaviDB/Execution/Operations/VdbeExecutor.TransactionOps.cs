using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ExecuteTransaction(in VdbeOp op)
    {
        int stateBefore = _v.Btree?.TxnState() ?? (int)TransactionStatePublic.None;
        var rc = _v.Btree?.BeginTrans(op.P2, out _) ?? ResultCode.OK;
        if (rc == ResultCode.OK)
        {
            if (op.P1 == 0)
                BeginStatementScope(op.P2 != 0, stateBefore);
            return true;
        }

        SetExecutionError(rc, $"cannot begin transaction: {rc}");
        return false;
    }

    private bool ExecuteSavepoint(in VdbeOp op)
    {
        string? name = op.P4.Z;
        if (name == null || _v.Btree == null)
            return true;

        switch (op.P1)
        {
            case 0:
                _v.Btree.BeginSavepoint(name);
                return true;
            case 1:
                _v.Btree.ReleaseSavepoint(name);
                return true;
            case 2:
                var rc = _v.Btree.RollbackSavepoint(name);
                if (rc != ResultCode.OK)
                {
                    SetExecutionError(rc, $"cannot roll back savepoint: {rc}");
                    return false;
                }

                if (_v.Db is SatsaviConnection connection)
                    connection.ReloadIndexesAfterStorageRollback();
                return true;
            default:
                return true;
        }
    }

    private bool ExecuteAutoCommit(in VdbeOp op)
    {
        if (_v.Db is not SatsaviConnection connection)
            return true;

        if (op.P1 == 0)
        {
            if (connection.InExplicitTransaction)
            {
                SetExecutionError(ResultCode.Error, "cannot start a transaction within a transaction");
                return false;
            }

            connection.OnExplicitTransactionStarted();
            return true;
        }

        if (!connection.InExplicitTransaction)
        {
            string message = op.P2 == 1
                ? "cannot rollback - no transaction is active"
                : "cannot commit - no transaction is active";
            SetExecutionError(ResultCode.Error, message);
            return false;
        }

        try
        {
            if (op.P2 == 1)
                connection.RollbackTransactionDirect();
            else
                connection.CommitTransactionDirect();
            return true;
        }
        catch (SatsaviException exception)
        {
            _v.ZErrMsg = exception.Message;
            _v.Rc = exception.SatsaviExtendedErrorCode != 0
                ? exception.SatsaviExtendedErrorCode
                : exception.SatsaviErrorCode;
            _v.EVdbeState = VdbeState.Halt;
            return false;
        }
    }

    private void SetExecutionError(ResultCode resultCode, string message)
    {
        _v.ZErrMsg = message;
        _v.Rc = (int)resultCode;
        _v.EVdbeState = VdbeState.Halt;
    }
}
