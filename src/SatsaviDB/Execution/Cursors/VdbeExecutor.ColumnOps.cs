using System.Buffers;
using System.Text;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ExecuteColumn(
        in VdbeOp op,
        int nextPc,
        int opcodeCount,
        VdbeOp[] opcodes,
        Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (op.P4Type != P4Type.Mem &&
                nextPc < opcodeCount &&
                opcodes[nextPc].Opcode == Opcode.ResultRow &&
                opcodes[nextPc].P1 == op.P3 &&
                opcodes[nextPc].P2 == 1 &&
                cur != null &&
                cur.IndexData == null &&
                !cur.NullRow)
            {
                _frame.EnsureResultRow(1);

                if (TryReadColumnFast(cur, op.P2, ref _frame.ResultRow[0], _v.CacheCtr))
                {
                    _v.Pc = nextPc + 1;
                    return true;
                }
            }

            if (cur == null || cur.NullRow)
            {
                aMem[op.P3].SetNull();
                break;
            }

            if (cur.PVCur is JsonTableCursorState jsonState)
            {
                ReadJsonTableColumn(jsonState, op.P2, ref aMem[op.P3]);
                break;
            }

            if (cur.FtsTable != null)
            {
                if (op.P2 == 0)
                {
                    aMem[op.P3].SetInt64(cur.FtsCurrentRowid);
                    break;
                }

                if (!cur.FtsTable.Docs.TryGetValue(cur.FtsCurrentRowid, out var docVals))
                {
                    aMem[op.P3].SetNull();
                    break;
                }

                if (op.P2 < docVals.Length)
                {
                    SetUtf8String(ref aMem[op.P3], docVals[op.P2]);
                }
                else
                    aMem[op.P3].SetNull();

                break;
            }

            if (cur.RTreeTable != null)
            {
                if (!cur.RTreeTable.Entries.TryGetValue(cur.RTreeCurrentRowid, out var coords))
                {
                    aMem[op.P3].SetNull();
                    break;
                }

                var colIdx = op.P2;
                if (colIdx == 0)
                    aMem[op.P3].SetInt64(cur.RTreeCurrentRowid);
                else if (colIdx - 1 < coords.Length)
                    aMem[op.P3].SetDouble(coords[colIdx - 1]);
                else
                    aMem[op.P3].SetNull();
                break;
            }

            if (cur.Fts5VocabRows != null)
            {
                if (cur.Fts5VocabIdx < cur.Fts5VocabRows.Count)
                {
                    var vr = cur.Fts5VocabRows[cur.Fts5VocabIdx];
                    switch (op.P2)
                    {
                        case 0:
                            {
                                var termBytes = Utf8BufferPool.EncodeToHybrid(vr.term);
                                aMem[op.P3].SetString(termBytes, termBytes.Length);
                                break;
                            }
                        case 1: aMem[op.P3].SetInt64(vr.doc); break;
                        case 2: aMem[op.P3].SetInt64(vr.cnt); break;
                        default: aMem[op.P3].SetNull(); break;
                    }
                }
                else aMem[op.P3].SetNull();

                break;
            }

            if (cur.IsEphemeral && cur.EphRows != null)
            {
                var ephRow = cur.ARow;
                if (ephRow == null)
                {
                    aMem[op.P3].SetNull();
                    break;
                }

                if (cur.CacheStatus != _v.CacheCtr || cur.AType == null)
                {
                    ParseRowHeader(cur, ephRow);
                    cur.CacheStatus = _v.CacheCtr;
                }

                int col2 = op.P2;
                if (cur.AType != null && cur.AOffset != null && col2 < cur.NField)
                    VdbeMem.SerialGet(ephRow.AsSpan((int)cur.AOffset[col2]), cur.AType[col2], ref aMem[op.P3]);
                else
                    aMem[op.P3].SetNull();
                break;
            }

            if (UsesNativePersistentIndex(cur) && !cur.NullRow)
            {
                if (TryGetPersistentIndexEntry(cur, out var persistentEntry) &&
                    (uint)op.P2 < (uint)persistentEntry.Keys.Length)
                    Copy(persistentEntry.Keys[op.P2], ref aMem[op.P3]);
                else
                    aMem[op.P3].SetNull();
                break;
            }

            if (cur.IndexData != null && !cur.NullRow)
            {
                var entry = cur.IndexData.Entries[cur.IndexReadIdx];
                int idxCol = op.P2;
                if (idxCol < entry.Keys.Length)
                    Copy(entry.Keys[idxCol], ref aMem[op.P3]);
                else
                    aMem[op.P3].SetNull();
                break;
            }

            if (cur.PBtCursor == null)
            {
                aMem[op.P3].SetNull();
                break;
            }

            if (cur.ARow == null || !cur.HoldsCurrentRow(_v.CacheCtr))
            {
                uint payloadSz = cur.PBtCursor.PayloadSize();
                if (payloadSz == 0)
                {
                    SetMissingFieldValue(in op, ref aMem[op.P3]);
                    break;
                }

                int needed = (int)payloadSz;
                if (cur.ARowBuf == null || cur.ARowBuf.Length < needed)
                    cur.ARowBuf = new byte[Math.Max(needed, 64)];
                var payRc = cur.PBtCursor.Payload(0, payloadSz, cur.ARowBuf.AsSpan(0, needed));
                if (payRc != ResultCode.OK)
                {
                    aMem[op.P3].SetNull();
                    break;
                }

                ParseRowHeader(cur, cur.ARowBuf);
                cur.CacheStatus = _v.CacheCtr;
            }

            int col = op.P2;
            if (cur.AType != null && cur.AOffset != null && col < cur.NField)
            {
                VdbeMem.SerialGet(cur.ARow!.AsSpan((int)cur.AOffset[col]), cur.AType[col], ref aMem[op.P3]);
            }
            else
                SetMissingFieldValue(in op, ref aMem[op.P3]);
            break;

        } while (false);
        return false;
    }

    private bool IsCachedFieldNull(VdbeCursor cur, int column)
    {
        if (!cur.HoldsCurrentRow(_v.CacheCtr) || cur.AType == null)
            return false;
        return (uint)column >= (uint)cur.NField || cur.AType[column] == 0;
    }

    private static void SetMissingFieldValue(in VdbeOp op, ref Mem dest)
    {
        if (op.P4Type != P4Type.Mem || op.P4.P is not Mem fallback)
        {
            dest.SetNull();
            return;
        }

        if ((fallback.Flags & MemFlags.Int) != 0)
            dest.SetInt64(fallback.I);
        else if ((fallback.Flags & MemFlags.Real) != 0)
            dest.SetDouble(fallback.R);
        else if ((fallback.Flags & MemFlags.Str) != 0)
            dest.SetStringSpan(fallback.Z.AsSpan(0, fallback.N));
        else if ((fallback.Flags & MemFlags.Blob) != 0)
            dest.SetBlobSpan(fallback.Z.AsSpan(0, fallback.N));
        else
            dest.SetNull();
    }

    private static void SetUtf8String(ref Mem destination, string value)
    {
        int byteCount = Encoding.UTF8.GetByteCount(value);
        byte[]? rented = null;
        Span<byte> buffer = byteCount <= 256
            ? stackalloc byte[256]
            : (rented = ArrayPool<byte>.Shared.Rent(byteCount));
        try
        {
            int written = Encoding.UTF8.GetBytes(value.AsSpan(), buffer);
            destination.SetStringSpan(buffer[..written]);
        }
        finally
        {
            if (rented != null)
                ArrayPool<byte>.Shared.Return(rented);
        }
    }
}
