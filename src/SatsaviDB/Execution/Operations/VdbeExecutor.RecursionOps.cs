using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    internal static bool ReadPendingRow(EphemeralCursorStore store)
    {
        SatsaviStatement source = store.PendingRows!;
        if (!StepSubquery(source))
        {
            store.PendingRows = null;
            return false;
        }

        Span<Mem> row = source.Vdbe.PResultRow.AsSpan(0, source.Vdbe.NResColumn);
        if (store.Arena is { } arena)
            arena.Commit(SerializeMemRowToArena(row, arena));
        else
            AddSerializedEphRow(store.Rows, row);
        return true;
    }

    private bool TakeNextRecursionRow(in VdbeOp op)
    {
        VdbeCursor cursor = _v.Cursor(op.P1)!;
        RecursionQueue queue = cursor.OpenRecursionQueue(op.P4.Ai!, (string?[]?)op.P4.P);
        for (int index = queue.SeenRowCount; index < cursor.EphRowCount; index++)
        {
            cursor.LoadEphemeralRow(index);
            queue.Add(ReadRowFields(cursor, op.P3, queue.KeyCount));
        }

        if (!queue.TryTake(out int next))
        {
            cursor.NullRow = true;
            return false;
        }

        cursor.EphReadIdx = next;
        cursor.NullRow = false;
        cursor.LoadEphemeralRow(next);
        cursor.CacheStatus = 0;
        _v.CacheCtr++;
        return true;
    }

    private static Mem[] ReadRowFields(VdbeCursor cursor, int firstField, int fieldCount)
    {
        byte[] row = cursor.ARow!;
        ParseRowHeader(cursor, row);
        var fields = new Mem[fieldCount];
        for (int i = 0; i < fieldCount; i++)
            VdbeMem.SerialGet(row.AsSpan((int)cursor.AOffset![firstField + i]), cursor.AType![firstField + i], ref fields[i]);
        return fields;
    }
}
