using System.Runtime.CompilerServices;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private enum TableSeekOutcome : byte
    {
        Continue,
        Jump,
        Row
    }

    private void ExecuteNullRow(in VdbeOp op)
    {
        var cur = _v.Cursor(op.P1);
        if (cur != null)
            cur.NullRow = true;
    }

    private void ExecuteRowid(in VdbeOp op, Mem[] aMem)
    {
        var cur = _v.Cursor(op.P1);
        if (cur == null || cur.NullRow)
            aMem[op.P2].SetNull();
        else if (cur.FtsTable != null)
            aMem[op.P2].SetInt64(cur.FtsCurrentRowid);
        else if (cur.RTreeTable != null)
            aMem[op.P2].SetInt64(cur.RTreeCurrentRowid);
        else if (cur.HasCachedPayloadRowid)
            aMem[op.P2].SetInt64(cur.CachedPayloadRowid);
        else if (cur.PBtCursor != null)
            aMem[op.P2].SetInt64(cur.PBtCursor.IntegerKey());
        else
            aMem[op.P2].SetNull();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRowidKey(in Mem key, out long rowid)
    {
        if ((key.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
        {
            rowid = key.I;
            return true;
        }
        return TryConvertRowidKey(in key, out rowid);
    }

    private static bool TryConvertRowidKey(in Mem key, out long rowid)
    {
        rowid = 0;
        if ((key.Flags & (MemFlags.Null | MemFlags.Blob)) != 0)
            return false;
        if ((key.Flags & MemFlags.Real) != 0)
            return TryIntegralReal(key.R, out rowid);
        if ((key.Flags & MemFlags.Str) == 0 || key.Z == null)
            return false;
        return Functions.SqlNumericText.ClassifyText(key.Z.AsSpan(0, key.N), out rowid, out double real) switch
        {
            Functions.SqlNumericKind.Integer => true,
            Functions.SqlNumericKind.Real => TryIntegralReal(real, out rowid),
            _ => false,
        };
    }

    private TableSeekOutcome ExecuteNotExists(
        in VdbeOp op,
        int nextPc,
        int opcodeCount,
        VdbeOp[] opcodes,
        Mem[] aMem)
    {
        var cur = _v.Cursor(op.P1);
        if (!TryRowidKey(in aMem[op.P3], out long rowid))
        {
            if (cur != null)
                cur.NullRow = true;
            return TableSeekOutcome.Jump;
        }
        bool exists = false;
        if (cur?.RTreeTable != null)
        {
            exists = SeekRTreeRow(cur, rowid);
        }
        else if (cur?.FtsTable != null)
        {
            exists = SeekFtsRow(cur, rowid);
        }
        else if (cur?.IsEphemeral == true && cur.EphRows != null)
        {
            int ephemeralIndex = (int)rowid - 1;
            exists = ephemeralIndex >= 0 && ephemeralIndex < cur.EphRowCount;
            if (exists)
            {
                cur.EphReadIdx = ephemeralIndex;
                cur.LoadEphemeralRow(ephemeralIndex);
                cur.NullRow = false;
                cur.CacheStatus = 0;
            }
        }
        else if (cur?.PBtCursor != null)
        {
            bool existsOnly = (op.P5 & NotExistsExistsOnly) != 0;
            bool payloadCache = (op.P5 & NotExistsPayloadCache) != 0;
            bool payloadCacheOnRepeat = (op.P5 & NotExistsPayloadCacheOnRepeat) != 0;
            if (existsOnly && TryGetRowidExistsCache(cur, rowid, out exists))
            {
            }
            else if ((payloadCache || payloadCacheOnRepeat) &&
                     TryGetRowidPayloadCache(cur, rowid, out var cachedRow))
            {
                exists = true;
                cur.ARow = cachedRow!;
                cur.NullRow = false;
                cur.CachedPayloadRowid = rowid;
                cur.HasCachedPayloadRowid = true;
                if (!TryRestoreRowidPayloadHeader(cur, rowid))
                {
                    ParseRowHeader(cur, cachedRow!);
                    StoreRowidPayloadHeader(cur, rowid);
                }
                cur.CacheStatus = _v.CacheCtr;
            }
            else
            {
                var rc = cur.PBtCursor.TableMoveto(rowid, 0, out int result);
                exists = rc == ResultCode.OK && result == 0;
                InvalidateCursorRowCache(cur);
                if (existsOnly)
                    StoreRowidExistsCache(cur, rowid, exists);
                else if (exists &&
                         (payloadCache || (payloadCacheOnRepeat && MarkRowidPayloadCacheSeen(cur, rowid))) &&
                         StoreRowidPayloadCache(cur, rowid, out var storedRow))
                {
                    cur.ARow = storedRow!;
                    cur.CachedPayloadRowid = rowid;
                    cur.HasCachedPayloadRowid = true;
                    ParseRowHeader(cur, storedRow!);
                    StoreRowidPayloadHeader(cur, rowid);
                    cur.CacheStatus = _v.CacheCtr;
                }
            }

            if (exists && !existsOnly)
                cur.NullRow = false;

            if (exists &&
                !existsOnly &&
                TryReturnRowidLookupJoinResult(op.P1, nextPc, opcodeCount, opcodes, aMem))
                return TableSeekOutcome.Row;

            if (exists &&
                !existsOnly &&
                TryReturnIndexTableResult3(op.P1, nextPc, opcodeCount, opcodes))
                return TableSeekOutcome.Row;

            if (exists &&
                op.P5 == 0 &&
                TryReturnSimpleRowidSeekResult(cur, rowid, op.P1, nextPc, opcodeCount, opcodes))
                return TableSeekOutcome.Row;
        }

        return exists ? TableSeekOutcome.Continue : TableSeekOutcome.Jump;
    }

    private bool ExecuteFound(in VdbeOp op, Mem[] aMem)
        => ExecuteRowidLookup(in op, aMem);

    private bool ExecuteNotFound(in VdbeOp op, Mem[] aMem)
        => !ExecuteRowidLookup(in op, aMem);

    private bool ExecuteRowidLookup(in VdbeOp op, Mem[] aMem)
    {
        var cur = _v.Cursor(op.P1);
        if (!TryRowidKey(in aMem[op.P3], out long rowid))
            return false;
        bool exists = false;
        if (cur?.RTreeTable != null)
        {
            exists = SeekRTreeRow(cur, rowid);
        }
        else if (cur?.FtsTable != null)
        {
            exists = SeekFtsRow(cur, rowid);
        }
        else if (cur?.PBtCursor != null)
        {
            var rc = cur.PBtCursor.TableMoveto(rowid, 0, out int result);
            exists = rc == ResultCode.OK && result == 0;
            InvalidateCursorRowCache(cur);
            if (exists)
                cur.NullRow = false;
        }

        return exists;
    }

    private static bool SeekFtsRow(VdbeCursor cursor, long rowid)
    {
        if (!cursor.FtsTable!.Docs.ContainsKey(rowid))
            return false;
        cursor.FtsCurrentRowid = rowid;
        cursor.NullRow = false;
        return true;
    }

    private static bool SeekRTreeRow(VdbeCursor cursor, long rowid)
    {
        if (!cursor.RTreeTable!.Entries.ContainsKey(rowid))
            return false;
        cursor.RTreeCurrentRowid = rowid;
        cursor.NullRow = false;
        return true;
    }

    private bool ExecuteSeekRowid(in VdbeOp op, Mem[] aMem)
    {
        var cur = _v.Cursor(op.P1);
        bool found = false;
        if (!TryRowidKey(in aMem[op.P3], out long rowid))
        {
            cur!.NullRow = true;
            return true;
        }
        if (cur?.PBtCursor != null)
        {
            var rc = cur.PBtCursor.TableMoveto(rowid, 0, out int result);
            found = rc == ResultCode.OK && result == 0;
            InvalidateCursorRowCache(cur);
            _v.CacheCtr++;
        }

        cur!.NullRow = !found;
        return !found;
    }

    private void ExecuteDeferredSeek(in VdbeOp op)
    {
        var indexCursor = _v.Cursor(op.P1);
        var tableCursor = _v.Cursor(op.P3);
        if (indexCursor == null || tableCursor == null)
            return;

        long rowid = 0;
        if (indexCursor.IndexData != null &&
            indexCursor.IndexReadIdx >= 0 &&
            indexCursor.IndexReadIdx < indexCursor.IndexData.Entries.Count)
        {
            rowid = indexCursor.IndexData.Entries[indexCursor.IndexReadIdx].Rowid;
        }
        else if (indexCursor.PBtCursor != null)
        {
            rowid = indexCursor.PBtCursor.IntegerKey();
        }

        if (tableCursor.PBtCursor != null)
        {
            tableCursor.PBtCursor.TableMoveto(rowid, 0, out _);
            InvalidateCursorRowCache(tableCursor);
            tableCursor.NullRow = false;
        }
        else
        {
            tableCursor.MovetoTarget = rowid;
            tableCursor.DeferredMoveto = true;
        }
    }

    private void ExecuteFinishSeek(in VdbeOp op)
    {
        var cur = _v.Cursor(op.P1);
        if (cur == null || !cur.DeferredMoveto || cur.PBtCursor == null)
            return;

        cur.PBtCursor.TableMoveto(cur.MovetoTarget, 0, out _);
        InvalidateCursorRowCache(cur);
        cur.NullRow = false;
        cur.DeferredMoveto = false;
    }
}
