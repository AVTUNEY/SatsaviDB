using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    internal static string[] DecodeRecordStrings(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return Array.Empty<string>();
        int pos = 0;
        var hdrLen = (int)ReadVarint(data, ref pos);
        Span<ulong> typesBuf = stackalloc ulong[64];
        int typeCount = 0;
        var hdrEnd = hdrLen;
        while (pos < hdrEnd && typeCount < 64)
            typesBuf[typeCount++] = ReadVarint(data, ref pos);
        var results = new string[typeCount];
        Span<char> numBuf = stackalloc char[32];
        for (int i = 0; i < typeCount; i++)
        {
            var t = typesBuf[i];
            if (t == 0)
            {
                results[i] = "";
                continue;
            }

            if (t >= 13 && (t & 1) == 1)
            {
                var len = (int)((t - 13) / 2);
                results[i] = Encoding.UTF8.GetString(data.Slice(pos, len));
                pos += len;
            }
            else if (t >= 12 && (t & 1) == 0)
            {
                var len = (int)((t - 12) / 2);
                pos += len;
                results[i] = "";
            }
            else if (t == 8)
                results[i] = "0";
            else if (t == 9)
                results[i] = "1";
            else
            {
                var sz = t switch { 1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 6, 6 => 8, 7 => 8, _ => 0 };
                if (t == 7 && sz == 8)
                {
                    var v = BinaryPrimitives.ReadDoubleBigEndian(data.Slice(pos, 8));
                    v.TryFormat(numBuf, out int numLen, "G", System.Globalization.CultureInfo.InvariantCulture);
                    results[i] = new string(numBuf[..numLen]);
                }
                else
                {
                    long iv = 0;
                    for (int b = 0; b < sz; b++) iv = (iv << 8) | data[pos + b];
                    iv.TryFormat(numBuf, out int numLen);
                    results[i] = new string(numBuf[..numLen]);
                }

                pos += (int)sz;
            }
        }

        return results;
    }

    internal static double[] DecodeRecordDoubles(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return Array.Empty<double>();
        int pos = 0;
        var hdrLen = (int)ReadVarint(data, ref pos);
        Span<ulong> typesBuf = stackalloc ulong[64];
        int typeCount = 0;
        int hdrEnd = hdrLen;
        while (pos < hdrEnd && typeCount < 64)
            typesBuf[typeCount++] = ReadVarint(data, ref pos);

        var result = new double[typeCount];
        for (int i = 0; i < typeCount; i++)
        {
            ulong t = typesBuf[i];
            if (t == 0) { }
            else if (t == 7)
            {
                result[i] = BinaryPrimitives.ReadDoubleBigEndian(data.Slice(pos, 8));
                pos += 8;
            }
            else if (t == 8) { }
            else if (t == 9) { result[i] = 1.0; }
            else if (t >= 1 && t <= 6)
            {
                int sz = t switch { 1 => 1, 2 => 2, 3 => 3, 4 => 4, 5 => 6, _ => 8 };
                long iv = (sbyte)data[pos];
                for (int b = 1; b < sz; b++) iv = (iv << 8) | data[pos + b];
                result[i] = (double)iv;
                pos += sz;
            }
            else if (t >= 12)
            {
                int len = t >= 13 ? (int)((t - 13) / 2) : (int)((t - 12) / 2);
                pos += len;
            }
        }
        return result;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int pos)
    {
        if ((uint)pos < (uint)data.Length)
        {
            byte b0 = data[pos];
            if (b0 < 0x80)
            {
                pos++;
                return b0;
            }
        }

        return ReadVarintSlow(data, ref pos);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadVarint(byte[] data, ref int pos)
    {
        if ((uint)pos < (uint)data.Length)
        {
            byte b0 = data[pos];
            if (b0 < 0x80)
            {
                pos++;
                return b0;
            }
        }

        return ReadVarintSlow(data, ref pos);
    }

    private static ulong ReadVarintSlow(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong v = 0;
        for (int i = 0; i < 9 && pos < data.Length; i++)
        {
            var b = data[pos++];
            if (i == 8)
            {
                v = (v << 8) | b;
                break;
            }

            v = (v << 7) | (byte)(b & 0x7f);
            if ((b & 0x80) == 0) break;
        }

        return v;
    }

    private static ulong ReadVarintSlow(byte[] data, ref int pos)
    {
        ulong v = 0;
        for (int i = 0; i < 9 && pos < data.Length; i++)
        {
            var b = data[pos++];
            if (i == 8)
            {
                v = (v << 8) | b;
                break;
            }

            v = (v << 7) | (byte)(b & 0x7f);
            if ((b & 0x80) == 0) break;
        }

        return v;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ParseRowHeader(VdbeCursor cur, byte[] data)
    {
        cur.ARow = data;

        cur.EnsureOwnedRowHeader();

        ReadOnlySpan<byte> span = data;
        if (!TryReadRecordVarInt(span, 0, span.Length, out uint hdrSize, out int pos) ||
            hdrSize > (uint)span.Length)
        {
            cur.NField = 0;
            return;
        }

        int headerEnd = (int)hdrSize;

        var aType = cur.AType;
        var aOffset = cur.AOffset;
        if (aType == null || aType.Length < 8)
        {
            aType = new uint[16];
            cur.AType = aType;
        }

        if (aOffset == null || aOffset.Length < 8)
        {
            aOffset = new uint[16];
            cur.AOffset = aOffset;
        }

        uint dataOff = (uint)headerEnd;
        int fieldCount = 0;

        while (pos < headerEnd)
        {
            if (!TryReadRecordVarInt(span, pos, headerEnd, out uint st, out int nb))
            {
                cur.NField = 0;
                return;
            }
            pos += nb;

            if (fieldCount >= aType.Length)
            {
                int newLen = aType.Length * 2;
                Array.Resize(ref aType, newLen);
                Array.Resize(ref aOffset, newLen);
                cur.AType = aType;
                cur.AOffset = aOffset;
            }

            aOffset[fieldCount] = dataOff;
            aType[fieldCount] = st;
            dataOff += (uint)VdbeMem.SerialTypeLen(st);
            fieldCount++;
        }

        cur.NField = (short)fieldCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryReadRecordVarInt(
        ReadOnlySpan<byte> data,
        int pos,
        int limit,
        out uint value,
        out int bytesConsumed)
    {
        value = 0;
        bytesConsumed = 0;
        if ((uint)pos >= (uint)data.Length || pos >= limit)
            return false;

        ulong v = 0;
        int max = Math.Min(9, Math.Min(data.Length, limit) - pos);
        for (int n = 0; n < max; n++)
        {
            byte b = data[pos + n];
            if (n < 8)
            {
                v = (v << 7) | (byte)(b & 0x7f);
                if ((b & 0x80) == 0)
                {
                    value = (uint)v;
                    bytesConsumed = n + 1;
                    return true;
                }
            }
            else
            {
                v = (v << 8) | b;
                value = (uint)v;
                bytesConsumed = 9;
                return true;
            }
        }

        return false;
    }

    private static bool TryReadColumnFast(VdbeCursor cur, int column, ref Mem dest)
        => TryReadColumnFast(cur, column, ref dest, null);

    private static bool TryGetCurrentPayload(VdbeCursor cur, out ReadOnlySpan<byte> payload)
    {
        if (!cur.HasCachedPayloadRowid || cur.ARow == null)
            return cur.PBtCursor!.TryGetLocalPayload(out payload);
        payload = cur.ARow;
        return true;
    }

    private static ResultCode ReadPayloadPrefix(VdbeCursor cur, Span<byte> destination, out uint payloadSize, out uint copied)
    {
        if (!cur.HasCachedPayloadRowid || cur.ARow == null)
            return cur.PBtCursor!.PayloadPrefix(destination, out payloadSize, out copied);
        payloadSize = (uint)cur.ARow.Length;
        copied = (uint)Math.Min(cur.ARow.Length, destination.Length);
        cur.ARow.AsSpan(0, (int)copied).CopyTo(destination);
        return ResultCode.OK;
    }

    private static ResultCode ReadPayload(VdbeCursor cur, uint offset, uint length, Span<byte> destination)
    {
        if (!cur.HasCachedPayloadRowid || cur.ARow == null)
            return cur.PBtCursor!.Payload(offset, length, destination);
        if (offset + length > (uint)cur.ARow.Length)
            return ResultCode.Corrupt;
        cur.ARow.AsSpan((int)offset, (int)length).CopyTo(destination);
        return ResultCode.OK;
    }

    private static bool TryReadTextColumnPrefixMatch(
        VdbeCursor cur,
        int column,
        ReadOnlySpan<byte> prefix,
        bool caseSensitive,
        uint? cacheCtr,
        out bool matched)
    {
        matched = false;
        if (cur.PBtCursor == null || cur.NullRow || column < 0)
            return false;

        if (cacheCtr.HasValue &&
            cur.HoldsCurrentRow(cacheCtr.Value) &&
            cur.AType != null &&
            cur.AOffset != null &&
            column < cur.NField)
        {
            uint directSerialType = cur.AType[column];
            int directLen = VdbeMem.SerialTypeLen(directSerialType);
            if ((directSerialType & 1) == 0 || directSerialType < 13 || directLen < prefix.Length)
                return true;

            uint directDataOffset = cur.AOffset[column];
            return TryReadTextPrefixAt(cur, directDataOffset, prefix, caseSensitive, out matched);
        }

        const int StackSize = 128;
        Span<byte> header = stackalloc byte[StackSize];
        if (ReadPayloadPrefix(cur, header, out uint payloadSize, out uint copied) != ResultCode.OK)
            return false;
        if (payloadSize == 0)
            return true;

        uint firstRead = copied;
        int pos = BTree.ReadVarInt(header, 0, out uint hdrSize);
        if (hdrSize > firstRead)
            return false;

        if (cacheCtr.HasValue &&
            TryCacheRecordHeader(cur, header, (int)hdrSize, pos, cacheCtr.Value) &&
            cur.AType != null &&
            cur.AOffset != null &&
            column < cur.NField)
        {
            uint cachedSerialType = cur.AType[column];
            int cachedLen = VdbeMem.SerialTypeLen(cachedSerialType);
            if ((cachedSerialType & 1) == 0 || cachedSerialType < 13 || cachedLen < prefix.Length)
                return true;

            uint cachedDataOffset = cur.AOffset[column];
            if (cachedDataOffset + prefix.Length <= firstRead)
            {
                matched = LikePrefixMatch(
                    prefix,
                    header.Slice((int)cachedDataOffset, prefix.Length),
                    caseSensitive);
                return true;
            }

            return TryReadTextPrefixAt(cur, cachedDataOffset, prefix, caseSensitive, out matched);
        }

        int headerEnd = (int)hdrSize;
        uint dataOffset = hdrSize;
        uint serialType = 0;
        bool found = false;
        for (int field = 0; pos < headerEnd; field++)
        {
            int nb = BTree.ReadVarInt(header, pos, out uint st);
            pos += nb;
            if (field == column)
            {
                serialType = st;
                found = true;
                break;
            }

            dataOffset += (uint)VdbeMem.SerialTypeLen(st);
        }

        if (!found)
            return true;

        int textLen = VdbeMem.SerialTypeLen(serialType);
        if ((serialType & 1) == 0 || serialType < 13 || textLen < prefix.Length)
            return true;

        if (dataOffset + prefix.Length <= firstRead)
        {
            matched = LikePrefixMatch(prefix, header.Slice((int)dataOffset, prefix.Length), caseSensitive);
            return true;
        }

        return TryReadTextPrefixAt(cur, dataOffset, prefix, caseSensitive, out matched);
    }

    private static bool TryReadTextPrefixAt(
        VdbeCursor cur,
        uint dataOffset,
        ReadOnlySpan<byte> prefix,
        bool caseSensitive,
        out bool matched)
    {
        matched = false;
        if (prefix.Length == 0)
        {
            matched = true;
            return true;
        }

        Span<byte> stackValue = stackalloc byte[64];
        byte[]? rented = null;
        Span<byte> value = prefix.Length <= stackValue.Length
            ? stackValue[..prefix.Length]
            : (rented = ArrayPool<byte>.Shared.Rent(prefix.Length)).AsSpan(0, prefix.Length);

        try
        {
            if (cur.PBtCursor == null ||
                ReadPayload(cur, dataOffset, (uint)prefix.Length, value) != ResultCode.OK)
            {
                return false;
            }

            matched = LikePrefixMatch(prefix, value, caseSensitive);
            return true;
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryReadColumnFast(VdbeCursor cur, int column, ref Mem dest, uint? cacheCtr)
    {
        if (cur.PBtCursor == null || cur.NullRow || column < 0)
            return false;

        if (cacheCtr.HasValue &&
            cur.HoldsCurrentRow(cacheCtr.Value) &&
            cur.AType != null &&
            cur.AOffset != null)
        {
            return TryReadColumnFromCachedOffsets(cur, column, ref dest);
        }

        const int StackSize = 128;
        Span<byte> header = stackalloc byte[StackSize];
        if (ReadPayloadPrefix(cur, header, out uint payloadSize, out uint copied) != ResultCode.OK)
            return false;
        if (payloadSize == 0)
        {
            dest.SetNull();
            return true;
        }

        uint firstRead = copied;

        int pos = BTree.ReadVarInt(header, 0, out uint hdrSize);
        if (hdrSize > firstRead)
            return false;

        if (cacheCtr.HasValue)
        {
            if (!TryCacheRecordHeader(cur, header, (int)hdrSize, pos, cacheCtr.Value))
                return false;

            if (cur.AType != null && cur.AOffset != null && column < cur.NField)
            {
                uint cachedSerialType = cur.AType[column];
                int cachedLen = VdbeMem.SerialTypeLen(cachedSerialType);
                if (cachedLen == 0)
                {
                    VdbeMem.SerialGet(ReadOnlySpan<byte>.Empty, cachedSerialType, ref dest);
                    return true;
                }

                uint cachedDataOffset = cur.AOffset[column];
                if (cachedDataOffset + cachedLen <= firstRead)
                {
                    VdbeMem.SerialGet(header.Slice((int)cachedDataOffset, cachedLen), cachedSerialType, ref dest);
                    return true;
                }
            }

            return TryReadColumnFromCachedOffsets(cur, column, ref dest);
        }

        int headerEnd = (int)hdrSize;
        uint dataOffset = hdrSize;
        uint serialType = 0;
        bool found = false;
        for (int field = 0; pos < headerEnd; field++)
        {
            int nb = BTree.ReadVarInt(header, pos, out uint st);
            pos += nb;
            if (field == column)
            {
                serialType = st;
                found = true;
                break;
            }

            dataOffset += (uint)VdbeMem.SerialTypeLen(st);
        }

        if (!found)
        {
            dest.SetNull();
            return true;
        }

        int len = VdbeMem.SerialTypeLen(serialType);
        if (len == 0)
        {
            VdbeMem.SerialGet(ReadOnlySpan<byte>.Empty, serialType, ref dest);
            return true;
        }

        if (dataOffset + len <= firstRead)
        {
            VdbeMem.SerialGet(header.Slice((int)dataOffset, len), serialType, ref dest);
            return true;
        }

        Span<byte> stackValue = stackalloc byte[16];
        byte[]? rented = null;
        Span<byte> value = len <= stackValue.Length
            ? stackValue[..len]
            : (rented = ArrayPool<byte>.Shared.Rent(len)).AsSpan(0, len);

        try
        {
            if (ReadPayload(cur, dataOffset, (uint)len, value) != ResultCode.OK)
                return false;
            VdbeMem.SerialGet(value, serialType, ref dest);
            return true;
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryReadColumnIsNullFast(VdbeCursor cur, int column, uint? cacheCtr, out bool isNull)
    {
        isNull = false;
        if (cur.PBtCursor == null || cur.NullRow || column < 0)
            return false;

        if (cacheCtr.HasValue &&
            cur.HoldsCurrentRow(cacheCtr.Value) &&
            cur.AType != null &&
            cur.AOffset != null)
        {
            isNull = column >= cur.NField || cur.AType[column] == 0;
            return true;
        }

        const int StackSize = 128;
        Span<byte> header = stackalloc byte[StackSize];
        if (ReadPayloadPrefix(cur, header, out uint payloadSize, out uint copied) != ResultCode.OK)
            return false;
        if (payloadSize == 0)
        {
            isNull = true;
            return true;
        }

        int pos = BTree.ReadVarInt(header, 0, out uint hdrSize);
        if (hdrSize > copied)
            return false;

        if (cacheCtr.HasValue)
        {
            if (!TryCacheRecordHeader(cur, header, (int)hdrSize, pos, cacheCtr.Value))
                return false;

            isNull = cur.AType == null || column >= cur.NField || cur.AType[column] == 0;
            return true;
        }

        int headerEnd = (int)hdrSize;
        for (int field = 0; pos < headerEnd; field++)
        {
            int nb = BTree.ReadVarInt(header, pos, out uint serialType);
            pos += nb;
            if (field == column)
            {
                isNull = serialType == 0;
                return true;
            }
        }

        isNull = true;
        return true;
    }

    private static bool TryReadTwoColumnsFast(
        VdbeCursor cur,
        int firstColumn,
        ref Mem firstDest,
        int secondColumn,
        ref Mem secondDest,
        uint? cacheCtr)
    {
        if (firstColumn == secondColumn)
        {
            if (!TryReadColumnFast(cur, firstColumn, ref firstDest, cacheCtr))
                return false;
            Copy(in firstDest, ref secondDest);
            return true;
        }

        if (cur.PBtCursor == null || cur.NullRow || firstColumn < 0 || secondColumn < 0)
            return false;

        if (cacheCtr.HasValue &&
            cur.HoldsCurrentRow(cacheCtr.Value) &&
            cur.AType != null &&
            cur.AOffset != null)
        {
            return TryReadColumnFromCachedOffsets(cur, firstColumn, ref firstDest) &&
                   TryReadColumnFromCachedOffsets(cur, secondColumn, ref secondDest);
        }

        const int StackSize = 128;
        Span<byte> header = stackalloc byte[StackSize];
        if (ReadPayloadPrefix(cur, header, out uint payloadSize, out uint copied) != ResultCode.OK)
            return false;
        if (payloadSize == 0)
        {
            firstDest.SetNull();
            secondDest.SetNull();
            return true;
        }

        int pos = BTree.ReadVarInt(header, 0, out uint hdrSize);
        if (hdrSize > copied)
            return false;

        if (cacheCtr.HasValue &&
            !TryCacheRecordHeader(cur, header, (int)hdrSize, pos, cacheCtr.Value))
            return false;

        return TryReadColumnFromPrefixOrCachedPayload(cur, firstColumn, header, copied, ref firstDest) &&
               TryReadColumnFromPrefixOrCachedPayload(cur, secondColumn, header, copied, ref secondDest);
    }

    private static bool TryReadTwoInt64ColumnsFast(
        VdbeCursor cur,
        int firstColumn,
        int secondColumn,
        uint? cacheCtr,
        out bool firstNull,
        out long firstValue,
        out bool secondNull,
        out long secondValue)
    {
        firstNull = false;
        firstValue = 0;
        secondNull = false;
        secondValue = 0;

        if (cur.PBtCursor == null || cur.NullRow || firstColumn < 0 || secondColumn < 0)
            return false;

        if (firstColumn == secondColumn)
        {
            if (!TryReadInt64ColumnFast(cur, firstColumn, cacheCtr, out firstNull, out firstValue))
                return false;
            secondNull = firstNull;
            secondValue = firstValue;
            return true;
        }

        if (TryGetCurrentPayload(cur, out var localPayload))
        {
            if (localPayload.IsEmpty)
            {
                firstNull = true;
                secondNull = true;
                return true;
            }

            if (!TryReadRecordVarInt(localPayload, 0, localPayload.Length, out uint localHdrSize, out int localPos) ||
                localHdrSize > (uint)localPayload.Length)
            {
                return false;
            }

            if (cacheCtr.HasValue &&
                !TryCacheRecordHeader(cur, localPayload, (int)localHdrSize, localPos, cacheCtr.Value))
                return false;

            return TryReadInt64ColumnFromPrefixOrCachedPayload(cur, firstColumn, localPayload, (uint)localPayload.Length, out firstNull, out firstValue) &&
                   TryReadInt64ColumnFromPrefixOrCachedPayload(cur, secondColumn, localPayload, (uint)localPayload.Length, out secondNull, out secondValue);
        }

        const int StackSize = 128;
        Span<byte> header = stackalloc byte[StackSize];
        if (ReadPayloadPrefix(cur, header, out uint payloadSize, out uint copied) != ResultCode.OK)
            return false;
        if (payloadSize == 0)
        {
            firstNull = true;
            secondNull = true;
            return true;
        }

        int pos = BTree.ReadVarInt(header, 0, out uint hdrSize);
        if (hdrSize > copied)
            return false;

        if (cacheCtr.HasValue &&
            !TryCacheRecordHeader(cur, header, (int)hdrSize, pos, cacheCtr.Value))
            return false;

        return TryReadInt64ColumnFromPrefixOrCachedPayload(cur, firstColumn, header, copied, out firstNull, out firstValue) &&
               TryReadInt64ColumnFromPrefixOrCachedPayload(cur, secondColumn, header, copied, out secondNull, out secondValue);
    }

    private static bool TryReadTwoInt64ColumnsLocalNoCache(
        VdbeCursor cur,
        int firstColumn,
        int secondColumn,
        out bool firstNull,
        out long firstValue,
        out bool secondNull,
        out long secondValue)
    {
        firstNull = false;
        firstValue = 0;
        secondNull = false;
        secondValue = 0;

        if (cur.PBtCursor == null || cur.NullRow || firstColumn < 0 || secondColumn < 0)
            return false;
        if (!TryGetCurrentPayload(cur, out var payload))
            return false;
        return TryReadTwoInt64ColumnsLocalNoCache(
            payload,
            firstColumn,
            secondColumn,
            out firstNull,
            out firstValue,
            out secondNull,
            out secondValue);
    }

    private static bool TryReadTwoInt64ColumnsLocalNoCache(
        ReadOnlySpan<byte> payload,
        int firstColumn,
        int secondColumn,
        out bool firstNull,
        out long firstValue,
        out bool secondNull,
        out long secondValue)
    {
        firstNull = false;
        firstValue = 0;
        secondNull = false;
        secondValue = 0;

        if (firstColumn < 0 || secondColumn < 0)
            return false;
        if (payload.IsEmpty)
        {
            firstNull = true;
            secondNull = true;
            return true;
        }

        if (!TryReadRecordVarInt(payload, 0, payload.Length, out uint hdrSize, out int pos) ||
            hdrSize > (uint)payload.Length)
        {
            return false;
        }

        if (firstColumn == 1 && secondColumn == 2 &&
            TryReadInt64ColumnsOneTwo(payload, hdrSize, pos,
                out firstNull, out firstValue, out secondNull, out secondValue))
            return true;
        if (firstColumn == 2 && secondColumn == 1 &&
            TryReadInt64ColumnsOneTwo(payload, hdrSize, pos,
                out secondNull, out secondValue, out firstNull, out firstValue))
            return true;

        int maxColumn = firstColumn > secondColumn ? firstColumn : secondColumn;
        int headerEnd = (int)hdrSize;
        uint dataOffset = hdrSize;
        uint firstSerialType = 0;
        uint firstOffset = 0;
        uint secondSerialType = 0;
        uint secondOffset = 0;
        bool firstFound = false;
        bool secondFound = false;

        for (int field = 0; pos < headerEnd && field <= maxColumn; field++)
        {
            if (!TryReadRecordVarInt(payload, pos, headerEnd, out uint serialType, out int bytesRead))
                return false;
            pos += bytesRead;

            if (field == firstColumn)
            {
                firstSerialType = serialType;
                firstOffset = dataOffset;
                firstFound = true;
            }

            if (field == secondColumn)
            {
                secondSerialType = serialType;
                secondOffset = dataOffset;
                secondFound = true;
            }

            dataOffset += (uint)VdbeMem.SerialTypeLen(serialType);
        }

        if (!firstFound)
            firstNull = true;
        else if (!TryDecodeInt64SerialFromPayload(payload, firstOffset, firstSerialType, out firstNull, out firstValue))
            return false;

        if (!secondFound)
            secondNull = true;
        else if (firstColumn == secondColumn)
        {
            secondNull = firstNull;
            secondValue = firstValue;
        }
        else if (!TryDecodeInt64SerialFromPayload(payload, secondOffset, secondSerialType, out secondNull, out secondValue))
            return false;

        return true;
    }

    private static bool TryReadInt64ColumnsOneTwo(
        ReadOnlySpan<byte> payload,
        uint hdrSize,
        int pos,
        out bool firstNull,
        out long firstValue,
        out bool secondNull,
        out long secondValue)
    {
        firstNull = false;
        firstValue = 0;
        secondNull = false;
        secondValue = 0;

        int headerEnd = (int)hdrSize;
        if (pos + 2 < headerEnd &&
            payload[pos] < 0x80 &&
            payload[pos + 1] < 0x80 &&
            payload[pos + 2] < 0x80)
        {
            uint fastSerial0 = payload[pos];
            uint fastSerial1 = payload[pos + 1];
            uint fastSerial2 = payload[pos + 2];
            int fastLen0 = FastSmallIntSerialLen(fastSerial0);
            if (fastLen0 >= 0 &&
                IsSmallIntSerial(fastSerial1) &&
                IsSmallIntSerial(fastSerial2))
            {
                uint smallOffset1 = hdrSize + (uint)fastLen0;
                uint smallOffset2 = smallOffset1 + (uint)FastSmallIntSerialLen(fastSerial1);
                return TryDecodeSmallInt64SerialFromPayload(payload, smallOffset1, fastSerial1, out firstNull, out firstValue) &&
                       TryDecodeSmallInt64SerialFromPayload(payload, smallOffset2, fastSerial2, out secondNull, out secondValue);
            }

            uint fastOffset1 = hdrSize + (uint)VdbeMem.SerialTypeLen(fastSerial0);
            uint fastOffset2 = fastOffset1 + (uint)VdbeMem.SerialTypeLen(fastSerial1);
            return TryDecodeInt64SerialFromPayload(payload, fastOffset1, fastSerial1, out firstNull, out firstValue) &&
                   TryDecodeInt64SerialFromPayload(payload, fastOffset2, fastSerial2, out secondNull, out secondValue);
        }

        if (!TryReadRecordVarInt(payload, pos, headerEnd, out uint serial0, out int bytesRead0))
            return false;
        pos += bytesRead0;
        if (!TryReadRecordVarInt(payload, pos, headerEnd, out uint serial1, out int bytesRead1))
            return false;
        pos += bytesRead1;
        if (!TryReadRecordVarInt(payload, pos, headerEnd, out uint serial2, out _))
            return false;

        uint offset1 = hdrSize + (uint)VdbeMem.SerialTypeLen(serial0);
        uint offset2 = offset1 + (uint)VdbeMem.SerialTypeLen(serial1);
        return TryDecodeInt64SerialFromPayload(payload, offset1, serial1, out firstNull, out firstValue) &&
               TryDecodeInt64SerialFromPayload(payload, offset2, serial2, out secondNull, out secondValue);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSmallIntSerial(uint serialType)
        => serialType is <= 6 or 8 or 9;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int FastSmallIntSerialLen(uint serialType)
        => serialType switch
        {
            0 or 8 or 9 => 0,
            1 => 1,
            2 => 2,
            3 => 3,
            4 => 4,
            5 => 6,
            6 => 8,
            _ => -1
        };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDecodeSmallInt64SerialFromPayload(
        ReadOnlySpan<byte> payload,
        uint offset,
        uint serialType,
        out bool isNull,
        out long value)
    {
        isNull = false;
        value = 0;
        switch (serialType)
        {
            case 0:
                isNull = true;
                return true;
            case 1:
                if (offset + 1 > (uint)payload.Length)
                    return false;
                value = (sbyte)payload[(int)offset];
                return true;
            case 2:
                if (offset + 2 > (uint)payload.Length)
                    return false;
                value = BinaryPrimitives.ReadInt16BigEndian(payload.Slice((int)offset, 2));
                return true;
            case 3:
                if (offset + 3 > (uint)payload.Length)
                    return false;
                value = ((sbyte)payload[(int)offset] << 16) |
                        (payload[(int)offset + 1] << 8) |
                        payload[(int)offset + 2];
                return true;
            case 4:
                if (offset + 4 > (uint)payload.Length)
                    return false;
                value = BinaryPrimitives.ReadInt32BigEndian(payload.Slice((int)offset, 4));
                return true;
            case 5:
                if (offset + 6 > (uint)payload.Length)
                    return false;
                value = ((long)(sbyte)payload[(int)offset] << 40) |
                        ((long)payload[(int)offset + 1] << 32) |
                        ((long)payload[(int)offset + 2] << 24) |
                        ((long)payload[(int)offset + 3] << 16) |
                        ((long)payload[(int)offset + 4] << 8) |
                        payload[(int)offset + 5];
                return true;
            case 6:
                if (offset + 8 > (uint)payload.Length)
                    return false;
                value = BinaryPrimitives.ReadInt64BigEndian(payload.Slice((int)offset, 8));
                return true;
            case 8:
                return true;
            case 9:
                value = 1;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadInt64ColumnFast(
        VdbeCursor cur,
        int column,
        uint? cacheCtr,
        out bool isNull,
        out long value)
    {
        isNull = false;
        value = 0;

        if (cur.PBtCursor == null || cur.NullRow || column < 0)
            return false;

        if (TryGetCurrentPayload(cur, out var localPayload))
        {
            if (localPayload.IsEmpty)
            {
                isNull = true;
                return true;
            }

            if (!TryReadRecordVarInt(localPayload, 0, localPayload.Length, out uint localHdrSize, out int localPos) ||
                localHdrSize > (uint)localPayload.Length)
            {
                return false;
            }

            if (cacheCtr.HasValue &&
                !TryCacheRecordHeader(cur, localPayload, (int)localHdrSize, localPos, cacheCtr.Value))
                return false;

            return TryReadInt64ColumnFromPrefixOrCachedPayload(cur, column, localPayload, (uint)localPayload.Length, out isNull, out value);
        }

        const int StackSize = 128;
        Span<byte> header = stackalloc byte[StackSize];
        if (ReadPayloadPrefix(cur, header, out uint payloadSize, out uint copied) != ResultCode.OK)
            return false;
        if (payloadSize == 0)
        {
            isNull = true;
            return true;
        }

        int pos = BTree.ReadVarInt(header, 0, out uint hdrSize);
        if (hdrSize > copied)
            return false;

        if (cacheCtr.HasValue &&
            !TryCacheRecordHeader(cur, header, (int)hdrSize, pos, cacheCtr.Value))
            return false;

        return TryReadInt64ColumnFromPrefixOrCachedPayload(cur, column, header, copied, out isNull, out value);
    }

    private static bool TryReadInt64ColumnFromPrefixOrCachedPayload(
        VdbeCursor cur,
        int column,
        ReadOnlySpan<byte> prefix,
        uint prefixBytes,
        out bool isNull,
        out long value)
    {
        isNull = false;
        value = 0;

        if (cur.AType == null || cur.AOffset == null || column >= cur.NField)
        {
            isNull = true;
            return true;
        }

        uint serialType = cur.AType[column];
        if (serialType == 0)
        {
            isNull = true;
            return true;
        }
        if (serialType == 8)
        {
            value = 0;
            return true;
        }
        if (serialType == 9)
        {
            value = 1;
            return true;
        }
        if (serialType is < 1 or > 6)
            return false;

        int len = VdbeMem.SerialTypeLen(serialType);
        uint dataOffset = cur.AOffset[column];
        if (dataOffset + len <= prefixBytes)
            return TryDecodeInt64Serial(prefix.Slice((int)dataOffset, len), serialType, out value);

        Span<byte> stackValue = stackalloc byte[8];
        if (cur.PBtCursor == null || ReadPayload(cur, dataOffset, (uint)len, stackValue[..len]) != ResultCode.OK)
            return false;

        return TryDecodeInt64Serial(stackValue[..len], serialType, out value);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDecodeInt64SerialFromPayload(
        ReadOnlySpan<byte> payload,
        uint offset,
        uint serialType,
        out bool isNull,
        out long value)
    {
        isNull = false;
        value = 0;
        switch (serialType)
        {
            case 0:
                isNull = true;
                return true;
            case 1:
                if (offset + 1 > (uint)payload.Length)
                    return false;
                value = (sbyte)payload[(int)offset];
                return true;
            case 2:
                if (offset + 2 > (uint)payload.Length)
                    return false;
                value = BinaryPrimitives.ReadInt16BigEndian(payload.Slice((int)offset, 2));
                return true;
            case 3:
                if (offset + 3 > (uint)payload.Length)
                    return false;
                value = ((sbyte)payload[(int)offset] << 16) |
                        (payload[(int)offset + 1] << 8) |
                        payload[(int)offset + 2];
                return true;
            case 4:
                if (offset + 4 > (uint)payload.Length)
                    return false;
                value = BinaryPrimitives.ReadInt32BigEndian(payload.Slice((int)offset, 4));
                return true;
            case 5:
                if (offset + 6 > (uint)payload.Length)
                    return false;
                value = ((long)(sbyte)payload[(int)offset] << 40) |
                        ((long)payload[(int)offset + 1] << 32) |
                        ((long)payload[(int)offset + 2] << 24) |
                        ((long)payload[(int)offset + 3] << 16) |
                        ((long)payload[(int)offset + 4] << 8) |
                        payload[(int)offset + 5];
                return true;
            case 6:
                if (offset + 8 > (uint)payload.Length)
                    return false;
                value = BinaryPrimitives.ReadInt64BigEndian(payload.Slice((int)offset, 8));
                return true;
            case 8:
                return true;
            case 9:
                value = 1;
                return true;
            default:
                return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryDecodeInt64Serial(ReadOnlySpan<byte> buf, uint serialType, out long value)
    {
        switch (serialType)
        {
            case 1:
                value = (sbyte)buf[0];
                return true;
            case 2:
                value = BinaryPrimitives.ReadInt16BigEndian(buf);
                return true;
            case 3:
                value = ((sbyte)buf[0] << 16) | (buf[1] << 8) | buf[2];
                return true;
            case 4:
                value = BinaryPrimitives.ReadInt32BigEndian(buf);
                return true;
            case 5:
                value = ((long)(sbyte)buf[0] << 40) | ((long)buf[1] << 32)
                      | ((long)buf[2] << 24) | ((long)buf[3] << 16)
                      | ((long)buf[4] << 8) | buf[5];
                return true;
            case 6:
                value = BinaryPrimitives.ReadInt64BigEndian(buf);
                return true;
            case 8:
                value = 0;
                return true;
            case 9:
                value = 1;
                return true;
            default:
                value = 0;
                return false;
        }
    }

    private static bool TryReadColumnFromPrefixOrCachedPayload(
        VdbeCursor cur,
        int column,
        ReadOnlySpan<byte> prefix,
        uint prefixBytes,
        ref Mem dest)
    {
        if (cur.AType == null || cur.AOffset == null || column >= cur.NField)
        {
            dest.SetNull();
            return true;
        }

        uint serialType = cur.AType[column];
        int len = VdbeMem.SerialTypeLen(serialType);
        if (len == 0)
        {
            VdbeMem.SerialGet(ReadOnlySpan<byte>.Empty, serialType, ref dest);
            return true;
        }

        uint dataOffset = cur.AOffset[column];
        if (dataOffset + len <= prefixBytes)
        {
            VdbeMem.SerialGet(prefix.Slice((int)dataOffset, len), serialType, ref dest);
            return true;
        }

        return TryReadColumnFromCachedOffsets(cur, column, ref dest);
    }

    private static bool TryCacheRecordHeader(VdbeCursor cur, ReadOnlySpan<byte> header, int headerEnd, int pos, uint cacheCtr)
    {
        cur.EnsureOwnedRowHeader();
        var aType = cur.AType;
        var aOffset = cur.AOffset;
        if (aType == null || aType.Length < 8)
        {
            aType = new uint[16];
            cur.AType = aType;
        }

        if (aOffset == null || aOffset.Length < 8)
        {
            aOffset = new uint[16];
            cur.AOffset = aOffset;
        }

        uint dataOffset = (uint)headerEnd;
        int fieldCount = 0;
        while (pos < headerEnd)
        {
            if (!TryReadRecordVarInt(header, pos, headerEnd, out uint serialType, out int bytesRead))
                return false;
            pos += bytesRead;

            if (fieldCount >= aType.Length)
            {
                int newLen = aType.Length * 2;
                Array.Resize(ref aType, newLen);
                Array.Resize(ref aOffset, newLen);
                cur.AType = aType;
                cur.AOffset = aOffset;
            }

            aOffset[fieldCount] = dataOffset;
            aType[fieldCount] = serialType;
            dataOffset += (uint)VdbeMem.SerialTypeLen(serialType);
            fieldCount++;
        }

        cur.NField = (short)fieldCount;
        cur.CacheStatus = cacheCtr;
        return true;
    }

    private static bool TryReadColumnFromCachedOffsets(VdbeCursor cur, int column, ref Mem dest)
    {
        if (cur.AType == null || cur.AOffset == null || column >= cur.NField)
        {
            dest.SetNull();
            return true;
        }

        uint serialType = cur.AType[column];
        int len = VdbeMem.SerialTypeLen(serialType);
        if (len == 0)
        {
            VdbeMem.SerialGet(ReadOnlySpan<byte>.Empty, serialType, ref dest);
            return true;
        }

        uint dataOffset = cur.AOffset[column];
        if (cur.ARow != null && dataOffset + len <= cur.ARow.Length)
        {
            VdbeMem.SerialGet(cur.ARow.AsSpan((int)dataOffset, len), serialType, ref dest);
            return true;
        }

        Span<byte> stackValue = stackalloc byte[16];
        byte[]? rented = null;
        Span<byte> value = len <= stackValue.Length
            ? stackValue[..len]
            : (rented = ArrayPool<byte>.Shared.Rent(len)).AsSpan(0, len);

        try
        {
            if (cur.PBtCursor == null || ReadPayload(cur, dataOffset, (uint)len, value) != ResultCode.OK)
                return false;
            VdbeMem.SerialGet(value, serialType, ref dest);
            return true;
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static RowFingerprint MakeSerializedRowFingerprint(byte[] data)
        => MakeSerializedRowFingerprint(data.AsSpan());

    private static RowFingerprint MakeSerializedRowFingerprint(ReadOnlySpan<byte> data)
    {
        if (!TryReadRecordVarInt(data, 0, data.Length, out uint hdrSize, out int pos) ||
            hdrSize > (uint)data.Length)
            return default;
        var headerEnd = (int)hdrSize;
        uint dataOff = hdrSize;
        int count = 0;
        ulong h1 = 1469598103934665603UL;
        ulong h2 = 1099511628211UL;
        while (pos < headerEnd)
        {
            if (!TryReadRecordVarInt(data, pos, headerEnd, out uint st, out int nb))
                return default;
            pos += nb;
            int valueLength = VdbeMem.SerialTypeLen(st);
            if (dataOff + valueLength > data.Length)
                return default;

            var value = new Mem { Flags = MemFlags.Null };
            try
            {
                VdbeMem.SerialGet(data.Slice((int)dataOff, valueLength), st, ref value);
                AddMemToRowFingerprint(ref h1, ref h2, in value, count);
            }
            finally
            {
                value.Release();
                value.ReleaseTransientCollections();
            }

            dataOff += (uint)valueLength;
            count++;
        }

        return new RowFingerprint(h1, h2, count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteVarint(Span<byte> buf, ulong v)
        => BTree.WriteVarIntStatic(buf, v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int WriteVarint(byte[] buf, ulong v)
        => BTree.WriteVarIntStatic(buf.AsSpan(), v);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int VarIntLen(ulong v)
    {
        if (v <= 0x7fUL) return 1;
        if (v <= 0x3fffUL) return 2;
        if (v <= 0x1fffffUL) return 3;
        if (v <= 0xfffffffUL) return 4;
        if (v <= 0x7ffffffffUL) return 5;
        if (v <= 0x3ffffffffffUL) return 6;
        if (v <= 0x1ffffffffffffUL) return 7;
        if (v <= 0xffffffffffffffUL) return 8;
        return 9;
    }

    private static byte[] SerializeMemRow(ReadOnlySpan<Mem> row)
        => SerializeMemRowOwned(row).Record;

    private static void AddSerializedEphRow(List<byte[]> rows, ReadOnlySpan<Mem> row)
    {
        var (record, pooled) = SerializeMemRowOwned(row);
        AddOwnedSerializedEphRow(rows, record, pooled);
    }

    private static void AddOwnedSerializedEphRow(List<byte[]> rows, byte[] record, bool pooled)
    {
        if (rows is EphemeralRowList ephRows)
            ephRows.AddTracked(record, pooled);
        else
            rows.Add(record);
    }

    private static void DiscardSerializedRow(byte[] record, bool pooled)
    {
        if (pooled)
            ArrayPool<byte>.Shared.Return(record);
    }

    internal static bool SerializedRowsEqual(byte[] left, byte[] right)
        => SerializedRowsEqual(left.AsSpan(), right.AsSpan());

    internal static bool SerializedRowsEqual(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right)
    {
        if (!TryReadRecordVarInt(left, 0, left.Length, out uint leftHeaderSize, out int leftHeaderPos) ||
            !TryReadRecordVarInt(right, 0, right.Length, out uint rightHeaderSize, out int rightHeaderPos) ||
            leftHeaderSize > (uint)left.Length || rightHeaderSize > (uint)right.Length)
            return false;

        int leftHeaderEnd = (int)leftHeaderSize;
        int rightHeaderEnd = (int)rightHeaderSize;
        int leftDataPos = leftHeaderEnd;
        int rightDataPos = rightHeaderEnd;

        while (leftHeaderPos < leftHeaderEnd && rightHeaderPos < rightHeaderEnd)
        {
            if (!TryReadRecordVarInt(left, leftHeaderPos, leftHeaderEnd, out uint leftType, out int leftTypeBytes) ||
                !TryReadRecordVarInt(right, rightHeaderPos, rightHeaderEnd, out uint rightType, out int rightTypeBytes))
                return false;
            leftHeaderPos += leftTypeBytes;
            rightHeaderPos += rightTypeBytes;

            int leftLength = VdbeMem.SerialTypeLen(leftType);
            int rightLength = VdbeMem.SerialTypeLen(rightType);
            if (leftDataPos + leftLength > left.Length || rightDataPos + rightLength > right.Length)
                return false;

            var leftValue = left.Slice(leftDataPos, leftLength);
            var rightValue = right.Slice(rightDataPos, rightLength);
            if (!SerializedValuesEqual(leftType, leftValue, rightType, rightValue))
                return false;

            leftDataPos += leftLength;
            rightDataPos += rightLength;
        }

        return leftHeaderPos == leftHeaderEnd && rightHeaderPos == rightHeaderEnd;
    }

    private static bool SerializedValuesEqual(
        uint leftType, ReadOnlySpan<byte> left,
        uint rightType, ReadOnlySpan<byte> right)
    {
        if (leftType == 0 || rightType == 0)
            return leftType == 0 && rightType == 0;

        bool leftNumeric = leftType is >= 1 and <= 9;
        bool rightNumeric = rightType is >= 1 and <= 9;
        if (leftNumeric || rightNumeric)
        {
            if (!leftNumeric || !rightNumeric)
                return false;
            if (leftType != 7 && rightType != 7)
                return ReadSerializedInteger(leftType, left) == ReadSerializedInteger(rightType, right);

            double leftNumber = leftType == 7
                ? BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(left))
                : (double)ReadSerializedInteger(leftType, left);
            double rightNumber = rightType == 7
                ? BitConverter.Int64BitsToDouble(BinaryPrimitives.ReadInt64BigEndian(right))
                : (double)ReadSerializedInteger(rightType, right);
            return leftNumber == rightNumber ||
                   (double.IsNaN(leftNumber) && double.IsNaN(rightNumber));
        }

        bool leftText = leftType >= 13 && (leftType & 1) != 0;
        bool rightText = rightType >= 13 && (rightType & 1) != 0;
        if (leftText || rightText)
            return leftText && rightText && left.SequenceEqual(right);

        bool leftBlob = leftType >= 12 && (leftType & 1) == 0;
        bool rightBlob = rightType >= 12 && (rightType & 1) == 0;
        return leftBlob && rightBlob && left.SequenceEqual(right);
    }

    private static long ReadSerializedInteger(uint serialType, ReadOnlySpan<byte> value)
    {
        return serialType switch
        {
            1 => (sbyte)value[0],
            2 => BinaryPrimitives.ReadInt16BigEndian(value),
            3 => ((sbyte)value[0] << 16) | (value[1] << 8) | value[2],
            4 => BinaryPrimitives.ReadInt32BigEndian(value),
            5 => ((long)(sbyte)value[0] << 40) | ((long)value[1] << 32) |
                 ((long)value[2] << 24) | ((long)value[3] << 16) |
                 ((long)value[4] << 8) | value[5],
            6 => BinaryPrimitives.ReadInt64BigEndian(value),
            8 => 0L,
            9 => 1L,
            _ => 0L,
        };
    }

    private static bool ContainsExactSerializedRow(
        List<byte[]> rows,
        List<RowFingerprint>? fingerprints,
        Dictionary<RowFingerprint, int> index,
        RowFingerprint fingerprint,
        byte[] candidate)
        => FindSerializedRow(rows, fingerprints, index, fingerprint, candidate) >= 0;

    private static int FindSerializedRow(
        List<byte[]> rows,
        List<RowFingerprint>? fingerprints,
        Dictionary<RowFingerprint, int> index,
        RowFingerprint fingerprint,
        byte[] candidate)
    {
        if (!index.TryGetValue(fingerprint, out int firstIndex))
            return -1;

        for (int i = firstIndex; i < rows.Count; i++)
        {
            RowFingerprint existing = fingerprints != null && i < fingerprints.Count
                ? fingerprints[i]
                : MakeSerializedRowFingerprint(rows[i]);
            if (existing.Equals(fingerprint) && SerializedRowsEqual(rows[i], candidate))
                return i;
        }

        return -1;
    }

    private static int FindSerializedRow(
        EphemeralRecordArena rows,
        List<RowFingerprint> fingerprints,
        Dictionary<RowFingerprint, int> index,
        RowFingerprint fingerprint,
        ReadOnlySpan<byte> candidate)
    {
        if (!index.TryGetValue(fingerprint, out int firstIndex))
            return -1;

        for (int i = firstIndex; i < rows.Count; i++)
        {
            RowFingerprint existing = i < fingerprints.Count
                ? fingerprints[i]
                : MakeSerializedRowFingerprint(rows.GetSpan(i));
            if (existing.Equals(fingerprint) && SerializedRowsEqual(rows.GetSpan(i), candidate))
                return i;
        }

        return -1;
    }

    private static bool ContainsExactSerializedRow(
        EphemeralRecordArena rows,
        List<RowFingerprint> fingerprints,
        Dictionary<RowFingerprint, int> index,
        RowFingerprint fingerprint,
        ReadOnlySpan<byte> candidate)
        => ContainsExactSerializedRow(
            rows, fingerprints, index, fingerprint, candidate, rows.Count);

    private static bool ContainsExactSerializedRow(
        EphemeralRecordArena rows,
        List<RowFingerprint> fingerprints,
        Dictionary<RowFingerprint, int> index,
        RowFingerprint fingerprint,
        ReadOnlySpan<byte> candidate,
        int rowCount)
    {
        if (!index.TryGetValue(fingerprint, out int firstIndex))
            return false;

        for (int i = firstIndex; i < rowCount; i++)
        {
            RowFingerprint existing = i < fingerprints.Count
                ? fingerprints[i]
                : MakeSerializedRowFingerprint(rows.GetSpan(i));
            if (existing.Equals(fingerprint) && SerializedRowsEqual(rows.GetSpan(i), candidate))
                return true;
        }

        return false;
    }

    private static void BuildSerializedRowIndex(
        List<byte[]> rows,
        List<RowFingerprint>? fingerprints,
        Dictionary<RowFingerprint, int> index)
    {
        index.Clear();
        for (int i = 0; i < rows.Count; i++)
        {
            RowFingerprint fingerprint = fingerprints != null && i < fingerprints.Count
                ? fingerprints[i]
                : MakeSerializedRowFingerprint(rows[i]);
            index.TryAdd(fingerprint, i);
        }
    }

    private static void BuildSerializedRowIndex(
        EphemeralRecordArena rows,
        List<RowFingerprint>? fingerprints,
        Dictionary<RowFingerprint, int> index)
    {
        index.Clear();
        for (int i = 0; i < rows.Count; i++)
        {
            RowFingerprint fingerprint = fingerprints != null && i < fingerprints.Count
                ? fingerprints[i]
                : MakeSerializedRowFingerprint(rows.GetSpan(i));
            index.TryAdd(fingerprint, i);
        }
    }

    private static (byte[] Record, bool Pooled) SerializeMemRowOwned(ReadOnlySpan<Mem> row)
    {
        int nField = row.Length;
        Span<uint> types = nField <= 64 ? stackalloc uint[64] : new uint[nField];
        int dataLen = 0;
        int hdrLen = 0;
        for (int i = 0; i < nField; i++)
        {
            uint t = VdbeMem.SerialType(row[i], 4);
            types[i] = t;
            dataLen += VdbeMem.SerialTypeLen(t);
            hdrLen += VarIntLen(t);
        }

        int hdrTotal = hdrLen + VarIntLen((ulong)(hdrLen + 1));
        int hdrSizeVarintLen = VarIntLen((ulong)hdrTotal);
        if (hdrSizeVarintLen != hdrTotal - hdrLen)
            hdrTotal = hdrLen + hdrSizeVarintLen;

        int totalSize = hdrTotal + dataLen;
        var record = ArrayPool<byte>.Shared.Rent(totalSize);
        bool aliased = false;
        for (int i = 0; i < nField; i++)
        {
            if (object.ReferenceEquals(row[i].Z, record))
            {
                aliased = true;
                break;
            }
        }
        if (aliased)
        {
            record = new byte[totalSize];
        }
        var span = record.AsSpan();
        int pos = WriteVarint(span, (ulong)hdrTotal);
        for (int i = 0; i < nField; i++) pos += WriteVarint(span.Slice(pos), types[i]);
        for (int i = 0; i < nField; i++) pos += VdbeMem.SerialPut(span.Slice(pos), row[i], types[i]);
        return (record, !aliased);
    }

    private static EphemeralRecordSlice SerializeMemRowToArena(
        ReadOnlySpan<Mem> row,
        EphemeralRecordArena arena)
    {
        int nField = row.Length;
        Span<uint> types = nField <= 64 ? stackalloc uint[64] : new uint[nField];
        int dataLen = 0;
        int hdrLen = 0;
        for (int i = 0; i < nField; i++)
        {
            uint type = VdbeMem.SerialType(row[i], 4);
            types[i] = type;
            dataLen += VdbeMem.SerialTypeLen(type);
            hdrLen += VarIntLen(type);
        }

        int hdrTotal = hdrLen + VarIntLen((ulong)(hdrLen + 1));
        int hdrSizeVarintLen = VarIntLen((ulong)hdrTotal);
        if (hdrSizeVarintLen != hdrTotal - hdrLen)
            hdrTotal = hdrLen + hdrSizeVarintLen;

        var record = arena.Allocate(hdrTotal + dataLen);
        Span<byte> destination = record.WritableSpan;
        int pos = WriteVarint(destination, (ulong)hdrTotal);
        for (int i = 0; i < nField; i++)
            pos += WriteVarint(destination.Slice(pos), types[i]);
        for (int i = 0; i < nField; i++)
            pos += VdbeMem.SerialPut(destination.Slice(pos), row[i], types[i]);
        return record;
    }
}
