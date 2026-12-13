using System.Buffers;
using System.Runtime.CompilerServices;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;

namespace SatsaviDB.Storage;

internal static class PersistentIndexStore
{
    private static readonly ConditionalWeakTable<IndexInfo, KeyInfo> KeyInfoCache = new();

    internal static bool CanUseNativeCursor(BtCursor? cursor, IndexInfo? index)
        => cursor != null && index != null && !cursor.CurIntKey;

    internal static KeyInfo CreateKeyInfo(IndexInfo index)
        => KeyInfoCache.GetValue(index, static cachedIndex =>
        {
            var sortFlags = new byte[cachedIndex.Descending.Count];
            for (int i = 0; i < sortFlags.Length; i++)
                sortFlags[i] = cachedIndex.Descending[i] ? (byte)1 : (byte)0;
            return new KeyInfo
            {
                NKeyField = (ushort)cachedIndex.Columns.Count,
                NAllField = (ushort)(cachedIndex.Columns.Count + 1),
                SortFlags = sortFlags,
                Comparer = (left, right) => CompareRecords(left, right, cachedIndex),
            };
        });

    internal static ResultCode Upsert(BtCursor cursor, ReadOnlySpan<Mem> keys, long rowid)
    {
        byte[] record = RentEncodedRecordWithRowid(keys, rowid, out int recordLength);
        try
        {
            if (cursor.CurIntKey)
            {
                return cursor.Insert(new BtreePayload
                {
                    NKey = rowid,
                    PData = record,
                    NData = recordLength,
                }, 0, 0);
            }

            return cursor.Insert(new BtreePayload
            {
                NKey = recordLength,
                PKey = record,
            }, 0, 0);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(record);
        }
    }

    internal static ResultCode Delete(BtCursor cursor, ReadOnlySpan<Mem> keys, long rowid)
    {
        ResultCode rc;
        int result;
        if (cursor.CurIntKey)
        {
            rc = cursor.TableMoveto(rowid, 0, out result);
        }
        else
        {
            byte[] record = RentEncodedRecordWithRowid(keys, rowid, out int recordLength);
            try
            {
                rc = cursor.BlobMoveto(record.AsSpan(0, recordLength), out result);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(record);
            }
        }
        if (rc != ResultCode.OK)
            return rc;
        if (result != 0)
            return ResultCode.NotFound;
        return cursor.Delete(0);
    }

    internal static ResultCode Load(BTree tree, IndexInfo index)
        => LoadCore(tree, index, int.MaxValue, out _);

    internal static ResultCode LoadBounded(BTree tree, IndexInfo index, int maxEntries, out bool loaded)
        => LoadCore(tree, index, maxEntries, out loaded);

    private static ResultCode LoadCore(BTree tree, IndexInfo index, int maxEntries, out bool loaded)
    {
        loaded = false;
        index.Entries.Clear();
        if (index.RootPage <= 0)
        {
            loaded = true;
            return ResultCode.OK;
        }

        var rc = tree.OpenCursor(out var cursor, (uint)index.RootPage, wrFlag: false,
            keyInfo: CreateKeyInfo(index));
        if (rc != ResultCode.OK || cursor == null)
            return rc;

        try
        {
            rc = cursor.First(out int empty);
            if (rc != ResultCode.OK)
                return rc;
            if (empty != 0)
            {
                index.MarkStorageCurrent();
                loaded = true;
                return ResultCode.OK;
            }

            while (!cursor.Eof())
            {
                if (index.Entries.Count >= maxEntries)
                {
                    index.MarkStorageStale();
                    return ResultCode.OK;
                }

                uint size = cursor.PayloadSize();
                if (size == 0 || size > int.MaxValue)
                    return ResultCode.Corrupt;
                byte[] payload = GC.AllocateUninitializedArray<byte>((int)size);
                rc = cursor.Payload(0, size, payload);
                if (rc != ResultCode.OK)
                    return rc;

                var fields = DecodeRecord(payload);
                if (fields.Length != index.Columns.Count + 1 ||
                    (fields[^1].Flags & MemFlags.Int) == 0)
                    return ResultCode.Corrupt;

                long rowid = fields[^1].I;
                var keys = new Mem[fields.Length - 1];
                Array.Copy(fields, keys, keys.Length);
                var entry = new IndexEntry(keys, rowid);
                int position = index.FindInsertPos(keys, rowid, keys.Length);
                if (position == index.Entries.Count)
                    index.Entries.Add(entry);
                else
                    index.Entries.Insert(position, entry);

                rc = cursor.Next(0);
                if (rc != ResultCode.OK)
                    return rc;
            }
        }
        finally
        {
            cursor.Close();
        }

        index.InvalidateExactKeyCache();
        index.MarkStorageCurrent();
        loaded = true;
        return ResultCode.OK;
    }

    internal static ResultCode FindOutOfOrderEntry(BTree tree, IndexInfo index, out long entryNumber)
    {
        entryNumber = -1;
        if (index.RootPage <= 0)
            return ResultCode.OK;

        var rc = tree.OpenCursor(out var cursor, (uint)index.RootPage, wrFlag: false, keyInfo: CreateKeyInfo(index));
        if (rc != ResultCode.OK || cursor == null)
            return rc;

        byte[] previous = Array.Empty<byte>();
        byte[] current = Array.Empty<byte>();
        int previousLength = -1;
        try
        {
            rc = cursor.First(out int empty);
            if (rc != ResultCode.OK || empty != 0)
                return rc;

            for (long number = 0; !cursor.Eof(); number++)
            {
                uint size = cursor.PayloadSize();
                if (size == 0 || size > int.MaxValue)
                    return ResultCode.Corrupt;
                if (current.Length < size)
                {
                    ArrayPool<byte>.Shared.Return(current);
                    current = ArrayPool<byte>.Shared.Rent((int)size);
                }
                rc = cursor.Payload(0, size, current);
                if (rc != ResultCode.OK)
                    return rc;
                if (previousLength >= 0 &&
                    CompareRecords(previous.AsSpan(0, previousLength), current.AsSpan(0, (int)size), index) >= 0)
                {
                    entryNumber = number;
                    return ResultCode.OK;
                }

                (previous, current) = (current, previous);
                previousLength = (int)size;
                rc = cursor.Next(0);
                if (rc != ResultCode.OK)
                    return rc;
            }
            return ResultCode.OK;
        }
        finally
        {
            cursor.Close();
            ArrayPool<byte>.Shared.Return(previous);
            ArrayPool<byte>.Shared.Return(current);
        }
    }

    internal static ResultCode ReadCurrent(BtCursor cursor, IndexInfo index, out IndexEntry entry,
        Mem[]? reusableKeys = null)
    {
        entry = default;
        if (cursor.Eof()) return ResultCode.NotFound;
        if (cursor.TryGetLocalPayload(out ReadOnlySpan<byte> localPayload))
        {
            return TryDecodeIndexEntry(localPayload, index.Columns.Count,
                reusableKeys, out entry)
                ? ResultCode.OK
                : ResultCode.Corrupt;
        }

        uint size = cursor.PayloadSize();
        if (size == 0 || size > int.MaxValue) return ResultCode.Corrupt;
        byte[] payload = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            var rc = cursor.Payload(0, size, payload);
            if (rc != ResultCode.OK) return rc;
            return TryDecodeIndexEntry(payload.AsSpan(0, (int)size),
                index.Columns.Count, reusableKeys, out entry)
                ? ResultCode.OK
                : ResultCode.Corrupt;
        }
        finally { ArrayPool<byte>.Shared.Return(payload); }
    }

    internal static ResultCode CompareCurrentPrefix(
        BtCursor cursor,
        IndexInfo index,
        ReadOnlySpan<Mem> registers,
        int keyBase,
        int keyCount,
        out int comparison)
    {
        comparison = 0;
        if (keyCount <= 0 || keyBase < 0 || keyBase > registers.Length - keyCount ||
            keyCount > index.Columns.Count)
            return ResultCode.Misuse;

        if (cursor.TryGetLocalPayload(out ReadOnlySpan<byte> localPayload))
            return Decode(localPayload, index, registers, keyBase, keyCount,
                out comparison);

        uint size = cursor.PayloadSize();
        if (size == 0) return ResultCode.Corrupt;
        if (size > int.MaxValue) return ResultCode.TooBig;

        byte[] payload = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            var rc = cursor.Payload(0, size, payload);
            if (rc != ResultCode.OK) return rc;
            return Decode(payload.AsSpan(0, (int)size), index, registers,
                keyBase, keyCount, out comparison);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }

        static ResultCode Decode(ReadOnlySpan<byte> record, IndexInfo index,
            ReadOnlySpan<Mem> registers, int keyBase, int keyCount, out int comparison)
        {
            comparison = 0;
            int expected = index.Columns.Count + 1;
            uint[]? rentedTypes = null;
            Span<uint> types = expected <= 32
                ? stackalloc uint[expected]
                : (rentedTypes = ArrayPool<uint>.Shared.Rent(expected));
            try
            {
                if (!TryParseRecordHeader(record, types, out int count, out int dataOffset) ||
                    count != expected)
                    return ResultCode.Corrupt;
                for (int i = 0; i < keyCount; i++)
                {
                    if (!TryDecodeField(record, types[i], ref dataOffset, out Mem current))
                        return ResultCode.Corrupt;
                    comparison = index.CompareKeyField(in current, in registers[keyBase + i], i);
                    if (comparison == 0) continue;
                    if (i < index.Descending.Count && index.Descending[i])
                        comparison = -comparison;
                    return ResultCode.OK;
                }
                return ResultCode.OK;
            }
            finally
            {
                if (rentedTypes != null) ArrayPool<uint>.Shared.Return(rentedTypes);
            }
        }
    }

    internal static ResultCode ReadCurrentRowid(
        BtCursor cursor,
        int keyCount,
        out long rowid)
    {
        rowid = 0;
        if (keyCount < 0) return ResultCode.Misuse;

        if (cursor.TryGetLocalPayload(out ReadOnlySpan<byte> localPayload))
            return Decode(localPayload, keyCount, out rowid);

        uint size = cursor.PayloadSize();
        if (size == 0) return ResultCode.Corrupt;
        if (size > int.MaxValue) return ResultCode.TooBig;

        byte[] payload = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            var rc = cursor.Payload(0, size, payload);
            if (rc != ResultCode.OK) return rc;
            return Decode(payload.AsSpan(0, (int)size), keyCount, out rowid);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }

        static ResultCode Decode(ReadOnlySpan<byte> record, int keyCount,
            out long rowid)
        {
            rowid = 0;
            int expected = keyCount + 1;
            uint[]? rentedTypes = null;
            Span<uint> types = expected <= 32
                ? stackalloc uint[expected]
                : (rentedTypes = ArrayPool<uint>.Shared.Rent(expected));
            try
            {
                if (!TryParseRecordHeader(record, types, out int count, out int dataOffset) ||
                    count != expected)
                    return ResultCode.Corrupt;
                for (int i = 0; i < keyCount; i++)
                {
                    int length = VdbeMem.SerialTypeLen(types[i]);
                    if (dataOffset > record.Length - length) return ResultCode.Corrupt;
                    dataOffset += length;
                }
                Mem rowidValue = default;
                if (!TryDecodeField(record, types[keyCount], ref dataOffset, out rowidValue) ||
                    (rowidValue.Flags & MemFlags.Int) == 0)
                    return ResultCode.Corrupt;
                rowid = rowidValue.I;
                return ResultCode.OK;
            }
            finally
            {
                if (rentedTypes != null) ArrayPool<uint>.Shared.Return(rentedTypes);
            }
        }
    }

    internal static ResultCode CompareCurrentPrefixAndReadRowid(
        BtCursor cursor,
        IndexInfo index,
        ReadOnlySpan<Mem> registers,
        int keyBase,
        int keyCount,
        out int comparison,
        out long rowid)
    {
        comparison = 0;
        rowid = 0;
        if (keyCount <= 0 || keyBase < 0 || keyBase > registers.Length - keyCount ||
            keyCount > index.Columns.Count)
            return ResultCode.Misuse;

        if (cursor.TryGetLocalPayload(out ReadOnlySpan<byte> localPayload))
            return Decode(localPayload, index, registers, keyBase, keyCount,
                out comparison, out rowid);

        uint size = cursor.PayloadSize();
        if (size == 0) return ResultCode.Corrupt;
        if (size > int.MaxValue) return ResultCode.TooBig;

        byte[] payload = ArrayPool<byte>.Shared.Rent((int)size);
        try
        {
            var rc = cursor.Payload(0, size, payload);
            if (rc != ResultCode.OK) return rc;
            return Decode(payload.AsSpan(0, (int)size), index, registers,
                keyBase, keyCount, out comparison, out rowid);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }

        static ResultCode Decode(ReadOnlySpan<byte> record, IndexInfo index,
            ReadOnlySpan<Mem> registers, int keyBase, int keyCount, out int comparison,
            out long rowid)
        {
            comparison = 0;
            rowid = 0;
            int expected = index.Columns.Count + 1;
            uint[]? rentedTypes = null;
            Span<uint> types = expected <= 32
                ? stackalloc uint[expected]
                : (rentedTypes = ArrayPool<uint>.Shared.Rent(expected));
            try
            {
                if (!TryParseRecordHeader(record, types, out int count, out int dataOffset) ||
                    count != expected)
                    return ResultCode.Corrupt;

                for (int i = 0; i < index.Columns.Count; i++)
                {
                    if (i < keyCount)
                    {
                        if (!TryDecodeField(record, types[i], ref dataOffset, out Mem current))
                            return ResultCode.Corrupt;
                        if (comparison == 0)
                        {
                            comparison = index.CompareKeyField(
                                in current, in registers[keyBase + i], i);
                            if (comparison != 0 &&
                                i < index.Descending.Count && index.Descending[i])
                                comparison = -comparison;
                        }
                    }
                    else
                    {
                        int length = VdbeMem.SerialTypeLen(types[i]);
                        if (dataOffset > record.Length - length) return ResultCode.Corrupt;
                        dataOffset += length;
                    }
                }

                Mem rowidValue = default;
                if (!TryDecodeField(record, types[^1], ref dataOffset, out rowidValue) ||
                    (rowidValue.Flags & MemFlags.Int) == 0)
                    return ResultCode.Corrupt;
                rowid = rowidValue.I;
                return ResultCode.OK;
            }
            finally
            {
                if (rentedTypes != null) ArrayPool<uint>.Shared.Return(rentedTypes);
            }
        }
    }

    private const long MaxExactRealSuccessorInteger = 1L << 52;

    internal static ResultCode SeekPrefix(BtCursor cursor, IndexInfo index, Mem[] registers,
        int keyBase, int keyCount, bool strictGreater, out bool found)
    {
        found = false;
        if (keyCount <= 0 || keyBase < 0 || keyBase > registers.Length - keyCount)
            return ResultCode.Misuse;

        ref Mem lastPrefix = ref registers[keyBase + keyCount - 1];
        bool ascendingIntegerPrefix = strictGreater &&
            keyCount <= index.Columns.Count &&
            (index.Descending.Count <= keyCount - 1 || !index.Descending[keyCount - 1]) &&
            lastPrefix.Flags == MemFlags.Int &&
            lastPrefix.I > -MaxExactRealSuccessorInteger &&
            lastPrefix.I < MaxExactRealSuccessorInteger;
        if (ascendingIntegerPrefix)
        {
            long integerPrefix = lastPrefix.I;
            double savedReal = lastPrefix.R;
            lastPrefix.Flags = MemFlags.Real;
            lastPrefix.R = Math.BitIncrement((double)integerPrefix);
            try
            {
                return SeekEncodedPrefix(cursor,
                    registers.AsSpan(keyBase, keyCount), out found);
            }
            finally
            {
                lastPrefix.Flags = MemFlags.Int;
                lastPrefix.I = integerPrefix;
                lastPrefix.R = savedReal;
            }
        }

        var rc = SeekEncodedPrefix(cursor, registers.AsSpan(keyBase, keyCount), out found);
        if (rc != ResultCode.OK || !found || !strictGreater) return rc;

        while (!cursor.Eof())
        {
            rc = CompareCurrentPrefix(cursor, index, registers, keyBase,
                keyCount, out int comparison);
            if (rc != ResultCode.OK) return rc;
            if (comparison > 0)
            {
                found = true;
                return ResultCode.OK;
            }
            rc = cursor.Next(0);
            if (rc != ResultCode.OK) return rc;
        }
        found = false;
        return ResultCode.OK;
    }

    internal static ResultCode HasPrefixConflict(BtCursor cursor, IndexInfo index,
        ReadOnlySpan<Mem> keys, long excludedRowid, out bool conflict)
        => HasPrefixConflict(cursor, index, keys, excludedRowid, out conflict, out _);

    internal static ResultCode HasPrefixConflict(BtCursor cursor, IndexInfo index,
        ReadOnlySpan<Mem> keys, long excludedRowid, out bool conflict, out long conflictingRowid)
    {
        conflict = false;
        conflictingRowid = 0;
        if (keys.Length == 0) return ResultCode.OK;
        var rc = SeekEncodedPrefix(cursor, keys, out bool found);
        if (rc != ResultCode.OK || !found) return rc;
        rc = CompareCurrentPrefixAndReadRowid(cursor, index, keys, 0,
            keys.Length, out int comparison, out long rowid);
        if (rc == ResultCode.NotFound) return ResultCode.OK;
        if (rc != ResultCode.OK) return rc;
        if (comparison != 0) return ResultCode.OK;
        conflict = rowid != excludedRowid;
        conflictingRowid = rowid;
        return ResultCode.OK;
    }

    internal static int ComparePrefix(IndexInfo index, Mem[] current, Mem[] search,
        int keyBase, int keyCount)
    {
        int count = Math.Min(keyCount, Math.Min(current.Length, search.Length - keyBase));
        for (int i = 0; i < count; i++)
        {
            int comparison = index.CompareKeyField(in current[i], in search[keyBase + i], i);
            if (comparison == 0) continue;
            return i < index.Descending.Count && index.Descending[i] ? -comparison : comparison;
        }
        return 0;
    }

    private static ResultCode SeekEncodedPrefix(
        BtCursor cursor,
        ReadOnlySpan<Mem> fields,
        out bool found)
    {
        const int StackKeyCapacity = 256;
        Span<byte> stackKey = stackalloc byte[StackKeyCapacity];
        if (TryEncodeRecord(fields, stackKey, out int recordLength))
            return cursor.BlobSeekLowerBound(stackKey[..recordLength], strictGreater: false, out found);

        byte[] rented = ArrayPool<byte>.Shared.Rent(recordLength);
        try
        {
            if (!TryEncodeRecord(fields, rented, out recordLength))
            {
                found = false;
                return ResultCode.TooBig;
            }
            return cursor.BlobSeekLowerBound(rented.AsSpan(0, recordLength), strictGreater: false, out found);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool TryEncodeRecord(
        ReadOnlySpan<Mem> fields,
        Span<byte> destination,
        out int recordLength)
    {
        uint[]? rentedTypes = null;
        Span<uint> types = fields.Length <= 32
            ? stackalloc uint[fields.Length]
            : (rentedTypes = ArrayPool<uint>.Shared.Rent(fields.Length));
        int dataLength = 0;
        int headerFieldsLength = 0;
        try
        {
            for (int i = 0; i < fields.Length; i++)
            {
                uint type = VdbeMem.SerialType(fields[i], 4);
                types[i] = type;
                dataLength += VdbeMem.SerialTypeLen(type);
                headerFieldsLength += VarIntLength(type);
            }

            int headerLength = headerFieldsLength + VarIntLength((ulong)(headerFieldsLength + 1));
            int headerVarintLength = VarIntLength((ulong)headerLength);
            if (headerVarintLength != headerLength - headerFieldsLength)
                headerLength = headerFieldsLength + headerVarintLength;

            recordLength = headerLength + dataLength;
            if (destination.Length < recordLength)
                return false;

            int position = BTree.WriteVarIntStatic(destination, (ulong)headerLength);
            for (int i = 0; i < fields.Length; i++)
                position += BTree.WriteVarIntStatic(destination[position..], types[i]);
            for (int i = 0; i < fields.Length; i++)
                position += VdbeMem.SerialPut(destination[position..], fields[i], types[i]);
            return true;
        }
        finally
        {
            if (rentedTypes != null)
                ArrayPool<uint>.Shared.Return(rentedTypes);
        }
    }

    private static byte[] RentEncodedRecordWithRowid(
        ReadOnlySpan<Mem> keys,
        long rowid,
        out int recordLength)
    {
        int fieldCount = keys.Length + 1;
        Span<uint> types = fieldCount <= 32
            ? stackalloc uint[fieldCount]
            : new uint[fieldCount];
        int dataLength = 0;
        int headerFieldsLength = 0;
        for (int i = 0; i < keys.Length; i++)
        {
            uint type = VdbeMem.SerialType(keys[i], 4);
            types[i] = type;
            dataLength += VdbeMem.SerialTypeLen(type);
            headerFieldsLength += VarIntLength(type);
        }

        Mem rowidValue = default;
        rowidValue.SetInt64(rowid);
        uint rowidType = VdbeMem.SerialType(rowidValue, 4);
        types[^1] = rowidType;
        dataLength += VdbeMem.SerialTypeLen(rowidType);
        headerFieldsLength += VarIntLength(rowidType);

        int headerLength = headerFieldsLength + VarIntLength((ulong)(headerFieldsLength + 1));
        int headerVarintLength = VarIntLength((ulong)headerLength);
        if (headerVarintLength != headerLength - headerFieldsLength)
            headerLength = headerFieldsLength + headerVarintLength;

        recordLength = headerLength + dataLength;
        byte[] record = ArrayPool<byte>.Shared.Rent(recordLength);
        int position = BTree.WriteVarIntStatic(record, (ulong)headerLength);
        for (int i = 0; i < types.Length; i++)
            position += BTree.WriteVarIntStatic(record.AsSpan(position), types[i]);
        for (int i = 0; i < keys.Length; i++)
            position += VdbeMem.SerialPut(record.AsSpan(position), keys[i], types[i]);
        VdbeMem.SerialPut(record.AsSpan(position), rowidValue, rowidType);
        return record;
    }

    internal static byte[] EncodeRecord(ReadOnlySpan<Mem> fields)
    {
        TryEncodeRecord(fields, Span<byte>.Empty, out int length);
        var record = new byte[length];
        TryEncodeRecord(fields, record, out _);
        return record;
    }

    internal static Mem[] DecodeRecord(ReadOnlySpan<byte> record)
    {
        int position = 0;
        if (!TryReadVarint(record, ref position, out uint headerLength) ||
            headerLength > record.Length || position > headerLength)
            return Array.Empty<Mem>();

        int maximumTypeCount = (int)headerLength - position;
        uint[]? rentedTypes = null;
        Span<uint> types = maximumTypeCount <= 32
            ? stackalloc uint[maximumTypeCount]
            : (rentedTypes = ArrayPool<uint>.Shared.Rent(maximumTypeCount));
        int typeCount = 0;
        try
        {
            while (position < headerLength)
            {
                if (!TryReadVarint(record, ref position, out uint type))
                    return Array.Empty<Mem>();
                types[typeCount++] = type;
            }

            int dataOffset = (int)headerLength;
            var fields = new Mem[typeCount];
            for (int i = 0; i < typeCount; i++)
            {
                int length = VdbeMem.SerialTypeLen(types[i]);
                if (dataOffset > record.Length - length)
                    return Array.Empty<Mem>();
                VdbeMem.SerialGet(record.Slice(dataOffset, length), types[i], ref fields[i]);
                dataOffset += length;
            }
            return fields;
        }
        finally
        {
            if (rentedTypes != null)
                ArrayPool<uint>.Shared.Return(rentedTypes, clearArray: false);
        }
    }

    private static bool TryDecodeIndexEntry(ReadOnlySpan<byte> record,
        int keyCount, Mem[]? reusableKeys, out IndexEntry entry)
    {
        entry = default;
        int expected = keyCount + 1;
        uint[]? rented = null;
        Span<uint> types = expected <= 32
            ? stackalloc uint[expected]
            : (rented = ArrayPool<uint>.Shared.Rent(expected));
        try
        {
            if (!TryParseRecordHeader(record, types, out int count,
                out int dataOffset) || count != expected)
                return false;
            var keys = reusableKeys is { Length: var reusableLength } && reusableLength == keyCount
                ? reusableKeys
                : new Mem[keyCount];
            for (int i = 0; i < expected; i++)
            {
                int length = VdbeMem.SerialTypeLen(types[i]);
                if (dataOffset > record.Length - length) return false;
                if (i < keyCount)
                    VdbeMem.SerialGet(record.Slice(dataOffset, length), types[i],
                        ref keys[i]);
                else
                {
                    Mem rowid = default;
                    VdbeMem.SerialGet(record.Slice(dataOffset, length), types[i],
                        ref rowid);
                    if ((rowid.Flags & MemFlags.Int) == 0) return false;
                    entry = new IndexEntry(keys, rowid.I);
                }
                dataOffset += length;
            }
            return true;
        }
        finally
        {
            if (rented != null) ArrayPool<uint>.Shared.Return(rented);
        }
    }

    private static int CompareRecords(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, IndexInfo index)
    {
        int expected = index.Columns.Count + 1;
        int leftHeaderPosition = 0;
        int rightHeaderPosition = 0;
        if (!TryReadVarint(left, ref leftHeaderPosition, out uint leftHeaderLength) ||
            !TryReadVarint(right, ref rightHeaderPosition, out uint rightHeaderLength) ||
            leftHeaderLength > left.Length || rightHeaderLength > right.Length ||
            leftHeaderPosition > leftHeaderLength || rightHeaderPosition > rightHeaderLength)
        {
            return left.SequenceCompareTo(right);
        }

        int leftOffset = (int)leftHeaderLength;
        int rightOffset = (int)rightHeaderLength;
        int comparedFields = 0;
        while (comparedFields < index.Columns.Count &&
               leftHeaderPosition < leftHeaderLength &&
               rightHeaderPosition < rightHeaderLength)
        {
            if (!TryReadVarint(left, ref leftHeaderPosition, out uint leftType) ||
                !TryReadVarint(right, ref rightHeaderPosition, out uint rightType))
            {
                return left.SequenceCompareTo(right);
            }

            Mem leftValue = default;
            Mem rightValue = default;
            if (!TryDecodeField(left, leftType, ref leftOffset, out leftValue) ||
                !TryDecodeField(right, rightType, ref rightOffset, out rightValue))
            {
                leftValue.Release();
                rightValue.Release();
                return left.SequenceCompareTo(right);
            }

            int comparison;
            try
            {
                comparison = index.CompareKeyField(in leftValue, in rightValue, comparedFields);
            }
            finally
            {
                leftValue.Release();
                rightValue.Release();
            }
            if (comparison != 0)
                return comparedFields < index.Descending.Count && index.Descending[comparedFields]
                    ? -comparison
                    : comparison;
            comparedFields++;
        }

        if (!TryCountRemainingTypes(left, leftHeaderPosition, (int)leftHeaderLength,
                comparedFields, expected, out int leftCount) ||
            !TryCountRemainingTypes(right, rightHeaderPosition, (int)rightHeaderLength,
                comparedFields, expected, out int rightCount) ||
            leftCount == 0 || rightCount == 0)
        {
            return left.SequenceCompareTo(right);
        }

        if (leftCount != rightCount)
            return leftCount.CompareTo(rightCount);
        if (leftCount != expected)
            return 0;

        if (!TryReadVarint(left, ref leftHeaderPosition, out uint leftRowidType) ||
            !TryReadVarint(right, ref rightHeaderPosition, out uint rightRowidType) ||
            leftHeaderPosition != leftHeaderLength ||
            rightHeaderPosition != rightHeaderLength ||
            !TryDecodeField(left, leftRowidType, ref leftOffset, out Mem leftRowid) ||
            !TryDecodeField(right, rightRowidType, ref rightOffset, out Mem rightRowid))
        {
            return left.SequenceCompareTo(right);
        }
        return IndexInfo.CompareMemVal(in leftRowid, in rightRowid);

        static bool TryCountRemainingTypes(ReadOnlySpan<byte> record, int position,
            int headerLength, int count, int maximum, out int total)
        {
            while (position < headerLength)
            {
                if (count >= maximum || !TryReadVarint(record, ref position, out _))
                {
                    total = 0;
                    return false;
                }
                count++;
            }
            total = count;
            return position == headerLength;
        }
    }


    private static bool TryParseRecordHeader(ReadOnlySpan<byte> record,
        Span<uint> types, out int count, out int dataOffset)
    {
        count = 0;
        dataOffset = 0;
        int position = 0;
        if (!TryReadVarint(record, ref position, out uint headerLength) ||
            headerLength > record.Length || position > headerLength)
            return false;
        while (position < headerLength)
        {
            if (count >= types.Length ||
                !TryReadVarint(record, ref position, out types[count]))
                return false;
            count++;
        }
        dataOffset = (int)headerLength;
        return true;
    }

    private static bool TryDecodeField(ReadOnlySpan<byte> record, uint type,
        ref int dataOffset, out Mem value)
    {
        value = default;
        int length = VdbeMem.SerialTypeLen(type);
        if (dataOffset > record.Length - length) return false;
        VdbeMem.SerialGet(record.Slice(dataOffset, length), type, ref value);
        dataOffset += length;
        return true;
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int position, out uint value)
    {
        ulong result = 0;
        for (int i = 0; i < 9 && position < data.Length; i++)
        {
            byte current = data[position++];
            if (i == 8)
            {
                result = (result << 8) | current;
                value = (uint)result;
                return result <= uint.MaxValue;
            }
            result = (result << 7) | (uint)(current & 0x7f);
            if ((current & 0x80) == 0)
            {
                value = (uint)result;
                return result <= uint.MaxValue;
            }
        }
        value = 0;
        return false;
    }

    private static int VarIntLength(ulong value)
    {
        int length = 1;
        while (value > 0x7f && length < 9)
        {
            value >>= 7;
            length++;
        }
        return length;
    }
}
