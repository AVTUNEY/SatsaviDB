using SatsaviDB.Compiler;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Storage;

internal static class PersistentIndexStore
{
    internal static bool CanUseNativeCursor(BtCursor? cursor, IndexInfo? index)
        => cursor != null && index != null && !cursor.CurIntKey;

    internal static KeyInfo CreateKeyInfo(IndexInfo index)
        => new()
        {
            NKeyField = (ushort)index.Columns.Count,
            NAllField = (ushort)(index.Columns.Count + 1),
            SortFlags = index.Descending.Select(static descending => (byte)(descending ? 1 : 0)).ToArray(),
            Comparer = (left, right) => CompareRecords(left, right, index),
        };

    internal static ResultCode Upsert(BtCursor cursor, ReadOnlySpan<Mem> keys, long rowid)
    {
        byte[] record = EncodeRecordWithRowid(keys, rowid);
        if (cursor.CurIntKey)
        {
            return cursor.Insert(new BtreePayload
            {
                NKey = rowid,
                PData = record,
                NData = record.Length,
            }, 0, 0);
        }

        return cursor.Insert(new BtreePayload
        {
            NKey = record.Length,
            PKey = record,
        }, 0, 0);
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
            byte[] record = EncodeRecordWithRowid(keys, rowid);
            rc = cursor.BlobMoveto(record, out result);
            if (rc == ResultCode.OK && result != 0)
            {
                rc = cursor.First(out int empty);
                if (rc != ResultCode.OK) return rc;
                result = -1;
                while (empty == 0 && !cursor.Eof())
                {
                    uint size = cursor.PayloadSize();
                    if (size > int.MaxValue) return ResultCode.TooBig;
                    byte[] existing = GC.AllocateUninitializedArray<byte>((int)size);
                    rc = cursor.Payload(0, size, existing);
                    if (rc != ResultCode.OK) return rc;
                    Mem[] existingFields = DecodeRecord(existing);
                    if (existingFields.Length > 0 &&
                        (existingFields[^1].Flags & MemFlags.Int) != 0 &&
                        existingFields[^1].I == rowid)
                    {
                        result = 0;
                        break;
                    }
                    rc = cursor.Next(0);
                    if (rc != ResultCode.OK) return rc;
                }
            }
        }
        if (rc != ResultCode.OK)
            return rc;
        if (result != 0)
            return ResultCode.NotFound;
        return cursor.Delete(0);
    }

    internal static ResultCode Load(BTree tree, IndexInfo index)
    {
        index.Entries.Clear();
        if (index.RootPage <= 0)
            return ResultCode.OK;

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
                return ResultCode.OK;
            }

            while (!cursor.Eof())
            {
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
        return ResultCode.OK;
    }

    internal static ResultCode ReadCurrent(BtCursor cursor, IndexInfo index, out IndexEntry entry)
    {
        entry = default;
        if (cursor.Eof()) return ResultCode.NotFound;
        uint size = cursor.PayloadSize();
        if (size == 0 || size > int.MaxValue) return ResultCode.Corrupt;
        byte[] payload = GC.AllocateUninitializedArray<byte>((int)size);
        var rc = cursor.Payload(0, size, payload);
        if (rc != ResultCode.OK) return rc;
        Mem[] fields = DecodeRecord(payload);
        if (fields.Length != index.Columns.Count + 1 ||
            (fields[^1].Flags & MemFlags.Int) == 0)
            return ResultCode.Corrupt;
        var keys = new Mem[fields.Length - 1];
        Array.Copy(fields, keys, keys.Length);
        entry = new IndexEntry(keys, fields[^1].I);
        return ResultCode.OK;
    }

    internal static ResultCode SeekPrefix(BtCursor cursor, IndexInfo index, Mem[] registers,
        int keyBase, int keyCount, bool strictGreater, out bool found)
    {
        found = false;
        if (keyCount <= 0 || keyBase < 0 || keyBase > registers.Length - keyCount)
            return ResultCode.Misuse;
        byte[] search = EncodeRecord(registers.AsSpan(keyBase, keyCount));
        var rc = cursor.BlobSeekLowerBound(search, strictGreater: false, out found);
        if (rc != ResultCode.OK || !found || !strictGreater) return rc;

        while (!cursor.Eof())
        {
            rc = ReadCurrent(cursor, index, out var entry);
            if (rc != ResultCode.OK) return rc;
            if (ComparePrefix(index, entry.Keys, registers, keyBase, keyCount) > 0)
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
    {
        conflict = false;
        if (keys.Length == 0) return ResultCode.OK;
        byte[] search = EncodeRecord(keys);
        var rc = cursor.BlobSeekLowerBound(search, strictGreater: false, out bool found);
        if (rc != ResultCode.OK || !found) return rc;
        rc = ReadCurrent(cursor, index, out var entry);
        if (rc == ResultCode.NotFound) return ResultCode.OK;
        if (rc != ResultCode.OK) return rc;
        if (entry.Keys.Length < keys.Length) return ResultCode.Corrupt;
        for (int i = 0; i < keys.Length; i++)
        {
            if (IndexInfo.CompareMemVal(in entry.Keys[i], in keys[i]) != 0)
                return ResultCode.OK;
        }
        conflict = entry.Rowid != excludedRowid;
        return ResultCode.OK;
    }

    internal static int ComparePrefix(IndexInfo index, Mem[] current, Mem[] search,
        int keyBase, int keyCount)
    {
        int count = Math.Min(keyCount, Math.Min(current.Length, search.Length - keyBase));
        for (int i = 0; i < count; i++)
        {
            int comparison = IndexInfo.CompareMemVal(in current[i], in search[keyBase + i]);
            if (comparison == 0) continue;
            return i < index.Descending.Count && index.Descending[i] ? -comparison : comparison;
        }
        return 0;
    }

    private static byte[] EncodeRecord(ReadOnlySpan<Mem> fields)
    {
        Span<uint> types = fields.Length <= 32
            ? stackalloc uint[fields.Length]
            : new uint[fields.Length];
        int dataLength = 0;
        int headerFieldsLength = 0;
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

        byte[] record = GC.AllocateUninitializedArray<byte>(headerLength + dataLength);
        int position = BTree.WriteVarIntStatic(record, (ulong)headerLength);
        for (int i = 0; i < types.Length; i++)
            position += BTree.WriteVarIntStatic(record.AsSpan(position), types[i]);
        for (int i = 0; i < types.Length; i++)
            position += VdbeMem.SerialPut(record.AsSpan(position), fields[i], types[i]);
        return record;
    }

    private static byte[] EncodeRecordWithRowid(ReadOnlySpan<Mem> keys, long rowid)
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

        byte[] record = GC.AllocateUninitializedArray<byte>(headerLength + dataLength);
        int position = BTree.WriteVarIntStatic(record, (ulong)headerLength);
        for (int i = 0; i < types.Length; i++)
            position += BTree.WriteVarIntStatic(record.AsSpan(position), types[i]);
        for (int i = 0; i < keys.Length; i++)
            position += VdbeMem.SerialPut(record.AsSpan(position), keys[i], types[i]);
        VdbeMem.SerialPut(record.AsSpan(position), rowidValue, rowidType);
        return record;
    }

    private static Mem[] DecodeRecord(ReadOnlySpan<byte> record)
    {
        int position = 0;
        if (!TryReadVarint(record, ref position, out uint headerLength) ||
            headerLength > record.Length || position > headerLength)
            return Array.Empty<Mem>();

        var types = new List<uint>();
        while (position < headerLength)
        {
            if (!TryReadVarint(record, ref position, out uint type))
                return Array.Empty<Mem>();
            types.Add(type);
        }

        int dataOffset = (int)headerLength;
        var fields = new Mem[types.Count];
        for (int i = 0; i < types.Count; i++)
        {
            int length = VdbeMem.SerialTypeLen(types[i]);
            if (dataOffset > record.Length - length)
                return Array.Empty<Mem>();
            VdbeMem.SerialGet(record.Slice(dataOffset, length), types[i], ref fields[i]);
            dataOffset += length;
        }
        return fields;
    }

    private static int CompareRecords(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, IndexInfo index)
    {
        Mem[] leftFields = DecodeRecord(left);
        Mem[] rightFields = DecodeRecord(right);
        int expected = index.Columns.Count + 1;
        if (leftFields.Length == 0 || rightFields.Length == 0 ||
            leftFields.Length > expected || rightFields.Length > expected)
            return left.SequenceCompareTo(right);

        int comparable = Math.Min(Math.Min(leftFields.Length, rightFields.Length), index.Columns.Count);
        for (int i = 0; i < comparable; i++)
        {
            int comparison = IndexInfo.CompareMemVal(in leftFields[i], in rightFields[i]);
            if (comparison == 0) continue;
            return i < index.Descending.Count && index.Descending[i] ? -comparison : comparison;
        }

        if (leftFields.Length != rightFields.Length)
            return leftFields.Length.CompareTo(rightFields.Length);
        if (leftFields.Length == expected)
            return IndexInfo.CompareMemVal(in leftFields[^1], in rightFields[^1]);
        return 0;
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
