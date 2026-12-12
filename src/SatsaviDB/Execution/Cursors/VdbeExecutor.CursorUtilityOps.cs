using System.Runtime.CompilerServices;
using SatsaviDB.Compiler;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvalidateCursorRowCache(VdbeCursor cursor)
    {
        cursor.ARow = null;
        cursor.CacheStatus = uint.MaxValue;
        cursor.HasCachedPayloadRowid = false;
        cursor.HasPersistentIndexEntry = false;
        cursor.HasPersistentIndexRowid = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UsesNativePersistentIndex(VdbeCursor? cursor)
        => cursor != null && !cursor.UseMaterializedIndex &&
           PersistentIndexStore.CanUseNativeCursor(cursor.PBtCursor, cursor.IndexData);

    private static bool TryGetPersistentIndexEntry(VdbeCursor cursor, out IndexEntry entry)
    {
        entry = default;
        if (cursor.HasPersistentIndexEntry)
        {
            entry = cursor.PersistentIndexEntry;
            return true;
        }

        var reusableKeys = cursor.PersistentIndexEntry.Keys;
        if (cursor.PBtCursor == null || cursor.IndexData == null || cursor.NullRow ||
            PersistentIndexStore.ReadCurrent(cursor.PBtCursor, cursor.IndexData, out entry,
                reusableKeys) != ResultCode.OK)
        {
            return false;
        }

        cursor.PersistentIndexEntry = entry;
        cursor.HasPersistentIndexEntry = true;
        return true;
    }

    private bool AdvancePersistentIndex(VdbeCursor cursor)
    {
        if (cursor.PBtCursor == null || cursor.NullRow)
            return false;

        var resultCode = cursor.PBtCursor.Next(0);
        if (resultCode != ResultCode.OK || cursor.PBtCursor.Eof())
        {
            cursor.NullRow = true;
            cursor.HasPersistentIndexEntry = false;
            return false;
        }

        cursor.NullRow = false;
        InvalidateCursorRowCache(cursor);
        _v.CacheCtr++;
        return true;
    }

    private bool EnsureCurrentRowPayload(VdbeCursor cursor)
    {
        if (cursor.ARow != null && cursor.HoldsCurrentRow(_v.CacheCtr))
            return true;
        if (cursor.PBtCursor == null)
            return false;

        uint payloadSize = cursor.PBtCursor.PayloadSize();
        if (payloadSize == 0 || payloadSize > int.MaxValue)
            return false;

        int requiredSize = (int)payloadSize;
        if (cursor.ARowBuf == null || cursor.ARowBuf.Length < requiredSize)
            cursor.ARowBuf = new byte[Math.Max(requiredSize, 64)];
        if (cursor.PBtCursor.Payload(0, payloadSize, cursor.ARowBuf.AsSpan(0, requiredSize)) != ResultCode.OK)
            return false;

        ParseRowHeader(cursor, cursor.ARowBuf);
        cursor.CacheStatus = _v.CacheCtr;
        return true;
    }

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
