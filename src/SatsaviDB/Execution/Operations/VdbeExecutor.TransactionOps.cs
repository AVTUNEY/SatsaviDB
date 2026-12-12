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
            return JoinReferencedAttachedDatabases();
        }

        SetExecutionError(rc, $"cannot begin transaction: {rc}");
        return false;
    }

    private bool JoinReferencedAttachedDatabases()
    {
        if (_v.Db is not SatsaviConnection { HasAttachedDatabases: true } connection)
            return true;
        IReadOnlyList<AttachedDatabase> databases = connection.AttachedDatabases;
        Span<byte> access = stackalloc byte[databases.Count];
        var ops = _v.AOp;
        Dictionary<int, AttachedDatabase>? indexCursors = null;
        for (int i = 0; i < _v.NOp; i++)
        {
            ref readonly VdbeOp candidate = ref ops[i];
            bool write;
            AttachedDatabase? database;
            if (candidate.Opcode is Opcode.IdxInsert or Opcode.IdxDelete)
            {
                if (indexCursors == null || !indexCursors.TryGetValue(candidate.P1, out database))
                    continue;
                write = true;
            }
            else if (!TryGetAttachedReference(connection, in candidate, out database, out write))
            {
                continue;
            }
            if (candidate.Opcode == Opcode.OpenIndex)
                (indexCursors ??= new Dictionary<int, AttachedDatabase>())[candidate.P1] = database!;
            for (int d = 0; d < databases.Count; d++)
            {
                if (ReferenceEquals(databases[d], database))
                    access[d] = (byte)Math.Max(access[d], write ? 2 : 1);
            }
        }
        for (int d = 0; d < databases.Count; d++)
        {
            if (access[d] != 0 && !JoinAttachedDatabase(connection, databases[d], access[d] == 2))
                return false;
        }
        return true;
    }

    private static bool TryGetAttachedReference(SatsaviConnection connection, in VdbeOp op,
        out AttachedDatabase? database, out bool write)
    {
        database = null;
        write = false;
        switch (op.Opcode)
        {
            case Opcode.OpenRead:
            case Opcode.OpenWrite:
                write = op.Opcode == Opcode.OpenWrite;
                database = AttachedDatabaseOfQualifiedName(connection, op.P4.Z);
                break;
            case Opcode.CreateBtree:
                write = true;
                database = AttachedDatabaseOfQualifiedName(connection, op.P4.Z);
                break;
            case Opcode.OpenIndex:
            case Opcode.ReopenIdx:
                database = AttachedDatabaseOfQualifiedName(connection, op.P4.Z);
                break;
            case Opcode.ReadCookie:
            case Opcode.SetCookie:
            case Opcode.Destroy:
            case Opcode.Clear:
                write = op.Opcode != Opcode.ReadCookie;
                database = op.P4.Z == null ? null : connection.FindAttachedDatabase(op.P4.Z);
                break;
        }
        return database != null;
    }

    private static AttachedDatabase? AttachedDatabaseOfQualifiedName(SatsaviConnection connection, string? name)
    {
        if (name == null)
            return null;
        int dot = name.IndexOf('.');
        return dot > 0 ? connection.FindAttachedDatabase(name[..dot]) : null;
    }

    private bool JoinAttachedDatabase(SatsaviConnection connection, AttachedDatabase database, bool write)
    {
        ResultCode rc;
        try
        {
            rc = connection.JoinAttachedTransaction(database, write);
        }
        catch (SatsaviException exception)
        {
            _v.ZErrMsg = exception.Message;
            _v.Rc = exception.SatsaviErrorCode;
            _v.EVdbeState = VdbeState.Halt;
            return false;
        }
        if (rc == ResultCode.OK)
            return true;
        SetExecutionError(rc, rc == ResultCode.Schema
            ? "database schema has changed"
            : $"cannot begin transaction on database {database.Name}: {rc}");
        return false;
    }

    private bool ExecuteSavepoint(in VdbeOp op)
    {
        string? name = op.P4.Z;
        if (name == null || _v.Btree == null)
            return true;

        var attachedConnection = _v.Db as SatsaviConnection;
        switch (op.P1)
        {
            case 0:
                _v.Btree.BeginSavepoint(name);
                attachedConnection?.BeginAttachedSavepoint(name);
                return true;
            case 1:
                _v.Btree.ReleaseSavepoint(name);
                attachedConnection?.ReleaseAttachedSavepoint(name);
                return true;
            case 2:
                var rc = _v.Btree.RollbackSavepoint(name);
                if (rc == ResultCode.OK && attachedConnection != null)
                    rc = attachedConnection.RollbackAttachedSavepoint(name);
                if (rc != ResultCode.OK)
                {
                    SetExecutionError(rc, $"cannot roll back savepoint: {rc}");
                    return false;
                }

                attachedConnection?.ReloadIndexesAfterStorageRollback();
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
