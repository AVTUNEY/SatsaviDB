using SatsaviDB.Compiler;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private bool ShouldJumpIndexFindKey(in VdbeOp op, Mem[] registers)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor == null)
            return true;

        ref Mem key = ref registers[op.P3];
        bool found = false;
        if (cursor.PBtCursor != null)
        {
            cursor.PBtCursor.TableMoveto(IntVal(key), 0, out int result);
            found = result == 0;
            if (found)
            {
                cursor.NullRow = false;
                InvalidateCursorRowCache(cursor);
            }
        }
        else if (cursor.IndexData != null)
        {
            _frame.SearchKeyBuffer ??= MemArrayPool.Rent(16);
            _frame.SearchKeyBuffer[0] = key;
            int position = cursor.IndexData.FindFirstGE(_frame.SearchKeyBuffer, 1);
            if (position < cursor.IndexData.Entries.Count &&
                cursor.IndexData.CompareKeys(cursor.IndexData.Entries[position].Keys,
                    _frame.SearchKeyBuffer, 1) == 0)
            {
                cursor.IndexReadIdx = position;
                cursor.NullRow = false;
                found = true;
            }
        }

        return !found;
    }

    private static bool TryRowidLowerBound(in Mem key, ref bool strict, out long rid)
    {
        rid = key.I;
        if ((key.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return true;
        if (!TryRowidBoundValue(in key, out long integer, out double real, out bool isInteger))
            return false;
        if (isInteger)
        {
            rid = integer;
            return true;
        }
        if (double.IsNaN(real) || real >= 9223372036854775808.0)
            return false;
        if (real < -9223372036854775808.0)
        {
            rid = long.MinValue;
            strict = false;
            return true;
        }
        double floor = Math.Floor(real);
        rid = (long)floor;
        if (floor != real)
            strict = true;
        return true;
    }

    private static bool TryRowidUpperBound(in Mem key, ref bool strict, out long rid)
    {
        rid = key.I;
        if ((key.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return true;
        if ((key.Flags & MemFlags.Null) != 0)
            return false;
        if (!TryRowidBoundValue(in key, out long integer, out double real, out bool isInteger))
        {
            rid = long.MaxValue;
            strict = false;
            return true;
        }
        if (isInteger)
        {
            rid = integer;
            return true;
        }
        if (double.IsNaN(real) || real < -9223372036854775808.0)
            return false;
        if (real >= 9223372036854775808.0)
        {
            rid = long.MaxValue;
            strict = false;
            return true;
        }
        double floor = Math.Floor(real);
        rid = (long)floor;
        if (floor != real)
            strict = false;
        return true;
    }

    private static bool TryRowidBoundValue(in Mem key, out long integer, out double real, out bool isInteger)
    {
        integer = 0;
        real = 0;
        isInteger = false;
        if ((key.Flags & MemFlags.Real) != 0)
        {
            real = key.R;
            return true;
        }
        if ((key.Flags & MemFlags.Str) == 0 || (key.Flags & MemFlags.Blob) != 0 || key.Z == null)
            return false;
        switch (Functions.SqlNumericText.ClassifyText(key.Z.AsSpan(0, key.N), out integer, out real))
        {
            case Functions.SqlNumericKind.Integer:
                isInteger = true;
                return true;
            case Functions.SqlNumericKind.Real:
                return true;
            default:
                return false;
        }
    }

    private bool ExecuteSeekGreaterOrEqual(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            int nCols = op.P4.I;
            if (UsesNativePersistentIndex(cur) &&
                nCols == 2 &&
                (aMem[op.P3].Flags & MemFlags.Int) != 0 &&
                (aMem[op.P3 + 1].Flags & MemFlags.Int) != 0 &&
                !cur!.NativeCompositeMaterializationAttempted &&
                ++cur.NativeCompositeSeekCount >= 32 &&
                cur.PBtCursor?.Pbtree is { } indexBtree &&
                cur.IndexData != null)
            {
                cur.NativeCompositeMaterializationAttempted = true;
                var loadRc = PersistentIndexStore.LoadBounded(
                    indexBtree, cur.IndexData, 1024, out bool loaded);
                if (loadRc != ResultCode.OK)
                {
                    _v.ZErrMsg = $"persistent index materialization failed: {loadRc}";
                    _v.Rc = (int)loadRc;
                    _v.EVdbeState = VdbeState.Halt;
                    return true;
                }
                cur.UseMaterializedIndex = loaded;
            }
            if (UsesNativePersistentIndex(cur))
            {
                var nativeRc = PersistentIndexStore.SeekPrefix(cur!.PBtCursor!, cur.IndexData!,
                    aMem, op.P3, nCols, strictGreater: false, out bool nativeFound);
                if (nativeRc != ResultCode.OK || !nativeFound)
                {
                    cur.NullRow = true;
                    return true;
                }
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                break;
            }
            if (cur?.IndexData != null)
            {
                if (nCols == 1 &&
                    !cur.NullRow &&
                    cur.IndexReadIdx >= 0 &&
                    cur.IndexReadIdx < cur.IndexData.Entries.Count &&
                    cur.IndexData.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3]) == 0)
                {
                }
                else
                {
                    if (nCols == 1 && cur.IndexData.TryFindExactIntKeyPosition(in aMem[op.P3], out var exactPos))
                    {
                        cur.IndexReadIdx = exactPos;
                        cur.IndexReadEnd = -1;
                    }
                    else if (nCols == 2 &&
                             (aMem[op.P3].Flags & MemFlags.Int) != 0 &&
                             (aMem[op.P3 + 1].Flags & MemFlags.Int) != 0 &&
                             cur.IndexData.TryFindExactTwoIntKeyRange(aMem[op.P3].I, aMem[op.P3 + 1].I, out exactPos, out var exactEnd))
                    {
                        cur.IndexReadIdx = exactPos;
                        cur.IndexReadEnd = exactEnd;
                    }
                    else
                    {
                        cur.IndexReadEnd = -1;
                        cur.IndexReadIdx = cur.IndexData.TryFindExactIntKeyPosition(aMem, op.P3, nCols, out exactPos)
                            ? exactPos
                            : nCols == 1
                                ? cur.IndexData.FindFirstGE(in aMem[op.P3])
                                : cur.IndexData.FindFirstGE(aMem, op.P3, nCols);
                    }
                }
                if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                {
                    cur.NullRow = true;
                    return true;
                }

                cur.NullRow = false;

                break;
            }

            if (cur?.PBtCursor == null) break;
            bool strictLower = false;
            if (!TryRowidLowerBound(in aMem[op.P3], ref strictLower, out long rid))
            {
                cur.NullRow = true;
                return true;
            }
            var rc2 = cur.PBtCursor.TableSeekLowerBound(rid, strictLower, out bool found);
            if (rc2 != ResultCode.OK || !found)
            {
                cur.NullRow = true;
                return true;
            }

            InvalidateCursorRowCache(cur);
            cur.NullRow = false;
            break;

        } while (false);
        return false;
    }

    private bool ExecuteSeekGreaterThan(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            int nCols = op.P4.I;
            if (UsesNativePersistentIndex(cur))
            {
                var nativeRc = PersistentIndexStore.SeekPrefix(cur!.PBtCursor!, cur.IndexData!,
                    aMem, op.P3, nCols, strictGreater: true, out bool nativeFound);
                if (nativeRc != ResultCode.OK || !nativeFound)
                {
                    cur.NullRow = true;
                    return true;
                }
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                break;
            }
            if (cur?.IndexData != null)
            {
                cur.IndexReadEnd = -1;
                cur.IndexReadIdx = nCols == 1
                    ? cur.IndexData.FindFirstGT(in aMem[op.P3])
                    : cur.IndexData.FindFirstGT(aMem, op.P3, nCols);
                if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                {
                    cur.NullRow = true;
                    return true;
                }

                cur.NullRow = false;

                break;
            }

            if (cur?.PBtCursor == null) break;
            bool strictLower = true;
            if (!TryRowidLowerBound(in aMem[op.P3], ref strictLower, out long rid))
            {
                cur.NullRow = true;
                return true;
            }
            var rc2 = cur.PBtCursor.TableSeekLowerBound(rid, strictLower, out bool found);
            if (rc2 != ResultCode.OK || !found)
            {
                cur.NullRow = true;
                return true;
            }

            InvalidateCursorRowCache(cur);
            cur.NullRow = false;
            break;

        } while (false);
        return false;
    }

    private bool ShouldJumpIndexGreaterThan(in VdbeOp op, Mem[] aMem, int nextPc, int opcodeCount, VdbeOp[] opcodes)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (UsesNativePersistentIndex(cur))
            {
                int nativeCols = op.P4.I;
                bool rowidIsNext = nextPc < opcodeCount &&
                    opcodes[nextPc].Opcode == Opcode.IdxRowid &&
                    opcodes[nextPc].P1 == op.P1;
                ResultCode compareRc;
                int comparison = 0;
                if (rowidIsNext && !cur!.NullRow)
                {
                    compareRc = PersistentIndexStore.CompareCurrentPrefixAndReadRowid(
                        cur.PBtCursor!, cur.IndexData!, aMem, op.P3, nativeCols,
                        out comparison, out long rowid);
                    if (compareRc == ResultCode.OK)
                    {
                        cur.PersistentIndexRowid = rowid;
                        cur.HasPersistentIndexRowid = true;
                    }
                }
                else
                {
                    compareRc = cur!.NullRow
                        ? ResultCode.NotFound
                        : PersistentIndexStore.CompareCurrentPrefix(
                            cur.PBtCursor!, cur.IndexData!, aMem, op.P3, nativeCols,
                            out comparison);
                }
                if (compareRc != ResultCode.OK || comparison > 0)
                {
                    return true;
                }
                break;
            }
            if (cur?.IndexData == null || cur.NullRow)
            {
                return true;
            }

            if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
            {
                return true;
            }

            int nCols = op.P4.I;
            if (cur.IndexReadEnd >= 0)
            {
                if (cur.IndexReadIdx >= cur.IndexReadEnd)
                {
                    return true;
                }
            }
            else
            {
                int cmp = nCols == 1
                    ? cur.IndexData.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3])
                    : cur.IndexData.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, aMem, op.P3, nCols);
                if (cmp > 0)
                {
                    return true;
                }
            }

            break;

        } while (false);
        return false;
    }

    private bool ShouldJumpIndexGreaterOrEqual(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (UsesNativePersistentIndex(cur))
            {
                int nativeCols = op.P4.I;
                if (cur!.NullRow ||
                    PersistentIndexStore.CompareCurrentPrefix(
                        cur.PBtCursor!, cur.IndexData!, aMem, op.P3, nativeCols,
                        out int comparison) != ResultCode.OK ||
                    comparison >= 0)
                {
                    return true;
                }
                break;
            }
            if (cur?.IndexData == null || cur.NullRow)
            {
                return true;
            }

            if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
            {
                return true;
            }

            int nCols = op.P4.I;
            int cmp = nCols == 1
                ? cur.IndexData.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3])
                : cur.IndexData.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, aMem, op.P3, nCols);
            if (cmp >= 0)
            {
                return true;
            }

            break;

        } while (false);
        return false;
    }

    private bool ShouldJumpIndexLessThan(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (UsesNativePersistentIndex(cur))
            {
                int nativeCols = op.P4.I;
                if (cur!.NullRow ||
                    PersistentIndexStore.CompareCurrentPrefix(
                        cur.PBtCursor!, cur.IndexData!, aMem, op.P3, nativeCols,
                        out int comparison) != ResultCode.OK ||
                    comparison < 0)
                {
                    return true;
                }
                break;
            }
            if (cur?.IndexData == null || cur.NullRow)
            {
                return true;
            }

            if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
            {
                return true;
            }

            int nCols = op.P4.I;
            int cmp = nCols == 1
                ? cur.IndexData.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3])
                : cur.IndexData.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, aMem, op.P3, nCols);
            if (cmp < 0)
            {
                return true;
            }

            break;

        } while (false);
        return false;
    }

    private bool ShouldJumpIndexLessOrEqual(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (UsesNativePersistentIndex(cur))
            {
                int nativeCols = op.P4.I;
                if (cur!.NullRow ||
                    PersistentIndexStore.CompareCurrentPrefix(
                        cur.PBtCursor!, cur.IndexData!, aMem, op.P3, nativeCols,
                        out int comparison) != ResultCode.OK ||
                    comparison <= 0)
                {
                    return true;
                }
                break;
            }
            if (cur?.IndexData == null || cur.NullRow)
            {
                return true;
            }

            if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
            {
                return true;
            }

            int nCols = op.P4.I;
            int cmp = nCols == 1
                ? cur.IndexData.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3])
                : cur.IndexData.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, aMem, op.P3, nCols);
            if (cmp <= 0)
            {
                return true;
            }

            break;

        } while (false);
        return false;
    }

    private bool ShouldJumpIndexColumnStringNotEqual(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (UsesNativePersistentIndex(cur))
            {
                if (cur!.NullRow || !TryGetPersistentIndexEntry(cur, out var nativeEntry) ||
                    (uint)op.P3 >= (uint)nativeEntry.Keys.Length)
                {
                    return true;
                }
                ref readonly var nativeLhs = ref nativeEntry.Keys[op.P3];
                bool nativeEqual;
                if (op.P4.Blob != null)
                {
                    var rhsBytes = op.P4.Blob;
                    nativeEqual = (nativeLhs.Flags & MemFlags.Str) != 0 &&
                                  nativeLhs.N == rhsBytes.Length && nativeLhs.Z != null &&
                                  nativeLhs.Z.AsSpan(0, nativeLhs.N).SequenceEqual(rhsBytes);
                }
                else
                {
                    ref readonly var rhs = ref aMem[op.P4.I];
                    nativeEqual = (nativeLhs.Flags & MemFlags.Str) != 0 &&
                                  (rhs.Flags & MemFlags.Str) != 0 &&
                                  nativeLhs.N == rhs.N && nativeLhs.Z != null && rhs.Z != null &&
                                  nativeLhs.Z.AsSpan(0, nativeLhs.N).SequenceEqual(rhs.Z.AsSpan(0, rhs.N));
                }
                if (!nativeEqual)
                {
                    return true;
                }
                break;
            }
            if (cur?.IndexData == null || cur.NullRow ||
                cur.IndexReadIdx < 0 ||
                cur.IndexReadIdx >= cur.IndexData.Entries.Count)
            {
                return true;
            }

            var keys = cur.IndexData.Entries[cur.IndexReadIdx].Keys;
            int keyColumn = op.P3;
            if (keyColumn < 0 || keyColumn >= keys.Length)
            {
                return true;
            }

            ref readonly var lhs = ref keys[keyColumn];
            bool equal;
            if (op.P4.Blob != null)
            {
                var rhsBytes = op.P4.Blob;
                equal = (lhs.Flags & MemFlags.Str) != 0 &&
                        lhs.N == rhsBytes.Length &&
                        lhs.Z != null &&
                        lhs.Z.AsSpan(0, lhs.N).SequenceEqual(rhsBytes);
            }
            else
            {
                ref readonly var rhs = ref aMem[op.P4.I];
                equal = (lhs.Flags & MemFlags.Str) != 0 &&
                        (rhs.Flags & MemFlags.Str) != 0 &&
                        lhs.N == rhs.N &&
                        lhs.Z != null &&
                        rhs.Z != null &&
                        lhs.Z.AsSpan(0, lhs.N).SequenceEqual(rhs.Z.AsSpan(0, rhs.N));
            }
            if (!equal)
            {
                return true;
            }

            break;

        } while (false);
        return false;
    }

    private bool ShouldJumpIndexConflict(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (cur?.IndexData == null || !cur.IndexData.Unique) break;
            int nCols = op.P4.I;
            var keys = FillSearchKeyBuf(aMem, op.P3, nCols);
            bool anyNull = false;
            for (int i = 0; i < nCols; i++)
                if ((keys[i].Flags & MemFlags.Null) != 0)
                {
                    anyNull = true;
                    break;
                }

            if (anyNull) break;
            if (UsesNativePersistentIndex(cur))
            {
                var conflictRc = PersistentIndexStore.HasPrefixConflict(
                    cur!.PBtCursor!, cur.IndexData, aMem.AsSpan(op.P3, nCols),
                    long.MinValue, out bool nativeConflict, out long conflictingRowid);
                if (conflictRc != ResultCode.OK)
                    throw new SatsaviException($"persistent index conflict probe failed: {conflictRc}", conflictRc);
                if (nativeConflict && (op.P5 & VdbeOpFlags.IdxConflictStoresRowid) != 0)
                    aMem[op.P3 + nCols].SetInt64(conflictingRowid);
                return nativeConflict;
            }
            int chkPos = cur.IndexData.FindFirstGE(keys, nCols);
            if (chkPos < cur.IndexData.Entries.Count)
            {
                var existing = cur.IndexData.Entries[chkPos];
                if (cur.IndexData.CompareKeys(existing.Keys, keys, nCols) == 0)
                {
                    if ((op.P5 & VdbeOpFlags.IdxConflictStoresRowid) != 0)
                        aMem[op.P3 + nCols].SetInt64(existing.Rowid);
                    return true;
                }
            }

            break;

        } while (false);
        return false;
    }

    private bool ExecuteSeekLessOrEqual(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (UsesNativePersistentIndex(cur))
            {
                int nativeCols = op.P4.I;
                var nativeRc = PersistentIndexStore.SeekPrefix(cur!.PBtCursor!, cur.IndexData!,
                    aMem, op.P3, nativeCols, strictGreater: true, out bool foundHigher);
                bool nativeFound = false;
                if (nativeRc == ResultCode.OK)
                {
                    if (foundHigher)
                    {
                        nativeRc = cur.PBtCursor!.Previous(0);
                        nativeFound = nativeRc == ResultCode.OK && !cur.PBtCursor.Eof();
                    }
                    else
                    {
                        nativeRc = cur.PBtCursor!.Last(out int nativeRes);
                        nativeFound = nativeRc == ResultCode.OK && nativeRes == 0;
                    }
                }
                if (!nativeFound)
                {
                    cur.NullRow = true;
                    return true;
                }
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                break;
            }
            if (cur?.IndexData == null)
            {
                if (cur?.PBtCursor == null) break;

                bool strictUpper = false;
                if (!TryRowidUpperBound(in aMem[op.P3], ref strictUpper, out long rid))
                {
                    cur.NullRow = true;
                    return true;
                }
                var rc2 = cur.PBtCursor.TableSeekLowerBound(rid, strictGreater: !strictUpper, out bool foundHigher);
                bool found = false;
                if (rc2 == ResultCode.OK)
                {
                    if (foundHigher)
                    {
                        rc2 = cur.PBtCursor.Previous(0);
                        found = rc2 == ResultCode.OK && !cur.PBtCursor.Eof();
                    }
                    else
                    {
                        rc2 = cur.PBtCursor.Last(out int pRes);
                        found = rc2 == ResultCode.OK && pRes == 0;
                    }
                }

                if (!found)
                {
                    cur.NullRow = true;
                    return true;
                }

                InvalidateCursorRowCache(cur);
                cur.NullRow = false;
                break;
            }

            int nCols = op.P4.I;
            var keys = FillSearchKeyBuf(aMem, op.P3, nCols);

            int pos = cur.IndexData.FindFirstGT(keys, nCols) - 1;
            if (pos < 0)
            {
                cur.NullRow = true;
                return true;
            }

            cur.IndexReadIdx = pos;
            cur.NullRow = false;
            break;

        } while (false);
        return false;
    }

    private bool ExecuteSeekLessThan(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (UsesNativePersistentIndex(cur))
            {
                int nativeCols = op.P4.I;
                var nativeRc = PersistentIndexStore.SeekPrefix(cur!.PBtCursor!, cur.IndexData!,
                    aMem, op.P3, nativeCols, strictGreater: false, out bool foundGreaterOrEqual);
                bool nativeFound = false;
                if (nativeRc == ResultCode.OK)
                {
                    if (foundGreaterOrEqual)
                    {
                        nativeRc = cur.PBtCursor!.Previous(0);
                        nativeFound = nativeRc == ResultCode.OK && !cur.PBtCursor.Eof();
                    }
                    else
                    {
                        nativeRc = cur.PBtCursor!.Last(out int nativeRes);
                        nativeFound = nativeRc == ResultCode.OK && nativeRes == 0;
                    }
                }
                if (!nativeFound)
                {
                    cur.NullRow = true;
                    return true;
                }
                cur.NullRow = false;
                InvalidateCursorRowCache(cur);
                break;
            }
            if (cur?.IndexData == null)
            {
                if (cur?.PBtCursor == null) break;

                bool strictUpper = true;
                if (!TryRowidUpperBound(in aMem[op.P3], ref strictUpper, out long rid))
                {
                    cur.NullRow = true;
                    return true;
                }
                var rc2 = cur.PBtCursor.TableSeekLowerBound(rid, strictGreater: !strictUpper, out bool foundGreaterOrEqual);
                bool found = false;
                if (rc2 == ResultCode.OK)
                {
                    if (foundGreaterOrEqual)
                    {
                        rc2 = cur.PBtCursor.Previous(0);
                        found = rc2 == ResultCode.OK && !cur.PBtCursor.Eof();
                    }
                    else
                    {
                        rc2 = cur.PBtCursor.Last(out int pRes);
                        found = rc2 == ResultCode.OK && pRes == 0;
                    }
                }

                if (!found)
                {
                    cur.NullRow = true;
                    return true;
                }

                InvalidateCursorRowCache(cur);
                cur.NullRow = false;
                break;
            }

            int nCols = op.P4.I;
            var keys = FillSearchKeyBuf(aMem, op.P3, nCols);
            int pos = cur.IndexData.FindFirstGE(keys, nCols) - 1;
            if (pos < 0)
            {
                cur.NullRow = true;
                return true;
            }

            cur.IndexReadIdx = pos;
            cur.NullRow = false;
            break;

        } while (false);
        return false;
    }

    private void ExecuteIndexCountRange(in VdbeOp op, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            ref var dest = ref aMem[op.P2];
            if (UsesNativePersistentIndex(cur))
            {
                if (cur!.NullRow)
                {
                    dest.SetInt64(0);
                    break;
                }
                var nativeSpec = op.P4.Ai;
                int stopReg = -1;
                int stopCols = 0;
                int stopMode = 0;
                if (nativeSpec is { Length: >= 3 })
                {
                    stopReg = nativeSpec[0];
                    stopCols = nativeSpec[1];
                    stopMode = nativeSpec[2];
                }
                long nativeCount = 0;
                while (!cur.PBtCursor!.Eof())
                {
                    if (!TryGetPersistentIndexEntry(cur, out var nativeEntry)) break;
                    if (stopReg >= 0 && stopCols > 0)
                    {
                        int comparison = PersistentIndexStore.ComparePrefix(
                            cur.IndexData!, nativeEntry.Keys, aMem, stopReg, stopCols);
                        if ((stopMode == 2 && comparison >= 0) ||
                            (stopMode != 2 && comparison > 0))
                            break;
                    }
                    nativeCount++;
                    if (!AdvancePersistentIndex(cur)) break;
                }
                dest.SetInt64(nativeCount);
                break;
            }
            if (cur?.IndexData == null || cur.NullRow ||
                cur.IndexReadIdx < 0 ||
                cur.IndexReadIdx >= cur.IndexData.Entries.Count)
            {
                dest.SetInt64(0);
                break;
            }

            int start = cur.IndexReadIdx;
            int end = cur.IndexData.Entries.Count;
            var spec = op.P4.Ai;
            if (spec is { Length: >= 3 })
            {
                int stopReg = spec[0];
                int stopCols = spec[1];
                int stopMode = spec[2];
                if (stopReg >= 0 && stopCols > 0)
                {
                    end = stopMode == 2
                        ? cur.IndexData.FindFirstGE(aMem, stopReg, stopCols)
                        : cur.IndexData.FindFirstGT(aMem, stopReg, stopCols);
                }
            }

            long count = end > start ? end - start : 0;
            dest.SetInt64(count);
            cur.IndexReadIdx = Math.Min(end, cur.IndexData.Entries.Count);
            cur.NullRow = cur.IndexReadIdx >= cur.IndexData.Entries.Count;
            break;

        } while (false);
    }

    private bool ExecuteIndexRowid(in VdbeOp op, int nextPc, int opcodeCount, VdbeOp[] opcodes, Mem[] aMem)
    {
        do
        {
            var cur = _v.Cursor(op.P1);
            if (UsesNativePersistentIndex(cur))
            {
                long nativeRowid = 0;
                bool hasEntry = !cur!.NullRow;
                if (hasEntry && cur.HasPersistentIndexRowid)
                    nativeRowid = cur.PersistentIndexRowid;
                else if (hasEntry)
                    hasEntry = PersistentIndexStore.ReadCurrentRowid(
                        cur.PBtCursor!, cur.IndexData!.Columns.Count,
                        out nativeRowid) == ResultCode.OK;
                if (nextPc < opcodeCount &&
                    opcodes[nextPc].Opcode == Opcode.ResultRow &&
                    opcodes[nextPc].P1 == op.P2 &&
                    opcodes[nextPc].P2 == 1)
                {
                    _frame.EnsureResultRow(1);
                    if (hasEntry) _frame.ResultRow[0].SetInt64(nativeRowid);
                    else _frame.ResultRow[0].SetNull();
                    _v.Pc = nextPc + 1;
                    return true;
                }
                if (hasEntry) aMem[op.P2].SetInt64(nativeRowid);
                else aMem[op.P2].SetNull();
                break;
            }
            if (nextPc < opcodeCount &&
                opcodes[nextPc].Opcode == Opcode.ResultRow &&
                opcodes[nextPc].P1 == op.P2 &&
                opcodes[nextPc].P2 == 1)
            {
                _frame.EnsureResultRow(1);

                ref var dst = ref _frame.ResultRow[0];
                if (cur?.IndexData == null || cur.NullRow || cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                    dst.SetNull();
                else
                    dst.SetInt64(cur.IndexData.Entries[cur.IndexReadIdx].Rowid);

                _v.Pc = nextPc + 1;
                return true;
            }

            if (cur?.IndexData == null || cur.NullRow)
            {
                aMem[op.P2].SetNull();
                break;
            }

            if (cur.IndexReadIdx < cur.IndexData.Entries.Count)
                aMem[op.P2].SetInt64(cur.IndexData.Entries[cur.IndexReadIdx].Rowid);
            else
                aMem[op.P2].SetNull();
            break;

        } while (false);
        return false;
    }
}
