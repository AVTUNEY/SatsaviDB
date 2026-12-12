using SatsaviDB.Compiler;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private enum IndexConstraintOutcome : byte
    {
        Continue,
        Jump,
        Error
    }

    private IndexConstraintOutcome ExecuteNoConflict(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor?.IndexData == null)
            return IndexConstraintOutcome.Jump;

        int columnCount = op.P4.I > 0 ? op.P4.I : 1;
        var keys = FillSearchKeyBuf(registers, op.P3, columnCount);
        for (int i = 0; i < columnCount; i++)
        {
            if ((keys[i].Flags & MemFlags.Null) != 0)
                return IndexConstraintOutcome.Jump;
        }

        if (UsesNativePersistentIndex(cursor))
        {
            var rc = PersistentIndexStore.HasPrefixConflict(
                cursor.PBtCursor!,
                cursor.IndexData,
                registers.AsSpan(op.P3, columnCount),
                long.MinValue,
                out bool hasConflict);
            if (rc != ResultCode.OK)
            {
                _v.ZErrMsg = $"persistent index conflict probe failed: {rc}";
                _v.Rc = (int)rc;
                _v.EVdbeState = VdbeState.Halt;
                return IndexConstraintOutcome.Error;
            }

            return hasConflict
                ? IndexConstraintOutcome.Continue
                : IndexConstraintOutcome.Jump;
        }

        int position = cursor.IndexData.FindFirstGE(keys, columnCount);
        bool conflict = position < cursor.IndexData.Entries.Count &&
                        cursor.IndexData.CompareKeys(
                            cursor.IndexData.Entries[position].Keys,
                            keys,
                            columnCount) == 0;
        return conflict
            ? IndexConstraintOutcome.Continue
            : IndexConstraintOutcome.Jump;
    }
}
