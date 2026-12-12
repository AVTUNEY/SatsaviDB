using SatsaviDB.Functions;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool TryReturnMaterializedCoveredJoinResult(
        in VdbeOp bound,
        int boundPc,
        int firstPc,
        int opcodeCount,
        VdbeOp[] opcodes,
        Mem[] registers)
    {
        if (firstPc + 3 >= opcodeCount)
            return false;

        var readInner = opcodes[firstPc];
        var result = opcodes[firstPc + 1];
        var nextInner = opcodes[firstPc + 2];
        var nextOuter = opcodes[firstPc + 3];
        if (readInner.Opcode is not (Opcode.Column or Opcode.FastColumn) ||
            readInner.P1 != bound.P1 ||
            result.Opcode != Opcode.ResultRow2 ||
            result.P2 != readInner.P3 ||
            nextInner.Opcode != Opcode.Next ||
            nextInner.P1 != bound.P1 ||
            nextInner.P2 != boundPc ||
            nextOuter.Opcode != Opcode.Next ||
            nextOuter.P1 == bound.P1)
        {
            return false;
        }

        var inner = _v.Cursor(bound.P1);
        if (inner?.IndexData == null ||
            inner.NullRow ||
            inner.IndexReadEnd < 0 ||
            inner.IndexReadIdx < 0 ||
            inner.IndexReadIdx >= inner.IndexReadEnd ||
            inner.IndexReadIdx >= inner.IndexData.Entries.Count)
        {
            return false;
        }

        var entry = inner.IndexData.Entries[inner.IndexReadIdx];
        if ((uint)readInner.P2 >= (uint)entry.Keys.Length)
            return false;

        var row = _frame.EnsureResultRow(2);
        ShallowCopy(registers[result.P1], ref row[0]);
        ShallowCopy(entry.Keys[readInner.P2], ref row[1]);

        inner.IndexReadIdx++;
        _v.CacheCtr++;
        if (inner.IndexReadIdx < inner.IndexReadEnd &&
            inner.IndexReadIdx < inner.IndexData.Entries.Count)
        {
            inner.NullRow = false;
            _v.Pc = boundPc;
        }
        else
        {
            inner.NullRow = true;
            _v.Pc = bound.P2;
        }
        return true;
    }

    private bool TryReturnRowidLookupJoinResult(
        int innerCursor,
        int firstPc,
        int opcodeCount,
        VdbeOp[] opcodes,
        Mem[] registers)
    {
        if (firstPc + 3 >= opcodeCount)
            return false;

        var copyOuter = opcodes[firstPc];
        var readInner = opcodes[firstPc + 1];
        var result = opcodes[firstPc + 2];
        var nextOuter = opcodes[firstPc + 3];

        if (copyOuter.Opcode != Opcode.SCopy ||
            readInner.Opcode is not (Opcode.Column or Opcode.FastColumn) ||
            readInner.P4Type == P4Type.Mem ||
            readInner.P1 != innerCursor ||
            result.Opcode != Opcode.ResultRow ||
            result.P2 != 2 ||
            copyOuter.P2 != result.P1 ||
            readInner.P3 != result.P1 + 1 ||
            nextOuter.Opcode != Opcode.Next ||
            nextOuter.P1 == innerCursor)
        {
            return false;
        }

        var inner = _v.Cursor(innerCursor);
        if (inner == null || inner.NullRow)
            return false;

        var row = _frame.EnsureResultRow(2);
        ShallowCopy(registers[copyOuter.P1], ref row[0]);
        long rowid = inner.HasCachedPayloadRowid
            ? inner.CachedPayloadRowid
            : inner.PBtCursor?.IntegerKey() ?? 0;
        if (!TryReadCachedJoinColumn(inner, rowid, readInner.P2, ref row[1]))
            return false;

        _v.Pc = ExecuteNext(in nextOuter) ? nextOuter.P2 : firstPc + 4;
        return true;
    }

    private bool TryReadCachedJoinColumn(
        VdbeCursor cursor,
        long rowid,
        int column,
        ref Mem destination)
    {
        if (cursor.RowidColumnCacheColumn == column &&
            cursor.RowidColumnCacheKeys != null &&
            cursor.RowidColumnCacheValues != null &&
            cursor.RowidColumnCacheValid != null)
        {
            int cachedSlot = (int)((ulong)rowid & (RowidColumnCacheSize - 1));
            if (cursor.RowidColumnCacheValid[cachedSlot] != 0 &&
                cursor.RowidColumnCacheKeys[cachedSlot] == rowid)
            {
                ShallowCopy(cursor.RowidColumnCacheValues[cachedSlot], ref destination);
                return true;
            }
        }

        if (!TryReadColumnFast(cursor, column, ref destination, _v.CacheCtr))
            return false;

        if (cursor.RowidColumnCacheColumn != column)
        {
            cursor.ClearRowidColumnCache();
            cursor.RowidColumnCacheColumn = column;
        }
        cursor.RowidColumnCacheKeys ??= new long[RowidColumnCacheSize];
        cursor.RowidColumnCacheValues ??= new Mem[RowidColumnCacheSize];
        cursor.RowidColumnCacheValid ??= new byte[RowidColumnCacheSize];
        int slot = (int)((ulong)rowid & (RowidColumnCacheSize - 1));
        if (cursor.RowidColumnCacheValid[slot] != 0)
            cursor.RowidColumnCacheValues[slot].Release();
        BuiltinFunctions.Copy(destination, ref cursor.RowidColumnCacheValues[slot]);
        cursor.RowidColumnCacheKeys[slot] = rowid;
        cursor.RowidColumnCacheValid[slot] = 1;
        return true;
    }

}
