using System.Text;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private static readonly string[] s_journalModeNames =
    [
        "delete",
        "persist",
        "off",
        "truncate",
        "memory",
        "wal"
    ];

    private bool ExecuteClear(in VdbeOp op, Mem[] registers)
    {
        if (!TryResolveDatabaseBtree(op.P4.Z, write: true, out BTree? btree))
            return false;
        if (btree == null)
            return true;

        var clearResult = btree.ClearTable((uint)op.P1, out long deletedCount);
        if (clearResult != ResultCode.OK)
            return ReportTreeFailure(clearResult);
        ForgetTree((uint)op.P1);
        if (op.P3 == 0)
            return true;
        _v.NChange += deletedCount;
        if (op.P3 > 0)
            registers[op.P3].SetInt64(IntVal(registers[op.P3]) + deletedCount);
        return true;
    }

    private bool ExecuteDestroy(in VdbeOp op, Mem[] registers)
    {
        if (!TryResolveDatabaseBtree(op.P4.Z, write: true, out BTree? btree))
            return false;
        var dropResult = btree?.DropTable((uint)op.P1, out _) ?? ResultCode.OK;
        if (dropResult != ResultCode.OK)
            return ReportTreeFailure(dropResult);
        ForgetTree((uint)op.P1);
        registers[op.P2].SetInt64(0);
        return true;
    }

    private void ForgetTree(uint rootPage)
    {
        (_v.Db as SatsaviConnection)?.InvalidateRowidCache(rootPage);
        ClearRowidExistsCaches(rootPage);
    }

    private bool ReportTreeFailure(ResultCode result)
    {
        _v.Rc = (int)result;
        _v.ZErrMsg = result == ResultCode.Locked ? "database table is locked" : $"cannot release table pages: {result}";
        return false;
    }

    private void ExecuteCheckpoint(in VdbeOp op, Mem[] registers)
    {
        int logFrames = 0;
        int checkpointedFrames = 0;
        int busy = 0;
        if (_v.Btree != null)
        {
            var rc = _v.Btree.Checkpoint(op.P2, out logFrames, out checkpointedFrames);
            busy = rc == ResultCode.Busy ? 1 : 0;
        }

        if (op.P1 <= 0)
            return;

        registers[op.P1].SetInt64(busy);
        registers[op.P1 + 1].SetInt64(logFrames);
        registers[op.P1 + 2].SetInt64(checkpointedFrames);
    }

    private static SatsaviException JournalModeChangeFailure(ResultCode rc, bool leavingWal)
    {
        string message = rc switch
        {
            ResultCode.Busy => "database is locked",
            ResultCode.Error when leavingWal => "cannot change out of wal mode from within a transaction",
            _ => $"failed to set journal mode: {rc}",
        };
        return new SatsaviException(message, rc);
    }

    private void ExecuteJournalMode(in VdbeOp op, Mem[] registers)
    {
        int actualMode = _v.Btree?.GetJournalMode() ?? 0;
        if (op.P3 >= 0 && op.P3 < s_journalModeNames.Length && _v.Btree != null)
        {
            bool leavingWal = actualMode == (int)JournalMode.Wal && op.P3 != (int)JournalMode.Wal;
            var rc = _v.Btree.SetJournalMode(op.P3, out actualMode);
            if (rc != ResultCode.OK)
                throw JournalModeChangeFailure(rc, leavingWal);
        }

        string mode = actualMode >= 0 && actualMode < s_journalModeNames.Length
            ? s_journalModeNames[actualMode]
            : "delete";
        byte[] bytes = Encoding.UTF8.GetBytes(mode);
        registers[op.P2].SetString(bytes, bytes.Length);
    }
}
