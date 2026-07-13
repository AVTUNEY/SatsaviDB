using SatsaviDB.Compiler;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Storage;

internal static class PersistentIndexStore
{
    internal static ResultCode Upsert(BtCursor cursor, ReadOnlySpan<Mem> keys, long rowid)
    {
        var recordFields = new Mem[keys.Length + 1];
        for (int i = 0; i < keys.Length; i++)
            recordFields[i] = keys[i];
        recordFields[^1].SetInt64(rowid);
        byte[] record = EncodeRecord(recordFields);
        return cursor.Insert(new BtreePayload
        {
            NKey = rowid,
            PData = record,
            NData = record.Length,
        }, 0, 0);
    }

    internal static ResultCode Delete(BtCursor cursor, long rowid)
    {
        var rc = cursor.TableMoveto(rowid, 0, out int result);
        if (rc != ResultCode.OK || result != 0)
            return rc;
        return cursor.Delete(0);
    }

    internal static ResultCode Load(BTree tree, IndexInfo index)
    {
        index.Entries.Clear();
        if (index.RootPage <= 0)
            return ResultCode.OK;

        var rc = tree.OpenCursor(out var cursor, (uint)index.RootPage, wrFlag: false, keyInfo: null);
        if (rc != ResultCode.OK || cursor == null)
            return rc;

        try
        {
            rc = cursor.First(out int empty);
            if (rc != ResultCode.OK || empty != 0)
                return rc;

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
        return ResultCode.OK;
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
