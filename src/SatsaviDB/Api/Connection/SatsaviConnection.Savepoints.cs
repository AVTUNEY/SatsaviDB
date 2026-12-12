namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    internal void OpenUserSavepoint(string name)
    {
        bool startsTransaction = !InExplicitTransaction;
        if (startsTransaction)
            BeginTransactionDirect(TransactionIsolationLevel.Deferred);
        TransactionContext context = _transactionContext!;
        string storageName = StorageSavepointName(context.SavepointCount);
        ResultCode rc = _btree?.BeginSavepoint(storageName) ?? ResultCode.OK;
        if (rc != ResultCode.OK)
        {
            if (startsTransaction)
                RollbackTransactionDirect();
            throw new SatsaviException($"cannot open savepoint: {rc}", rc);
        }
        BeginAttachedSavepoint(storageName);
        if (startsTransaction)
            context.StartedBySavepoint = true;
        context.PushSavepoint(name);
    }

    internal void ReleaseUserSavepoint(string name)
    {
        TransactionContext context = UserSavepointContext(name, out int index);
        if (index == 0 && context.StartedBySavepoint)
        {
            CommitTransactionDirect();
            return;
        }
        string storageName = StorageSavepointName(index);
        _btree?.ReleaseSavepoint(storageName);
        ReleaseAttachedSavepoint(storageName);
        context.TruncateSavepoints(index);
    }

    internal void RollbackToUserSavepoint(string name)
    {
        TransactionContext context = UserSavepointContext(name, out int index);
        string storageName = StorageSavepointName(index);
        ResultCode rc = _btree?.RollbackSavepoint(storageName) ?? ResultCode.OK;
        if (rc == ResultCode.OK)
            rc = RollbackAttachedSavepoint(storageName);
        if (rc != ResultCode.OK)
            throw new SatsaviException($"cannot roll back savepoint: {rc}", rc);
        ReloadIndexesAfterStorageRollback();
        context.TruncateSavepoints(index + 1);
    }

    private static string StorageSavepointName(int depth)
        => "\u0002sp" + depth.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private TransactionContext UserSavepointContext(string name, out int index)
    {
        TransactionContext? context = InExplicitTransaction ? _transactionContext : null;
        index = context?.FindSavepoint(name) ?? -1;
        if (index < 0)
            throw new SatsaviException($"no such savepoint: {name}", ResultCode.Error);
        return context!;
    }
}
