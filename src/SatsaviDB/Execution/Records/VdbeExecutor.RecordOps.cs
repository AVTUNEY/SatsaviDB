using System.Buffers;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteMakeRecord(in VdbeOp op, Mem[] aMem)
    {
        if ((op.P5 & VdbeOpFlags.DistinctKeyRecord) != 0)
        {
            ExecuteDistinctKeyRecord(in op, aMem);
            return;
        }

        BuildRecord(aMem, op.P1, op.P2, ref aMem[op.P3]);
    }

    private static void ExecuteDistinctKeyRecord(in VdbeOp op, Mem[] aMem)
    {
        int nField = op.P2;
        int[]? collations = op.P4Type == P4Type.IntArray ? op.P4.Ai : null;
        Mem[] keys = MemArrayPool.Rent(nField);
        Span<bool> owned = nField <= 64 ? stackalloc bool[nField] : new bool[nField];
        try
        {
            for (int i = 0; i < nField; i++)
            {
                ref Mem source = ref aMem[op.P1 + i];
                int collation = collations != null && i < collations.Length ? collations[i] : VdbeOpFlags.DistinctKeyBinary;
                if ((source.Flags & MemFlags.Real) != 0 && (source.Flags & (MemFlags.Int | MemFlags.Str | MemFlags.Blob)) == 0 &&
                    TryIntegralReal(source.R, out long integral))
                {
                    keys[i] = default;
                    keys[i].SetInt64(integral);
                }
                else if ((source.Flags & MemFlags.Str) != 0 && source.Z != null && collation != VdbeOpFlags.DistinctKeyBinary)
                {
                    ReadOnlySpan<byte> text = source.Z.AsSpan(0, source.N);
                    if (collation == VdbeOpFlags.DistinctKeyRtrim)
                        text = text.TrimEnd((byte)' ');
                    keys[i] = default;
                    Span<byte> folded = keys[i].PrepareTextWrite(text.Length);
                    text.CopyTo(folded);
                    if (collation == VdbeOpFlags.DistinctKeyNoCase)
                        for (int k = 0; k < folded.Length; k++)
                            if (folded[k] >= (byte)'A' && folded[k] <= (byte)'Z')
                                folded[k] = (byte)(folded[k] + 32);
                    owned[i] = true;
                }
                else
                {
                    keys[i] = source;
                }
            }

            BuildRecord(keys, 0, nField, ref aMem[op.P3]);
        }
        finally
        {
            for (int i = 0; i < nField; i++)
            {
                if (owned[i])
                    keys[i].Release();
                keys[i] = default;
            }
            MemArrayPool.Return(keys, clearBuffer: false);
        }
    }

    private static bool TryIntegralReal(double value, out long integral)
    {
        integral = 0;
        if (value < -9223372036854775808.0 || value >= 9223372036854775808.0 || Math.Floor(value) != value)
            return false;
        integral = (long)value;
        return true;
    }

    private static void BuildRecord(Mem[] aMem, int regBase, int nField, ref Mem recordMem)
    {
        do
        {

            uint[]? rentedTypes = null;
            Span<uint> types = nField <= 32
                ? stackalloc uint[nField]
                : (rentedTypes = ArrayPool<uint>.Shared.Rent(nField));

            int total = 0;
            int hdrLen = 0;
            for (int i = 0; i < nField; i++)
            {
                uint t = VdbeMem.SerialType(aMem[regBase + i], 4);
                types[i] = t;
                total += VdbeMem.SerialTypeLen(t);
                hdrLen += VarIntLen(t);
            }

            int hdrTotal = hdrLen + VarIntLen((ulong)(hdrLen + 1));
            int hdrSizeVarintLen = VarIntLen((ulong)hdrTotal);
            if (hdrSizeVarintLen != hdrTotal - hdrLen)
                hdrTotal = hdrLen + hdrSizeVarintLen;
            int recordSize = hdrTotal + total;

            bool aliased = false;
            for (int i = 0; i < nField; i++)
            {
                if (recordMem.Z != null &&
                    object.ReferenceEquals(aMem[regBase + i].Z, recordMem.Z))
                {
                    aliased = true;
                    break;
                }
            }
            byte[]? temporaryRecord = null;
            Span<byte> record = aliased
                ? (temporaryRecord = ArrayPool<byte>.Shared.Rent(recordSize)).AsSpan(0, recordSize)
                : recordMem.PrepareBlobWrite(recordSize);
            int pos = WriteVarint(record, (ulong)hdrTotal);
            for (int i = 0; i < nField; i++) pos += WriteVarint(record.Slice(pos), types[i]);
            for (int i = 0; i < nField; i++)
                pos += VdbeMem.SerialPut(record.Slice(pos), aMem[regBase + i], types[i]);

            if (temporaryRecord != null)
            {
                recordMem.SetBlobSpan(temporaryRecord.AsSpan(0, pos));
                ArrayPool<byte>.Shared.Return(temporaryRecord);
            }
            else
            {
                recordMem.N = pos;
            }
            if (rentedTypes != null)
                ArrayPool<uint>.Shared.Return(rentedTypes);
            break;

        } while (false);
    }

    private RecordPatchOutcome ExecutePatchRecord(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            int column = op.P4.I;
            if (cur?.PBtCursor == null || cur.NullRow ||
                !EnsureCurrentRowPayload(cur) ||
                cur.AType == null || cur.AOffset == null || column < 0)
            {
                _v.Rc = (int)ResultCode.Corrupt;
                _v.ZErrMsg = "Unable to patch current row record";
                return RecordPatchOutcome.Error;
            }

            ref Mem destination = ref aMem[op.P3];
            ref Mem replacement = ref aMem[op.P2];
            uint replacementType = VdbeMem.SerialType(replacement, 4);
            if (column < cur.NField && replacementType == cur.AType[column])
            {
                if ((op.P5 & VdbeOpFlags.PatchInPlaceAndSkipInsert) != 0)
                {
                    int replacementLength = VdbeMem.SerialTypeLen(replacementType);
                    byte[]? rentedReplacement = null;
                    Span<byte> encodedReplacement = replacementLength <= 64
                        ? stackalloc byte[replacementLength]
                        : (rentedReplacement = ArrayPool<byte>.Shared.Rent(replacementLength));
                    try
                    {
                        int written = VdbeMem.SerialPut(
                            encodedReplacement, replacement, replacementType);
                        ReadOnlySpan<byte> replacementBytes =
                            encodedReplacement.Slice(0, written);
                        ReadOnlySpan<byte> currentBytes = cur.ARow!.AsSpan(
                            checked((int)cur.AOffset[column]), written);
                        if (currentBytes.SequenceEqual(replacementBytes))
                        {
                            long unchangedRowid = cur.PBtCursor.IntegerKey();
                            _v.NChange++;
                            if (_v.Db is SatsaviConnection unchangedConnection)
                            {
                                unchangedConnection.LastInsertRowid = unchangedRowid;
                                unchangedConnection.Changes++;
                                unchangedConnection.TotalChanges++;
                            }
                            return RecordPatchOutcome.UpdatedInPlace;
                        }
                        var overwriteRc = cur.PBtCursor.TryOverwriteLocalPayload(
                            checked((int)cur.AOffset[column]),
                            replacementBytes,
                            out bool overwritten);
                        if (overwriteRc != ResultCode.OK)
                        {
                            _v.Rc = (int)overwriteRc;
                            _v.ZErrMsg = $"Unable to patch current row record: {overwriteRc}";
                            return RecordPatchOutcome.Error;
                        }
                        if (overwritten)
                        {
                            long rowid = cur.PBtCursor.IntegerKey();
                            InvalidateRowidPayloadCache(cur.PgnoRoot, rowid);
                            InvalidateCursorRowCache(cur);
                            _v.CacheCtr++;
                            _v.NChange++;
                            if (_v.Db is SatsaviConnection connection)
                            {
                                connection.LastInsertRowid = rowid;
                                connection.Changes++;
                                connection.TotalChanges++;
                            }
                            return RecordPatchOutcome.UpdatedInPlace;
                        }
                    }
                    finally
                    {
                        if (rentedReplacement != null)
                            ArrayPool<byte>.Shared.Return(rentedReplacement);
                    }
                }

                int payloadLength = checked((int)cur.PBtCursor.PayloadSize());
                byte[] source = cur.ARow!;
                if (destination.Z != null && ReferenceEquals(destination.Z, source))
                {
                    byte[] temporary = ArrayPool<byte>.Shared.Rent(payloadLength);
                    source.AsSpan(0, payloadLength).CopyTo(temporary);
                    VdbeMem.SerialPut(temporary.AsSpan((int)cur.AOffset[column]),
                        replacement, replacementType);
                    destination.SetBlobSpan(temporary.AsSpan(0, payloadLength));
                    ArrayPool<byte>.Shared.Return(temporary);
                }
                else
                {
                    Span<byte> record = destination.PrepareBlobWrite(payloadLength);
                    source.AsSpan(0, payloadLength).CopyTo(record);
                    VdbeMem.SerialPut(record.Slice((int)cur.AOffset[column]),
                        replacement, replacementType);
                }
                break;
            }

            int storedFieldCount = cur.NField;
            int fieldCount = Math.Max(storedFieldCount, column + 1);
            Mem[] fields = MemArrayPool.Rent(fieldCount);
            try
            {
                for (int i = 0; i < storedFieldCount; i++)
                    VdbeMem.SerialGet(cur.ARow!.AsSpan((int)cur.AOffset[i]),
                        cur.AType[i], ref fields[i]);
                for (int i = storedFieldCount; i < fieldCount; i++)
                    fields[i].SetNull();
                Copy(replacement, ref fields[column]);

                uint[]? rentedTypes = null;
                Span<uint> types = fieldCount <= 32
                    ? stackalloc uint[fieldCount]
                    : (rentedTypes = ArrayPool<uint>.Shared.Rent(fieldCount));
                try
                {
                    int dataLength = 0;
                    int headerTypesLength = 0;
                    for (int i = 0; i < fieldCount; i++)
                    {
                        uint type = VdbeMem.SerialType(fields[i], 4);
                        types[i] = type;
                        dataLength += VdbeMem.SerialTypeLen(type);
                        headerTypesLength += VarIntLen(type);
                    }
                    int headerLength = headerTypesLength +
                        VarIntLen((ulong)(headerTypesLength + 1));
                    int headerVarintLength = VarIntLen((ulong)headerLength);
                    if (headerVarintLength != headerLength - headerTypesLength)
                        headerLength = headerTypesLength + headerVarintLength;
                    Span<byte> record = destination.PrepareBlobWrite(headerLength + dataLength);
                    int pos = WriteVarint(record, (ulong)headerLength);
                    for (int i = 0; i < fieldCount; i++)
                        pos += WriteVarint(record.Slice(pos), types[i]);
                    for (int i = 0; i < fieldCount; i++)
                        pos += VdbeMem.SerialPut(record.Slice(pos), fields[i], types[i]);
                    destination.N = pos;
                }
                finally
                {
                    if (rentedTypes != null) ArrayPool<uint>.Shared.Return(rentedTypes);
                }
            }
            finally
            {
                for (int i = 0; i < fieldCount; i++) fields[i].Release();
                MemArrayPool.Return(fields);
            }
            break;

        } while (false);
        return RecordPatchOutcome.BuiltRecord;
    }

    private enum RecordPatchOutcome : byte
    {
        Error,
        BuiltRecord,
        UpdatedInPlace,
    }
}
