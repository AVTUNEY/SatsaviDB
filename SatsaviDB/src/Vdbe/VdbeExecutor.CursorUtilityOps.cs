using SatsaviDB.Storage;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
{
    private void ExecuteSeekHit(in VdbeOp op)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor == null)
            return;

        if (cursor.SeekHit < (ushort)op.P2)
            cursor.SeekHit = (ushort)op.P2;
        else if (cursor.SeekHit > (ushort)op.P3)
            cursor.SeekHit = (ushort)op.P3;
    }

    private void ExecuteSeekEnd(in VdbeOp op)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor == null)
            return;

        cursor.SeekResult = -1;
        if (cursor.PBtCursor == null || cursor.PBtCursor.EState == CursorState.Valid)
            return;

        cursor.PBtCursor.Last(out int result);
        cursor.NullRow = result != 0;
        cursor.DeferredMoveto = false;
    }

    private bool ShouldJumpIfNotOpen(in VdbeOp op)
    {
        var cursor = _v.Cursor(op.P1);
        return cursor == null || cursor.NullRow;
    }

    private bool HasSeekHope(in VdbeOp op)
    {
        var cursor = _v.Cursor(op.P1);
        return cursor != null && cursor.SeekHit >= (ushort)op.P4.I;
    }

    private bool ShouldJumpIfEmpty(in VdbeOp op)
    {
        var cursor = _v.Cursor(op.P1);
        return cursor == null || cursor.NullRow;
    }

    private void ExecuteRowCell(in VdbeOp op)
    {
        var source = _v.Cursor(op.P2);
        var destination = _v.Cursor(op.P1);
        if (source != null && destination != null)
            destination.ARow = source.ARow;
    }

    private void ExecuteRowData(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor == null || cursor.NullRow)
        {
            registers[op.P2].SetNull();
            return;
        }

        if (cursor.ARow != null)
        {
            registers[op.P2].SetBlobSpan(cursor.ARow.AsSpan());
            return;
        }

        if (cursor.ECurType == CursorType.Pseudo && cursor.PseudoReg > 0)
        {
            ref var source = ref registers[cursor.PseudoReg];
            if ((source.Flags & MemFlags.Blob) != 0 && source.Z != null)
            {
                registers[op.P2].SetBlobSpan(source.Z.AsSpan(0, source.N));
                return;
            }
        }

        registers[op.P2].SetNull();
    }

    private void ExecuteOffset(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor?.AOffset == null || op.P2 >= cursor.NField)
        {
            registers[op.P3].SetNull();
            return;
        }

        registers[op.P3].SetInt64(cursor.AOffset[op.P2]);
    }
}
