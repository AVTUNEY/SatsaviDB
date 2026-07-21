using System.Runtime.CompilerServices;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetRowidExistsCache(VdbeCursor cur, long rowid, out bool exists)
    {
        exists = false;
        var values = cur.RowidExistsCacheValues;
        var keys = cur.RowidExistsCacheKeys;
        if (values == null || keys == null)
            return false;

        int slot = (int)((ulong)rowid & (RowidExistsCacheSize - 1));
        byte value = values[slot];
        if (value == 0 || keys[slot] != rowid)
            return false;

        exists = value == 2;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void StoreRowidExistsCache(VdbeCursor cur, long rowid, bool exists)
    {
        cur.RowidExistsCacheKeys ??= new long[RowidExistsCacheSize];
        cur.RowidExistsCacheValues ??= new byte[RowidExistsCacheSize];
        int slot = (int)((ulong)rowid & (RowidExistsCacheSize - 1));
        cur.RowidExistsCacheKeys[slot] = rowid;
        cur.RowidExistsCacheValues[slot] = exists ? (byte)2 : (byte)1;
    }

    private void ClearRowidExistsCaches(uint rootPage)
    {
        var cursors = _v.ApCsr;
        for (int i = 0; i < cursors.Length; i++)
        {
            var cur = cursors[i];
            if (cur?.PgnoRoot == rootPage)
            {
                cur.RowidExistsCacheValues = null;
                cur.RowidPayloadCacheKeys = null;
                cur.RowidPayloadCacheRows = null;
                cur.RowidPayloadCacheHeaders = null;
                cur.ClearRowidColumnCache();
                cur.SmallRowidSetValid = false;
                cur.SmallRowidSetLength = 0;
                cur.SmallRowidSetDense = false;
                cur.HasCachedPayloadRowid = false;
            }
        }
    }

    private void InvalidateRowidPayloadCache(uint rootPage, long rowid)
    {
        if (!_frame.HasRowidPayloadCaches)
            return;

        var cursors = _v.ApCsr;
        int slot = (int)((ulong)rowid & (RowidPayloadCacheSize - 1));
        for (int i = 0; i < cursors.Length; i++)
        {
            var cur = cursors[i];
            if (cur?.PgnoRoot != rootPage)
                continue;

            var keys = cur.RowidPayloadCacheKeys;
            var rows = cur.RowidPayloadCacheRows;
            if (keys != null && rows != null && keys[slot] == rowid)
            {
                keys[slot] = 0;
                rows[slot] = null;
                if (cur.RowidPayloadCacheHeaders != null)
                    cur.RowidPayloadCacheHeaders[slot] = null;
                cur.InvalidateRowidColumnCache(rowid);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryGetRowidPayloadCache(VdbeCursor cur, long rowid, out byte[]? row)
    {
        row = null;
        var keys = cur.RowidPayloadCacheKeys;
        var rows = cur.RowidPayloadCacheRows;
        if (keys == null || rows == null)
            return false;

        int slot = (int)((ulong)rowid & (RowidPayloadCacheSize - 1));
        row = keys[slot] == rowid ? rows[slot] : null;
        return row != null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool MarkRowidPayloadCacheSeen(VdbeCursor cur, long rowid)
    {
        _frame.HasRowidPayloadCaches = true;
        cur.RowidPayloadCacheKeys ??= new long[RowidPayloadCacheSize];
        cur.RowidPayloadCacheRows ??= new byte[RowidPayloadCacheSize][];
        int slot = (int)((ulong)rowid & (RowidPayloadCacheSize - 1));
        if (cur.RowidPayloadCacheKeys[slot] == rowid)
            return true;

        cur.RowidPayloadCacheKeys[slot] = rowid;
        cur.RowidPayloadCacheRows[slot] = null;
        if (cur.RowidPayloadCacheHeaders != null)
            cur.RowidPayloadCacheHeaders[slot] = null;
        return false;
    }

    private bool StoreRowidPayloadCache(VdbeCursor cur, long rowid, out byte[]? row)
    {
        row = null;
        if (cur.PBtCursor == null)
            return false;

        uint payloadSize = cur.PBtCursor.PayloadSize();
        if (payloadSize == 0 || payloadSize > MaxCachedRowPayloadBytes)
            return false;

        int length = (int)payloadSize;
        row = new byte[length];
        if (cur.PBtCursor.Payload(0, payloadSize, row) != ResultCode.OK)
            return false;

        cur.RowidPayloadCacheKeys ??= new long[RowidPayloadCacheSize];
        cur.RowidPayloadCacheRows ??= new byte[RowidPayloadCacheSize][];
        _frame.HasRowidPayloadCaches = true;
        int slot = (int)((ulong)rowid & (RowidPayloadCacheSize - 1));
        cur.RowidPayloadCacheKeys[slot] = rowid;
        cur.RowidPayloadCacheRows[slot] = row;
        if (cur.RowidPayloadCacheHeaders != null)
            cur.RowidPayloadCacheHeaders[slot] = null;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryRestoreRowidPayloadHeader(VdbeCursor cur, long rowid)
    {
        var keys = cur.RowidPayloadCacheKeys;
        var headers = cur.RowidPayloadCacheHeaders;
        if (keys == null || headers == null)
            return false;

        int slot = (int)((ulong)rowid & (RowidPayloadCacheSize - 1));
        var header = keys[slot] == rowid ? headers[slot] : null;
        if (header == null)
            return false;

        cur.AType = header.Types;
        cur.AOffset = header.Offsets;
        cur.NField = header.FieldCount;
        cur.RowHeaderUsesPayloadCache = true;
        return true;
    }

    private static void StoreRowidPayloadHeader(VdbeCursor cur, long rowid)
    {
        int fieldCount = cur.NField;
        if (fieldCount <= 0 || cur.AType == null || cur.AOffset == null)
            return;

        var types = new uint[fieldCount];
        var offsets = new uint[fieldCount];
        Array.Copy(cur.AType, types, fieldCount);
        Array.Copy(cur.AOffset, offsets, fieldCount);

        cur.RowidPayloadCacheHeaders ??= new RowidPayloadHeader[RowidPayloadCacheSize];
        int slot = (int)((ulong)rowid & (RowidPayloadCacheSize - 1));
        cur.RowidPayloadCacheHeaders[slot] = new RowidPayloadHeader(types, offsets, cur.NField);
    }
}
