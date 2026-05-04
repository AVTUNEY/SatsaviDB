using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SatsaviDB.IO;
using SatsaviDB.Types;

namespace SatsaviDB.Storage;

internal sealed partial class BTree
{
    public ResultCode BeginTrans(int wrflag, out int pSchemaVersion)
    {
        pSchemaVersion = 0;
        var bt = Bt!;

        if (InTrans == TransactionState.Write ||
            (InTrans == TransactionState.Read && wrflag == 0))
            return ResultCode.OK;

        if ((bt.BtsFlags & BtSharedFlags.ReadOnly) != 0 && wrflag != 0)
            return ResultCode.ReadOnly;

        ResultCode rc;
        if (bt.InTransaction == TransactionState.None)
        {
            rc = bt.Pager!.SharedLock();
            if (rc != ResultCode.OK) return rc;
        }

        if (wrflag != 0 && bt.InTransaction != TransactionState.Write)
        {
            rc = bt.Pager!.Begin(exclusive: wrflag > 1);
            if (rc != ResultCode.OK) return rc;
            bt.InTransaction = TransactionState.Write;
        }
        else if (bt.InTransaction == TransactionState.None)
        {
            bt.InTransaction = TransactionState.Read;
        }

        InTrans = wrflag != 0 ? TransactionState.Write : TransactionState.Read;
        bt.NTransaction++;

        if (bt.Page1 == null)
        {
            rc = LockBtree();
            if (rc != ResultCode.OK) return rc;
        }

        if (wrflag != 0 && bt.NPage == 0)
        {
            rc = InitDatabasePage();
            if (rc != ResultCode.OK) return rc;
        }

        if (bt.Page1?.Data != null)
            pSchemaVersion = (int)BinaryPrimitives.ReadUInt32BigEndian(
                bt.Page1.Data.AsSpan(DbHeader.SchemaCookieOffset));

        return ResultCode.OK;
    }

    public ResultCode CommitPhaseOne(string? superJournal)
        => Bt?.Pager?.CommitPhaseOne(superJournal, noSync: false) ?? ResultCode.OK;

    public ResultCode CommitPhaseTwo(int cleanup)
    {
        var bt = Bt!;
        var rc = bt.Pager?.CommitPhaseTwo() ?? ResultCode.OK;
        if (rc != ResultCode.OK) return rc;

        bt.InTransaction = TransactionState.None;
        bt.NTransaction -= (InTrans != TransactionState.None) ? 1 : 0;
        InTrans = TransactionState.None;
        bt.HasContent = null;
        return ResultCode.OK;
    }

    public ResultCode Commit()
    {
        var rc = CommitPhaseOne(null);
        if (rc == ResultCode.OK) rc = CommitPhaseTwo(0);
        return rc;
    }

    public ResultCode Rollback(int tripCode, int writeOnly)
    {
        var bt = Bt!;
        var rc = bt.Pager?.Rollback() ?? ResultCode.OK;
        bt.InTransaction = TransactionState.None;
        bt.NTransaction = 0;
        InTrans = TransactionState.None;
        TripAllCursors(tripCode, writeOnly != 0);
        return rc;
    }

    public ResultCode BeginStmt(int iStatement) => Bt?.Pager?.OpenSavepoint(iStatement) ?? ResultCode.OK;

    public int TxnState()
    {
        return InTrans switch
        {
            TransactionState.Write => (int)TransactionStatePublic.Write,
            TransactionState.Read => (int)TransactionStatePublic.Read,
            _ => (int)TransactionStatePublic.None,
        };
    }

    public bool IsInBackup => NBackup > 0;

    public ResultCode Savepoint(SavepointOp op, int iSavepoint)
        => Bt?.Pager?.Savepoint(op, iSavepoint) ?? ResultCode.OK;

    public ResultCode BeginSavepoint(string name)
        => Bt?.Pager?.BeginNamedSavepoint(name) ?? ResultCode.OK;

    public ResultCode RollbackSavepoint(string name)
        => Bt?.Pager?.RollbackNamedSavepoint(name) ?? ResultCode.OK;

    public ResultCode ReleaseSavepoint(string name)
        => Bt?.Pager?.ReleaseNamedSavepoint(name) ?? ResultCode.OK;

    public ResultCode Checkpoint(int mode, out int nLog, out int nCkpt)
    {
        nLog = nCkpt = 0;
        if (Bt?.Pager == null) return ResultCode.OK;
        return Bt.Pager.Checkpoint(mode, out nLog, out nCkpt);
    }
}
