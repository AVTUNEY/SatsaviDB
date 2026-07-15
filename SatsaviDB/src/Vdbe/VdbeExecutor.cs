using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Functions;
using SatsaviDB.Storage;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Caching;
using SatsaviDB.Utils.Common;
using SatsaviDB.Utils.Memory;
using SatsaviDB.Utils.Statistics;

namespace SatsaviDB.Vdbe;

public enum StepResult
{
    Row = 100,
    Done = 101,
    Error = 1,
    Busy = 5,
    Misuse = 21,
}

public sealed partial class VdbeExecutor
{
    private const ushort NotExistsExistsOnly = 0x01;
    private const ushort NotExistsPayloadCache = 0x02;
    private const ushort NotExistsPayloadCacheOnRepeat = 0x04;
    private const int RowidExistsCacheSize = 64;
    private const int RowidPayloadCacheSize = 512;
    private const int MaxCachedRowPayloadBytes = 4096;

    private Vdbe _v;
    private readonly ExecutionFrame _frame;

    private AggSlot[] _aggSlots = null!;
    private int _aggCount = 0;
    private Dictionary<int, int>? _aggSlotIndex;


    private static readonly HashJoinTablePool s_hashTablePool = new(50);

    private static bool TryFastUnaryStringFunction(string? name, in Mem arg, ref Mem result)
    {
        if (name == null)
            return false;

        if (string.Equals(name, "length", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "char_length", StringComparison.OrdinalIgnoreCase))
        {
            FastLength(in arg, ref result);
            return true;
        }

        if (string.Equals(name, "lower", StringComparison.OrdinalIgnoreCase))
        {
            FastLower(in arg, ref result);
            return true;
        }

        return false;
    }

    private static void FastLength(in Mem arg, ref Mem result)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
        {
            result.SetNull();
            return;
        }

        if ((arg.Flags & MemFlags.Blob) != 0)
        {
            result.SetInt64(arg.N);
            return;
        }

        if ((arg.Flags & MemFlags.Str) != 0 && arg.Z != null)
        {
            result.SetInt64(CountUtf8CodePoints(arg.Z.AsSpan(0, arg.N)));
            return;
        }

        result.SetInt64(CountUtf16CodePoints(MemToInvariantString(in arg)));
    }

    private static void FastLower(in Mem arg, ref Mem result)
    {
        if ((arg.Flags & MemFlags.Null) != 0)
        {
            result.SetNull();
            return;
        }

        if ((arg.Flags & MemFlags.Str) != 0 && arg.Z != null)
        {
            ReadOnlySpan<byte> source = arg.Z.AsSpan(0, arg.N);
            bool changed = false;
            for (int i = 0; i < source.Length; i++)
            {
                byte b = source[i];
                if (b >= 0x80)
                {
                    result.SetStringSpan(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(source).ToLowerInvariant()));
                    return;
                }
                changed |= b >= (byte)'A' && b <= (byte)'Z';
            }

            if (!changed)
            {
                result.SetStringSpan(source);
                return;
            }

            byte[]? rented = null;
            Span<byte> dest = source.Length <= 256
                ? stackalloc byte[source.Length]
                : (rented = ArrayPool<byte>.Shared.Rent(source.Length)).AsSpan(0, source.Length);
            try
            {
                for (int i = 0; i < source.Length; i++)
                {
                    byte b = source[i];
                    dest[i] = b >= (byte)'A' && b <= (byte)'Z' ? (byte)(b + 32) : b;
                }
                result.SetStringSpan(dest);
            }
            finally
            {
                if (rented != null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
            return;
        }

        result.SetStringSpan(Encoding.UTF8.GetBytes(MemToInvariantString(in arg).ToLowerInvariant()));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CountUtf8CodePoints(ReadOnlySpan<byte> utf8)
    {
        int count = 0, i = 0;
        while (i < utf8.Length)
        {
            byte b = utf8[i];
            if (b < 0x80) i++;
            else if ((b & 0xE0) == 0xC0) i += 2;
            else if ((b & 0xF0) == 0xE0) i += 3;
            else i += 4;
            count++;
        }
        return count;
    }

    private static int CountUtf16CodePoints(string text)
    {
        int count = 0;
        for (int i = 0; i < text.Length;)
        {
            i += char.IsSurrogatePair(text, i) ? 2 : 1;
            count++;
        }
        return count;
    }

    private static string MemToInvariantString(in Mem m)
    {
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            return m.I.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Real) != 0)
            return m.R.ToString("G", System.Globalization.CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            return Encoding.UTF8.GetString(m.Z, 0, m.N);
        return string.Empty;
    }


    public VdbeExecutor(Vdbe v)
    {
        _v = v;
        _frame = new ExecutionFrame(v);
    }

    internal void Rebind(Vdbe v)
    {
        CleanupForReuse();
        _v = v;
        _frame.Rebind(v);
    }

    internal void CleanupForReuse()
    {
        ClearAggState();
        CleanupHashTables();
        CleanupGroupAggStates();
        CleanupRowidJoinGroupResultStates();
        foreach (var entry in _frame.SubqueryCache.Values)
        {
            if (entry.inSet is EphemeralStringSet set)
                EphemeralSetPool.Return(set);
        }

        _frame.SubqueryCache.Clear();
        foreach (var stmt in _frame.PreparedStatements.Values)
            stmt.Dispose();
        _frame.PreparedStatements.Clear();
        _frame.BeginExecution();
    }

    internal void ResetExecution() => _frame.ResetProgram();

    internal void ReleaseStatementResources()
    {
        CleanupForReuse();
        _frame.ReleaseProgramResources();
    }

    private Utf8ConversionCache Utf8Cache =>
        _frame.Utf8Cache ??= new Utf8ConversionCache(capacity: 128);
    private static HashJoinTablePool HashTablePool => s_hashTablePool;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void InvalidateCursorRowCache(VdbeCursor cur)
    {
        cur.ARow = null;
        cur.CacheStatus = uint.MaxValue;
        cur.HasCachedPayloadRowid = false;
        cur.HasPersistentIndexEntry = false;
        cur.HasPersistentIndexRowid = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool UsesNativePersistentIndex(VdbeCursor? cur)
        => cur != null && PersistentIndexStore.CanUseNativeCursor(cur.PBtCursor, cur.IndexData);

    private static bool TryGetPersistentIndexEntry(VdbeCursor cur, out IndexEntry entry)
    {
        entry = default;
        if (cur.HasPersistentIndexEntry)
        {
            entry = cur.PersistentIndexEntry;
            return true;
        }
        var reusableKeys = cur.PersistentIndexEntry.Keys;
        if (cur.PBtCursor == null || cur.IndexData == null || cur.NullRow ||
            PersistentIndexStore.ReadCurrent(cur.PBtCursor, cur.IndexData, out entry,
                reusableKeys) != ResultCode.OK)
            return false;
        cur.PersistentIndexEntry = entry;
        cur.HasPersistentIndexEntry = true;
        return true;
    }

    private bool AdvancePersistentIndex(VdbeCursor cur)
    {
        if (cur.PBtCursor == null || cur.NullRow) return false;
        var rc = cur.PBtCursor.Next(0);
        if (rc != ResultCode.OK || cur.PBtCursor.Eof())
        {
            cur.NullRow = true;
            cur.HasPersistentIndexEntry = false;
            return false;
        }
        cur.NullRow = false;
        InvalidateCursorRowCache(cur);
        _v.CacheCtr++;
        return true;
    }

    private bool TryReturnSimpleRowidSeekResult(
        VdbeCursor cur,
        long rowid,
        int cursor,
        int firstPc,
        int nOp,
        VdbeOp[] aOp)
    {
        if (!TryGetSimpleRowidSeekResultShape(cursor, firstPc, nOp, aOp,
                out int resultPc, out int resultBase, out int resultCount))
            return false;

        _frame.EnsureResultRow(resultCount);

        var row = _frame.ResultRow;
        for (int pc = firstPc; pc < resultPc; pc++)
        {
            var resultOp = aOp[pc];
            if (resultOp.Opcode == Opcode.Rowid)
            {
                row[resultOp.P2 - resultBase].SetInt64(rowid);
                continue;
            }

            ref var dest = ref row[resultOp.P3 - resultBase];
            if (!TryReadColumnFast(cur, resultOp.P2, ref dest, _v.CacheCtr))
                return false;
        }

        _v.Pc = resultPc + 1;
        return true;
    }

    private bool TryReturnIndexTableResult3(
        int tableCursor,
        int firstPc,
        int nOp,
        VdbeOp[] aOp)
    {
        if (firstPc + 3 >= nOp)
            return false;

        var firstIndexColumn = aOp[firstPc];
        var secondIndexColumn = aOp[firstPc + 1];
        var tableColumn = aOp[firstPc + 2];
        var result = aOp[firstPc + 3];

        if (firstIndexColumn.Opcode != Opcode.Column ||
            secondIndexColumn.Opcode != Opcode.Column ||
            firstIndexColumn.P1 != secondIndexColumn.P1 ||
            tableColumn.Opcode != Opcode.FastColumn ||
            tableColumn.P1 != tableCursor ||
            result.Opcode != Opcode.ResultRow3 ||
            result.P1 != firstIndexColumn.P3 ||
            result.P2 != secondIndexColumn.P3 ||
            result.P3 != tableColumn.P3)
        {
            return false;
        }

        var indexCur = _v.Cursor(firstIndexColumn.P1);
        var tableCur = _v.Cursor(tableCursor);
        if (indexCur?.IndexData == null || tableCur == null ||
            indexCur.NullRow || tableCur.NullRow)
        {
            return false;
        }

        Mem[] keys;
        if (UsesNativePersistentIndex(indexCur))
        {
            if (!TryGetPersistentIndexEntry(indexCur, out var persistentEntry))
                return false;
            keys = persistentEntry.Keys;
        }
        else
        {
            if ((uint)indexCur.IndexReadIdx >= (uint)indexCur.IndexData.Entries.Count)
                return false;
            keys = indexCur.IndexData.Entries[indexCur.IndexReadIdx].Keys;
        }

        _frame.EnsureResultRow(3);

        var row = _frame.ResultRow;
        if ((uint)firstIndexColumn.P2 < (uint)keys.Length)
            ShallowCopy(keys[firstIndexColumn.P2], ref row[0]);
        else
            row[0].SetNull();

        if ((uint)secondIndexColumn.P2 < (uint)keys.Length)
            ShallowCopy(keys[secondIndexColumn.P2], ref row[1]);
        else
            row[1].SetNull();

        if (!TryReadColumnFast(tableCur, tableColumn.P2, ref row[2], _v.CacheCtr))
            return false;

        _v.Pc = firstPc + 4;
        return true;
    }

    private static bool TryGetSimpleRowidSeekResultShape(
        int cursor,
        int firstPc,
        int nOp,
        VdbeOp[] aOp,
        out int resultPc,
        out int resultBase,
        out int resultCount)
    {
        int pc = firstPc;
        resultPc = -1;
        resultBase = -1;
        resultCount = 0;

        while (pc < nOp)
        {
            var scanOp = aOp[pc];
            if (scanOp.Opcode == Opcode.ResultRow)
            {
                resultPc = pc;
                resultBase = scanOp.P1;
                resultCount = scanOp.P2;
                break;
            }

            if (scanOp.P1 != cursor ||
                (scanOp.Opcode != Opcode.Rowid &&
                 scanOp.Opcode != Opcode.Column &&
                 scanOp.Opcode != Opcode.FastColumn))
                return false;

            pc++;
        }

        if (resultPc < 0 || resultCount <= 0 || resultCount > 16)
            return false;

        for (pc = firstPc; pc < resultPc; pc++)
        {
            var resultOp = aOp[pc];
            int targetReg = resultOp.Opcode == Opcode.Rowid ? resultOp.P2 : resultOp.P3;
            int outputIndex = targetReg - resultBase;
            if ((uint)outputIndex >= (uint)resultCount)
                return false;
        }

        return true;
    }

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

        int len = (int)payloadSize;
        row = new byte[len];
        if (cur.PBtCursor.Payload(0, payloadSize, row) != ResultCode.OK)
            return false;

        cur.RowidPayloadCacheKeys ??= new long[RowidPayloadCacheSize];
        cur.RowidPayloadCacheRows ??= new byte[RowidPayloadCacheSize][];
        _frame.HasRowidPayloadCaches = true;
        int slot = (int)((ulong)rowid & (RowidPayloadCacheSize - 1));
        cur.RowidPayloadCacheKeys[slot] = rowid;
        cur.RowidPayloadCacheRows[slot] = row;
        return true;
    }

    private bool EnsureCurrentRowPayload(VdbeCursor cur)
    {
        if (cur.ARow != null && cur.CacheStatus == _v.CacheCtr)
            return true;
        if (cur.PBtCursor == null)
            return false;
        uint payloadSize = cur.PBtCursor.PayloadSize();
        if (payloadSize == 0 || payloadSize > int.MaxValue)
            return false;
        int needed = (int)payloadSize;
        if (cur.ARowBuf == null || cur.ARowBuf.Length < needed)
            cur.ARowBuf = new byte[Math.Max(needed, 64)];
        if (cur.PBtCursor.Payload(0, payloadSize, cur.ARowBuf.AsSpan(0, needed)) != ResultCode.OK)
            return false;
        ParseRowHeader(cur, cur.ARowBuf);
        cur.CacheStatus = _v.CacheCtr;
        return true;
    }


    public StepResult Step()
    {
        if (_v.EVdbeState == VdbeState.Halt)
            return (StepResult)_v.Rc;

        if (_v.EVdbeState == VdbeState.Init)
        {
            _v.Pc = 0;
            _v.EVdbeState = VdbeState.Run;

            _aggCount = 0;
            _frame.BeginExecution();

            if (_v.Db is SatsaviConnection listingConn && listingConn.VdbeListing)
            {
                Console.Error.WriteLine("VDBE Program Listing:");
                for (var li = 0; li < _v.NOp; li++)
                {
                    var lop = _v.AOp[li];
                    Console.Error.WriteLine(
                        $"  [{li:D3}] {lop.Opcode,-20} P1={lop.P1,4} P2={lop.P2,4} P3={lop.P3,4} P4={lop.P4.Z ?? lop.P4.I.ToString()}");
                }
            }
        }

        try
        {
            return ExecuteLoop();
        }
        finally
        {
            if (_v.EVdbeState == VdbeState.Halt)
            {
                ClearAggState();
                CleanupHashTables();
                CleanupGroupAggStates();
            }
        }
    }

    private StepResult ExecuteLoop()
    {
        Mem[] aMem = _frame.Registers;
        VdbeOp[] aOp = _v.AOp;
        int pc = _v.Pc;
        int nOp = _v.NOp;

        bool traceEnabled = _v.Db is SatsaviConnection __tc && __tc.VdbeTrace;

        while (pc < nOp)
        {
            ref VdbeOp op = ref aOp[pc];
            int nextPc = pc + 1;

            if (traceEnabled)
                Console.Error.WriteLine(
                    $"VDBE({pc}): {op.Opcode} P1={op.P1} P2={op.P2} P3={op.P3} P4={op.P4.Z ?? op.P4.I.ToString()}");

            switch (op.Opcode)
            {
                case Opcode.Init:

                    if (op.P2 > 0)
                    {
                        pc = op.P2;
                        continue;
                    }

                    break;

                case Opcode.Goto:
                    pc = op.P2;
                    continue;

                case Opcode.Gosub:
                    aMem[op.P1].SetInt64(pc + 1);
                    pc = op.P2;
                    continue;

                case Opcode.Return:
                    pc = (int)aMem[op.P1].I;
                    continue;

                case Opcode.Halt:
                    _v.Pc = pc;
                    if (op.P1 != 0 && (op.P4.Z?.Contains("FOREIGN KEY") == true) &&
                        _v.Db is global::SatsaviDB.SatsaviConnection hfkConn && hfkConn.DeferForeignKeys)
                    {
                        hfkConn.DeferredFkViolations += 1;
                        break;
                    }

                    _v.EVdbeState = VdbeState.Halt;
                    _v.Rc = op.P1;
                    if (!string.IsNullOrEmpty(op.P4.Z)) _v.ZErrMsg = op.P4.Z;
                    if (op.P1 == 0)
                    {
                        bool inExplicit = _v.Db is global::SatsaviDB.SatsaviConnection hc && hc.InExplicitTransaction;
                        if (!_v.NoAutoCommit && !inExplicit)
                        {
                            bool wasWrite = _v.Btree?.TxnState() == (int)TransactionStatePublic.Write;
                            var commitRc = _v.Btree?.Commit() ?? ResultCode.OK;
                            if (commitRc != ResultCode.OK)
                            {
                                _v.Btree?.Rollback((int)commitRc, 0);
                                _v.Rc = (int)commitRc;
                                _v.ZErrMsg = $"commit failed: {commitRc}";
                                return StepResult.Error;
                            }
                            if (wasWrite && _v.Db is global::SatsaviDB.SatsaviConnection committedConnection)
                                committedConnection.AutoCheckpointWalIfNeeded();
                        }
                        return StepResult.Done;
                    }

                    _v.Btree?.Rollback(op.P1, 0);
                    return StepResult.Error;

                case Opcode.Noop:
                case Opcode.Explain:
                    break;

                case Opcode.VCallStmt:
                    ExecuteTriggerStatement(in op, aMem);
                    break;

                case Opcode.SubQueryEval:
                    ExecuteSubquery(in op, aMem);
                    break;

                case Opcode.EphHas:
                    {
                        if (aMem[op.P1].Obj == null)
                            aMem[op.P1].Obj = EphemeralSetPool.Rent();
                        var setObj = (System.Collections.Generic.HashSet<string>)aMem[op.P1].Obj!;
                        string key = MemToString(aMem[op.P3]);
                        if (setObj.Contains(key))
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.EphAdd:
                    {
                        if (aMem[op.P1].Obj == null)
                            aMem[op.P1].Obj = EphemeralSetPool.Rent();
                        var addSet = (System.Collections.Generic.HashSet<string>)aMem[op.P1].Obj!;
                        addSet.Add(MemToString(aMem[op.P3]));
                        break;
                    }

                case Opcode.IntSetTest:
                    {
                        ref Mem setReg = ref aMem[op.P1];
                        long key = IntVal(aMem[op.P3]);
                        if ((ulong)key < 64)
                        {
                            ulong mask = 1UL << (int)key;
                            if ((setReg.SmallIntSetBits & mask) != 0)
                            {
                                nextPc = op.P2;
                            }
                            else
                            {
                                setReg.SmallIntSetBits |= mask;
                                setReg.SmallIntSetValid = true;
                            }

                            break;
                        }

                        setReg.BloomFilter ??= new HashSet<long>();
                        if (!setReg.BloomFilter.Add(key))
                        {
                            nextPc = op.P2;
                        }

                        break;
                    }

                case Opcode.Integer:
                    aMem[op.P2].SetInt64(op.P1);
                    break;

                case Opcode.Int64:
                    aMem[op.P2].SetInt64(op.P4.I64);
                    break;

                case Opcode.Real:
                    aMem[op.P2].SetDouble(op.P4.R);
                    break;

                case Opcode.String8:
                case Opcode.String:
                    ExecuteString(ref op, aMem);
                    break;

                case Opcode.Null:
                    ExecuteNull(in op, aMem);
                    break;

                case Opcode.Blob:
                    ExecuteBlob(in op, aMem);
                    break;

                case Opcode.SoftNull:
                    aMem[op.P2].Flags = MemFlags.Null | MemFlags.Cleared;
                    break;

                case Opcode.Move:
                    ExecuteMove(in op, aMem);
                    break;

                case Opcode.Copy:
                    ExecuteCopy(in op, aMem);
                    break;

                case Opcode.SCopy:
                    ShallowCopy(aMem[op.P1], ref aMem[op.P2]);
                    break;

                case Opcode.IntCopy:
                    aMem[op.P2].SetInt64(aMem[op.P1].I);
                    break;

                case Opcode.Add:
                    ArithOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], '+');
                    break;

                case Opcode.Subtract:
                    ArithOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], '-');
                    break;

                case Opcode.Multiply:
                    ArithOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], '*');
                    break;

                case Opcode.Divide:
                    DivideOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3]);
                    break;

                case Opcode.Remainder:
                    ArithOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], '%');
                    break;

                case Opcode.Concat:
                    ConcatOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3]);
                    break;

                case Opcode.Negative:
                    ExecuteNegative(in op, aMem);
                    break;

                case Opcode.AbsValue:
                    ExecuteAbsoluteValue(in op, aMem);
                    break;

                case Opcode.BitAnd:
                    aMem[op.P3].SetInt64(IntVal(aMem[op.P1]) & IntVal(aMem[op.P2]));
                    break;

                case Opcode.BitOr:
                    aMem[op.P3].SetInt64(IntVal(aMem[op.P1]) | IntVal(aMem[op.P2]));
                    break;

                case Opcode.BitNot:
                    aMem[op.P2].SetInt64(~IntVal(aMem[op.P1]));
                    break;

                case Opcode.ShiftLeft:
                    aMem[op.P3].SetInt64(IntVal(aMem[op.P2]) << (int)(IntVal(aMem[op.P1]) & 63));
                    break;

                case Opcode.ShiftRight:
                    aMem[op.P3].SetInt64(IntVal(aMem[op.P2]) >> (int)(IntVal(aMem[op.P1]) & 63));
                    break;

                case Opcode.And:
                    LogicOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], false);
                    break;

                case Opcode.Or:
                    LogicOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], true);
                    break;

                case Opcode.Not:
                    {
                        ref var src = ref aMem[op.P1];
                        if ((src.Flags & MemFlags.Null) != 0) aMem[op.P2].SetNull();
                        else aMem[op.P2].SetInt64(IntVal(src) == 0 ? 1 : 0);
                        break;
                    }

                case Opcode.IsNull:
                    if ((aMem[op.P1].Flags & MemFlags.Null) != 0)
                    {
                        pc = op.P2;
                        continue;
                    }

                    break;

                case Opcode.NotNull:
                    if ((aMem[op.P1].Flags & MemFlags.Null) == 0)
                    {
                        pc = op.P2;
                        continue;
                    }

                    break;

                case Opcode.ZeroOrNull:
                    if ((aMem[op.P1].Flags & MemFlags.Null) != 0) aMem[op.P3].SetNull();
                    else aMem[op.P3].SetInt64(0);
                    break;

                case Opcode.AddImm:
                    ExecuteAddImmediate(in op, aMem);
                    break;

                case Opcode.IfPos:
                    if (ExecuteIfPositive(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.DecrJumpZero:
                    if (ExecuteDecrementAndTestZero(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.Eq:
                case Opcode.Ne:
                case Opcode.Lt:
                case Opcode.Le:
                case Opcode.Gt:
                case Opcode.Ge:
                    if (ShouldJumpComparison(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.NeNull:
                    if (ShouldJumpNotEqualNull(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.EqInt:
                case Opcode.NeInt:
                case Opcode.LtInt:
                case Opcode.LeInt:
                case Opcode.GtInt:
                case Opcode.GeInt:
                    if (ShouldJumpIntegerComparison(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.Compare:

                    _frame.LastCompare = VdbeMem.Compare(aMem[op.P1], aMem[op.P3], null);
                    break;

                case Opcode.Jump:
                    if (_frame.LastCompare < 0)
                    {
                        pc = op.P1;
                        continue;
                    }
                    else if (_frame.LastCompare == 0)
                    {
                        pc = op.P2;
                        continue;
                    }
                    else
                    {
                        pc = op.P3;
                        continue;
                    }

                case Opcode.If:
                    {
                        ref var m = ref aMem[op.P1];
                        if ((m.Flags & MemFlags.Null) != 0) break;
                        if (IntVal(m) != 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IfNot:
                    {
                        ref var m = ref aMem[op.P1];
                        if ((m.Flags & MemFlags.Null) != 0) break;
                        if (IntVal(m) == 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IfNullRow:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur != null && cur.NullRow)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.Variable:
                    {
                        int varNo = op.P1 - 1;
                        if (varNo >= 0 &&
                            varNo < _v.AVar.Length &&
                            nextPc < nOp &&
                            aOp[nextPc].Opcode == Opcode.NotExists &&
                            aOp[nextPc].P3 == op.P2 &&
                            aOp[nextPc].P5 == 0 &&
                            TryGetSimpleRowidSeekResultShape(
                                aOp[nextPc].P1,
                                nextPc + 1,
                                nOp,
                                aOp,
                                out _,
                                out _,
                                out _))
                        {
                            var seekOp = aOp[nextPc];
                            var cur = _v.Cursor(seekOp.P1);
                            if (cur?.PBtCursor != null)
                            {
                                long rid = IntVal(_v.AVar[varNo]);
                                var rc2 = cur.PBtCursor.TableMoveto(rid, 0, out int pRes);
                                bool exists = rc2 == ResultCode.OK && pRes == 0;
                                InvalidateCursorRowCache(cur);
                                if (exists)
                                {
                                    cur.NullRow = false;
                                    if (TryReturnSimpleRowidSeekResult(cur, rid, seekOp.P1, nextPc + 1, nOp, aOp))
                                        return StepResult.Row;
                                }
                                else
                                {
                                    pc = seekOp.P2;
                                    continue;
                                }
                            }
                        }

                        if (varNo >= 0 && varNo < _v.AVar.Length)
                            Copy(_v.AVar[varNo], ref aMem[op.P2]);
                        else
                            aMem[op.P2].SetNull();
                        break;
                    }

                case Opcode.Sequence:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur != null)
                            aMem[op.P2].SetInt64(cur.SeqCount++);
                        break;
                    }

                case Opcode.ResultRow:
                    return ExecuteResultRow(in op, nextPc, aMem);

                case Opcode.ResultRow2:
                    return ExecuteResultRow2(in op, nextPc, aMem);

                case Opcode.ResultRow3:
                    return ExecuteResultRow3(in op, nextPc, aMem);

                case Opcode.RowidRangeResult:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PBtCursor == null || cur.NullRow)
                        {
                            pc = op.P2;
                            continue;
                        }

                        long rowid = cur.PBtCursor.IntegerKey();
                        if ((op.P5 & 0x02) != 0)
                        {
                            long upper = op.P4.I64;
                            if (((op.P5 & 0x01) != 0) ? rowid > upper : rowid >= upper)
                            {
                                cur.NullRow = true;
                                pc = op.P2;
                                continue;
                            }
                        }

                        _frame.EnsureResultRow(1);
                        _frame.ResultRow[0].SetInt64(rowid);

                        var rc2 = cur.PBtCursor.Next(0);
                        if (rc2 == ResultCode.OK && !cur.PBtCursor.Eof())
                        {
                            cur.NullRow = false;
                            InvalidateCursorRowCache(cur);
                            _v.CacheCtr++;
                        }
                        else
                        {
                            cur.NullRow = true;
                        }

                        _v.Pc = nextPc;
                        return StepResult.Row;
                    }

                case Opcode.IsNullRowidResult:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PBtCursor == null || cur.NullRow)
                        {
                            pc = op.P2;
                            continue;
                        }

                        while (true)
                        {
                            bool isNull = TryReadColumnIsNullFast(cur, op.P3, cacheCtr: null, out bool columnIsNull) &&
                                          columnIsNull;
                            long rowid = isNull ? cur.PBtCursor.IntegerKey() : 0;

                            var rc2 = cur.PBtCursor.Next(0);
                            if (rc2 == ResultCode.OK && !cur.PBtCursor.Eof())
                            {
                                cur.NullRow = false;
                            }
                            else
                            {
                                cur.NullRow = true;
                            }

                            if (isNull)
                            {
                                _frame.EnsureResultRow(1);
                                _frame.ResultRow[0].SetInt64(rowid);
                                _v.Pc = nextPc;
                                return StepResult.Row;
                            }

                            if (cur.NullRow)
                            {
                                pc = op.P2;
                                continue;
                            }
                        }
                    }

                case Opcode.IndexRowidKeyResult:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (UsesNativePersistentIndex(cur))
                        {
                            if (cur!.NullRow || !TryGetPersistentIndexEntry(cur, out var nativeEntry) ||
                                (uint)op.P3 >= (uint)nativeEntry.Keys.Length)
                            {
                                pc = op.P2;
                                continue;
                            }
                            _frame.EnsureResultRow(2);
                            _frame.ResultRow[0].SetInt64(nativeEntry.Rowid);
                            ShallowCopy(nativeEntry.Keys[op.P3], ref _frame.ResultRow[1]);
                            AdvancePersistentIndex(cur);
                            _v.Pc = nextPc;
                            return StepResult.Row;
                        }
                        if (cur?.IndexData == null ||
                            cur.NullRow ||
                            cur.IndexReadIdx < 0 ||
                            cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            pc = op.P2;
                            continue;
                        }

                        var entry = cur.IndexData.Entries[cur.IndexReadIdx];
                        int keyColumn = op.P3;
                        if ((uint)keyColumn >= (uint)entry.Keys.Length)
                        {
                            pc = op.P2;
                            continue;
                        }

                        _frame.EnsureResultRow(2);

                        _frame.ResultRow[0].SetInt64(entry.Rowid);
                        ShallowCopy(entry.Keys[keyColumn], ref _frame.ResultRow[1]);

                        cur.IndexReadIdx++;
                        if (cur.IndexReadIdx < cur.IndexData.Entries.Count)
                        {
                            cur.NullRow = false;
                            InvalidateCursorRowCache(cur);
                            _v.CacheCtr++;
                        }
                        else
                        {
                            cur.NullRow = true;
                        }

                        _v.Pc = nextPc;
                        return StepResult.Row;
                    }

                case Opcode.IndexRowidResult:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (UsesNativePersistentIndex(cur))
                        {
                            if (cur!.NullRow || !TryGetPersistentIndexEntry(cur, out var nativeEntry))
                            {
                                pc = op.P2;
                                continue;
                            }
                            _frame.EnsureResultRow(1);
                            _frame.ResultRow[0].SetInt64(nativeEntry.Rowid);
                            AdvancePersistentIndex(cur);
                            _v.Pc = nextPc;
                            return StepResult.Row;
                        }
                        if (cur?.IndexData == null ||
                            cur.NullRow ||
                            cur.IndexReadIdx < 0 ||
                            cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            pc = op.P2;
                            continue;
                        }

                        _frame.EnsureResultRow(1);

                        _frame.ResultRow[0].SetInt64(cur.IndexData.Entries[cur.IndexReadIdx].Rowid);

                        cur.IndexReadIdx++;
                        if (cur.IndexReadIdx < cur.IndexData.Entries.Count)
                        {
                            cur.NullRow = false;
                            InvalidateCursorRowCache(cur);
                            _v.CacheCtr++;
                        }
                        else
                        {
                            cur.NullRow = true;
                        }

                        _v.Pc = nextPc;
                        return StepResult.Row;
                    }

                case Opcode.IndexCoveredResult:
                    {
                        var cur = _v.Cursor(op.P1);
                        var spec = op.P4.Ai;
                        int nResult = op.P3;
                        if (UsesNativePersistentIndex(cur))
                        {
                            if (spec == null || nResult <= 0 || spec.Length < nResult ||
                                cur!.NullRow || !TryGetPersistentIndexEntry(cur, out var nativeEntry))
                            {
                                pc = op.P2;
                                continue;
                            }
                            _frame.EnsureResultRow(nResult);
                            for (int i = 0; i < nResult; i++)
                            {
                                int source = spec[i];
                                if (source < 0) _frame.ResultRow[i].SetInt64(nativeEntry.Rowid);
                                else if ((uint)source < (uint)nativeEntry.Keys.Length)
                                    ShallowCopy(nativeEntry.Keys[source], ref _frame.ResultRow[i]);
                                else _frame.ResultRow[i].SetNull();
                            }
                            if (op.P5 != 0)
                            {
                                var previousRc = cur.PBtCursor!.Previous(0);
                                InvalidateCursorRowCache(cur);
                                cur.NullRow = previousRc != ResultCode.OK || cur.PBtCursor.Eof();
                            }
                            else
                            {
                                AdvancePersistentIndex(cur);
                            }
                            _v.Pc = nextPc;
                            return StepResult.Row;
                        }
                        if (cur?.IndexData == null ||
                            spec == null ||
                            nResult <= 0 ||
                            spec.Length < nResult ||
                            cur.NullRow ||
                            cur.IndexReadIdx < 0 ||
                            cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            pc = op.P2;
                            continue;
                        }

                        var entry = cur.IndexData.Entries[cur.IndexReadIdx];
                        _frame.EnsureResultRow(nResult);

                        if (nResult == 1)
                        {
                            int source = spec[0];
                            if (source < 0)
                                _frame.ResultRow[0].SetInt64(entry.Rowid);
                            else if ((uint)source < (uint)entry.Keys.Length)
                                ShallowCopy(entry.Keys[source], ref _frame.ResultRow[0]);
                            else
                                _frame.ResultRow[0].SetNull();
                        }
                        else if (nResult == 2)
                        {
                            int source0 = spec[0];
                            if (source0 < 0)
                                _frame.ResultRow[0].SetInt64(entry.Rowid);
                            else if ((uint)source0 < (uint)entry.Keys.Length)
                                ShallowCopy(entry.Keys[source0], ref _frame.ResultRow[0]);
                            else
                                _frame.ResultRow[0].SetNull();

                            int source1 = spec[1];
                            if (source1 < 0)
                                _frame.ResultRow[1].SetInt64(entry.Rowid);
                            else if ((uint)source1 < (uint)entry.Keys.Length)
                                ShallowCopy(entry.Keys[source1], ref _frame.ResultRow[1]);
                            else
                                _frame.ResultRow[1].SetNull();
                        }
                        else
                        {
                            for (int i = 0; i < nResult; i++)
                            {
                                int source = spec[i];
                                if (source < 0)
                                    _frame.ResultRow[i].SetInt64(entry.Rowid);
                                else if ((uint)source < (uint)entry.Keys.Length)
                                    ShallowCopy(entry.Keys[source], ref _frame.ResultRow[i]);
                                else
                                    _frame.ResultRow[i].SetNull();
                            }
                        }

                        cur.IndexReadIdx += op.P5 != 0 ? -1 : 1;
                        if (cur.IndexReadIdx >= 0 && cur.IndexReadIdx < cur.IndexData.Entries.Count)
                        {
                            cur.NullRow = false;
                            InvalidateCursorRowCache(cur);
                            _v.CacheCtr++;
                        }
                        else
                        {
                            cur.NullRow = true;
                        }

                        _v.Pc = nextPc;
                        return StepResult.Row;
                    }

                case Opcode.OpenRead:
                case Opcode.OpenWrite:
                    ExecuteBtreeCursorOpen(in op);
                    break;

                case Opcode.OpenEphemeral:
                case Opcode.OpenAutoindex:
                    ExecuteEphemeralCursorOpen(in op);
                    break;

                case Opcode.OpenIndex:
                    if (!ExecuteIndexCursorOpen(in op))
                        return StepResult.Error;
                    break;

                case Opcode.Close:
                    ExecuteCursorClose(in op);
                    break;

                case Opcode.Rewind:
                    if (ExecuteRewind(in op))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.Next:
                    if (ExecuteNext(in op))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.Prev:
                    if (ExecutePrevious(in op))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.Last:
                    if (ExecuteLast(in op))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.NullRow:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur != null) cur.NullRow = true;
                        break;
                    }

                case Opcode.Rowid:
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
                        break;
                    }

                case Opcode.NewRowid:
                    {
                        var cur = _v.Cursor(op.P1);
                        long rowid = 1;
                        if (cur?.FtsTable != null)
                        {
                            rowid = cur.FtsTable.Docs.Count > 0 ? cur.FtsTable.MaxRowid + 1 : 1;
                        }
                        else if (cur?.RTreeTable != null)
                        {
                            rowid = cur.RTreeTable.Entries.Count > 0 ? cur.RTreeTable.MaxRowid + 1 : 1;
                        }
                        else if (cur?.PBtCursor != null)
                        {
                            var rowidConn = _v.Db as SatsaviConnection;
                            if (rowidConn != null &&
                                rowidConn.TryTakeCachedNextRowid(cur.PgnoRoot, out var cachedRowid))
                            {
                                rowid = cachedRowid;
                            }
                            else
                            {
                                var lrc = cur.PBtCursor.Last(out int pRes);
                                if (lrc == ResultCode.OK && pRes == 0 && !cur.PBtCursor.Eof())
                                    rowid = cur.PBtCursor.IntegerKey() + 1;
                                rowidConn?.NoteInsertedRowid(cur.PgnoRoot, rowid);
                            }
                        }
                        else if (cur != null)
                            rowid = ++cur.SeqCount;

                        aMem[op.P2].SetInt64(rowid);
                        break;
                    }

                case Opcode.FastColumn:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur == null || cur.NullRow)
                        {
                            aMem[op.P3].SetNull();
                            break;
                        }

                        if (cur.IndexData == null &&
                            TryReadColumnFast(cur, op.P2, ref aMem[op.P3], _v.CacheCtr))
                            break;

                        goto case Opcode.Column;
                    }

                case Opcode.Column:
                    if (ExecuteColumn(in op, nextPc, nOp, aOp, aMem))
                        return StepResult.Row;
                    break;

                case Opcode.MakeRecord:
                    ExecuteMakeRecord(in op, aMem);
                    break;

                case Opcode.PatchRecord:
                    if (!ExecutePatchRecord(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.Insert:
                case Opcode.InsertInt:
                    {
                        if (_v.Db is SatsaviConnection qoConn && qoConn.QueryOnly)
                            throw new InvalidOperationException("attempt to write a readonly database");
                        var cur = _v.Cursor(op.P1);
                        if (cur == null) break;

                        long rowid = op.Opcode == Opcode.InsertInt
                            ? (long)op.P3
                            : aMem[op.P3].I;
                        ref var recMem = ref aMem[op.P2];
                        byte[]? recDataBuf = recMem.Z;
                        int recDataLen = recMem.N;
                        if (recDataBuf == null)
                        {
                            _v.NChange++;
                            break;
                        }

                        if (cur.FtsTable != null)
                        {
                            var vals = DecodeRecordStrings(recDataBuf.AsSpan(0, recDataLen));
                            cur.FtsTable.Remove(rowid);
                            cur.FtsTable.Index(rowid, vals);
                            _v.NChange++;
                            if (_v.Db is SatsaviConnection connFts)
                            {
                                connFts.InvalidateFtsCaches();
                                connFts.LastInsertRowid = rowid;
                                connFts.Changes++;
                                connFts.TotalChanges++;
                            }

                            break;
                        }

                        if (cur.RTreeTable != null)
                        {
                            var vals = DecodeRecordDoubles(recDataBuf.AsSpan(0, recDataLen));
                            if (vals.Length > 0)
                            {
                                var coords = vals.Length > 1 ? vals[1..] : vals;
                                cur.RTreeTable.Entries[rowid] = coords;
                                if (rowid > cur.RTreeTable.MaxRowid) cur.RTreeTable.MaxRowid = rowid;
                            }

                            _v.NChange++;
                            if (_v.Db is SatsaviConnection connRt)
                            {
                                connRt.LastInsertRowid = rowid;
                                connRt.Changes++;
                                connRt.TotalChanges++;
                            }

                            break;
                        }

                        if (cur.IsEphemeral && cur.EphRows != null)
                        {
                            byte[] recDataEph = ArrayPool<byte>.Shared.Rent(recDataLen);
                            recDataBuf.AsSpan(0, recDataLen).CopyTo(recDataEph);
                            if (cur.EphRows is EphemeralRowList ephRows)
                                ephRows.AddPooled(recDataEph);
                            else
                                cur.EphRows.Add(recDataEph);
                            cur.EphRowHashes = null;
                            cur.EphRowFingerprints = null;
                            EphemeralSetPool.Return(cur.EphValueSet as EphemeralStringSet);
                            cur.EphValueSet = null;
                            EphemeralRowFingerprintSetPool.Return(cur.EphFingerprintSet as EphemeralRowFingerprintSet);
                            cur.EphFingerprintSet = null;
                            _v.NChange++;
                            break;
                        }

                        if (cur.PBtCursor != null)
                        {
                            var payload = new BtreePayload
                            {
                                NKey = rowid,
                                PData = recDataBuf,
                                NData = recDataLen,
                            };
                            int insertFlags = 0;
                            bool replacesCurrentRow = false;
                            if ((op.P5 & VdbeOpFlags.InsertUseCurrentPosition) != 0 &&
                                cur.PBtCursor.EState == CursorState.Valid &&
                                cur.PBtCursor.IntegerKey() == rowid)
                            {
                                insertFlags = (int)BtreeInsertFlags.UseCurrentPosition;
                                replacesCurrentRow = true;
                            }
                            var irc = cur.PBtCursor.Insert(payload, insertFlags, 0);
                            if (irc != ResultCode.OK)
                            {
                                _v.Rc = (int)irc;
                                _v.ZErrMsg = $"Insert failed: {irc}";
                                return StepResult.Error;
                            }

                            if (replacesCurrentRow)
                            {
                                InvalidateRowidPayloadCache(cur.PgnoRoot, rowid);
                            }
                            else
                            {
                                if (_v.Db is SatsaviConnection rowidConn)
                                    rowidConn.NoteInsertedRowid(cur.PgnoRoot, rowid);
                                ClearRowidExistsCaches(cur.PgnoRoot);
                            }
                        }

                        InvalidateCursorRowCache(cur);
                        _v.CacheCtr++;
                        _v.NChange++;
                        if (_v.Db is SatsaviConnection connIns)
                        {
                            connIns.LastInsertRowid = rowid;
                            connIns.Changes++;
                            connIns.TotalChanges++;
                        }

                        break;
                    }

                case Opcode.Delete:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.FtsTable != null)
                        {
                            cur.FtsTable.Remove(cur.FtsCurrentRowid);
                            _v.NChange++;
                            if (_v.Db is SatsaviConnection connFtsDel)
                            {
                                connFtsDel.InvalidateFtsCaches();
                                connFtsDel.Changes++;
                                connFtsDel.TotalChanges++;
                            }

                            break;
                        }

                        if (cur?.RTreeTable != null)
                        {
                            cur.RTreeTable.Entries.Remove(cur.RTreeCurrentRowid);
                            _v.NChange++;
                            if (_v.Db is SatsaviConnection connRtDel)
                            {
                                connRtDel.Changes++;
                                connRtDel.TotalChanges++;
                            }

                            break;
                        }

                        if (cur?.PBtCursor != null)
                        {
                            var drc = cur.PBtCursor.Delete(op.P2);
                            if (drc == ResultCode.OK)
                            {
                                if (_v.Db is SatsaviConnection rowidConn)
                                    rowidConn.InvalidateRowidCache(cur.PgnoRoot);
                                ClearRowidExistsCaches(cur.PgnoRoot);
                                _v.NChange++;
                                if (_v.Db is SatsaviConnection connDel)
                                {
                                    connDel.Changes++;
                                    connDel.TotalChanges++;
                                }
                            }
                            else
                            {
                                _v.Rc = (int)drc;
                                _v.ZErrMsg = $"Delete failed: {drc}";
                                return StepResult.Error;
                            }

                            InvalidateCursorRowCache(cur);
                            _v.CacheCtr++;
                        }
                        else
                        {
                            _v.NChange++;
                            if (_v.Db is SatsaviConnection connDel2)
                            {
                                connDel2.Changes++;
                                connDel2.TotalChanges++;
                            }
                        }

                        break;
                    }

                case Opcode.NotExists:
                    {
                        var cur = _v.Cursor(op.P1);
                        long rid = IntVal(aMem[op.P3]);
                        bool exists = false;
                        if (cur?.RTreeTable != null)
                        {
                            exists = cur.RTreeTable.Entries.ContainsKey(rid);
                            if (exists)
                            {
                                cur.RTreeCurrentRowid = rid;
                                cur.NullRow = false;
                            }
                        }
                        else if (cur?.FtsTable != null)
                        {
                            exists = cur.FtsTable.Docs.ContainsKey(rid);
                            if (exists)
                            {
                                cur.FtsCurrentRowid = rid;
                                cur.NullRow = false;
                            }
                        }
                        else if (cur?.IsEphemeral == true && cur.EphRows != null)
                        {
                            // Ephemeral rowids are 1-based; seek to EphRows[rid-1]
                            int ephIdx = (int)rid - 1;
                            exists = ephIdx >= 0 && ephIdx < cur.EphRows.Count;
                            if (exists)
                            {
                                cur.EphReadIdx = ephIdx;
                                cur.ARow = cur.EphRows[ephIdx];
                                cur.NullRow = false;
                                cur.CacheStatus = 0;
                            }
                        }
                        else if (cur?.PBtCursor != null)
                        {
                            bool existsOnly = (op.P5 & NotExistsExistsOnly) != 0;
                            bool payloadCache = (op.P5 & NotExistsPayloadCache) != 0;
                            bool payloadCacheOnRepeat = (op.P5 & NotExistsPayloadCacheOnRepeat) != 0;
                            if (existsOnly && TryGetRowidExistsCache(cur, rid, out exists))
                            {
                            }
                            else if ((payloadCache || payloadCacheOnRepeat) && TryGetRowidPayloadCache(cur, rid, out var cachedRow))
                            {
                                exists = true;
                                cur.ARow = cachedRow!;
                                cur.NullRow = false;
                                cur.CachedPayloadRowid = rid;
                                cur.HasCachedPayloadRowid = true;
                                ParseRowHeader(cur, cachedRow!);
                                cur.CacheStatus = _v.CacheCtr;
                            }
                            else
                            {
                                var rc2 = cur.PBtCursor.TableMoveto(rid, 0, out int pRes);
                                exists = rc2 == ResultCode.OK && pRes == 0;
                                InvalidateCursorRowCache(cur);
                                if (existsOnly)
                                    StoreRowidExistsCache(cur, rid, exists);
                                else if (exists && (payloadCache || (payloadCacheOnRepeat && MarkRowidPayloadCacheSeen(cur, rid))))
                                {
                                    if (StoreRowidPayloadCache(cur, rid, out var storedRow))
                                    {
                                        cur.ARow = storedRow!;
                                        cur.CachedPayloadRowid = rid;
                                        cur.HasCachedPayloadRowid = true;
                                        ParseRowHeader(cur, storedRow!);
                                        cur.CacheStatus = _v.CacheCtr;
                                    }
                                }
                            }
                            if (exists && !existsOnly) cur.NullRow = false;

                            if (exists &&
                                !existsOnly &&
                                TryReturnIndexTableResult3(op.P1, nextPc, nOp, aOp))
                                return StepResult.Row;

                            if (exists &&
                                op.P5 == 0 &&
                                TryReturnSimpleRowidSeekResult(cur, rid, op.P1, nextPc, nOp, aOp))
                                return StepResult.Row;
                        }

                        if (!exists)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.Found:
                    {
                        var cur = _v.Cursor(op.P1);
                        long rid = IntVal(aMem[op.P3]);
                        bool exists = false;
                        if (cur?.PBtCursor != null)
                        {
                            var rc2 = cur.PBtCursor.TableMoveto(rid, 0, out int pRes);
                            exists = rc2 == ResultCode.OK && pRes == 0;
                            InvalidateCursorRowCache(cur);
                            if (exists) cur.NullRow = false;
                        }

                        if (exists)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.NotFound:
                    {
                        var cur = _v.Cursor(op.P1);
                        long rid = IntVal(aMem[op.P3]);
                        bool exists = false;
                        if (cur?.PBtCursor != null)
                        {
                            var rc2 = cur.PBtCursor.TableMoveto(rid, 0, out int pRes);
                            exists = rc2 == ResultCode.OK && pRes == 0;
                            InvalidateCursorRowCache(cur);
                            if (exists) cur.NullRow = false;
                        }

                        if (!exists)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.SeekGE:
                    {
                        var cur = _v.Cursor(op.P1);
                        int nCols = op.P4.I;
                        if (UsesNativePersistentIndex(cur))
                        {
                            var nativeRc = PersistentIndexStore.SeekPrefix(cur!.PBtCursor!, cur.IndexData!,
                                aMem, op.P3, nCols, strictGreater: false, out bool nativeFound);
                            if (nativeRc != ResultCode.OK || !nativeFound)
                            {
                                cur.NullRow = true;
                                pc = op.P2;
                                continue;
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
                                IndexInfo.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3]) == 0)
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
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = false;

                            break;
                        }

                        if (cur?.PBtCursor == null) break;
                        long rid = IntVal(aMem[op.P3]);
                        var rc2 = cur.PBtCursor.TableSeekLowerBound(rid, strictGreater: false, out bool found);
                        if (rc2 != ResultCode.OK || !found)
                        {
                            cur.NullRow = true;
                            pc = op.P2;
                            continue;
                        }

                        InvalidateCursorRowCache(cur);
                        cur.NullRow = false;
                        break;
                    }

                case Opcode.SeekGT:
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
                                pc = op.P2;
                                continue;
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
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = false;

                            break;
                        }

                        if (cur?.PBtCursor == null) break;
                        long rid = IntVal(aMem[op.P3]);
                        var rc2 = cur.PBtCursor.TableSeekLowerBound(rid, strictGreater: true, out bool found);
                        if (rc2 != ResultCode.OK || !found)
                        {
                            cur.NullRow = true;
                            pc = op.P2;
                            continue;
                        }

                        InvalidateCursorRowCache(cur);
                        cur.NullRow = false;
                        break;
                    }

                case Opcode.IdxGT:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (UsesNativePersistentIndex(cur))
                        {
                            int nativeCols = op.P4.I;
                            bool rowidIsNext = nextPc < nOp &&
                                aOp[nextPc].Opcode == Opcode.IdxRowid &&
                                aOp[nextPc].P1 == op.P1;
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
                                pc = op.P2;
                                continue;
                            }
                            break;
                        }
                        if (cur?.IndexData == null || cur.NullRow)
                        {
                            pc = op.P2;
                            continue;
                        }

                        if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            pc = op.P2;
                            continue;
                        }

                        int nCols = op.P4.I;
                        if (cur.IndexReadEnd >= 0)
                        {
                            if (cur.IndexReadIdx >= cur.IndexReadEnd)
                            {
                                pc = op.P2;
                                continue;
                            }
                        }
                        else
                        {
                            int cmp = nCols == 1
                                ? IndexInfo.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3])
                                : IndexInfo.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, aMem, op.P3, nCols);
                            if (cmp > 0)
                            {
                                pc = op.P2;
                                continue;
                            }
                        }

                        break;
                    }

                case Opcode.IdxGE:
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
                                pc = op.P2;
                                continue;
                            }
                            break;
                        }
                        if (cur?.IndexData == null || cur.NullRow)
                        {
                            pc = op.P2;
                            continue;
                        }

                        if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            pc = op.P2;
                            continue;
                        }

                        int nCols = op.P4.I;
                        int cmp = nCols == 1
                            ? IndexInfo.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3])
                            : IndexInfo.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, aMem, op.P3, nCols);
                        if (cmp >= 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IdxLT:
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
                                pc = op.P2;
                                continue;
                            }
                            break;
                        }
                        if (cur?.IndexData == null || cur.NullRow)
                        {
                            pc = op.P2;
                            continue;
                        }

                        if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            pc = op.P2;
                            continue;
                        }

                        int nCols = op.P4.I;
                        int cmp = nCols == 1
                            ? IndexInfo.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3])
                            : IndexInfo.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, aMem, op.P3, nCols);
                        if (cmp < 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IdxLE:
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
                                pc = op.P2;
                                continue;
                            }
                            break;
                        }
                        if (cur?.IndexData == null || cur.NullRow)
                        {
                            pc = op.P2;
                            continue;
                        }

                        if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            pc = op.P2;
                            continue;
                        }

                        int nCols = op.P4.I;
                        int cmp = nCols == 1
                            ? IndexInfo.CompareFirstKey(cur.IndexData.Entries[cur.IndexReadIdx].Keys, in aMem[op.P3])
                            : IndexInfo.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, aMem, op.P3, nCols);
                        if (cmp <= 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IndexColumnStringNe:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (UsesNativePersistentIndex(cur))
                        {
                            if (cur!.NullRow || !TryGetPersistentIndexEntry(cur, out var nativeEntry) ||
                                (uint)op.P3 >= (uint)nativeEntry.Keys.Length)
                            {
                                pc = op.P2;
                                continue;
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
                                pc = op.P2;
                                continue;
                            }
                            break;
                        }
                        if (cur?.IndexData == null || cur.NullRow ||
                            cur.IndexReadIdx < 0 ||
                            cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            pc = op.P2;
                            continue;
                        }

                        var keys = cur.IndexData.Entries[cur.IndexReadIdx].Keys;
                        int keyColumn = op.P3;
                        if (keyColumn < 0 || keyColumn >= keys.Length)
                        {
                            pc = op.P2;
                            continue;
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
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IndexCountRange:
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
                    }

                case Opcode.IdxRowid:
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
                            if (nextPc < nOp &&
                                aOp[nextPc].Opcode == Opcode.ResultRow &&
                                aOp[nextPc].P1 == op.P2 &&
                                aOp[nextPc].P2 == 1)
                            {
                                _frame.EnsureResultRow(1);
                                if (hasEntry) _frame.ResultRow[0].SetInt64(nativeRowid);
                                else _frame.ResultRow[0].SetNull();
                                _v.Pc = nextPc + 1;
                                return StepResult.Row;
                            }
                            if (hasEntry) aMem[op.P2].SetInt64(nativeRowid);
                            else aMem[op.P2].SetNull();
                            break;
                        }
                        if (nextPc < nOp &&
                            aOp[nextPc].Opcode == Opcode.ResultRow &&
                            aOp[nextPc].P1 == op.P2 &&
                            aOp[nextPc].P2 == 1)
                        {
                            _frame.EnsureResultRow(1);

                            ref var dst = ref _frame.ResultRow[0];
                            if (cur?.IndexData == null || cur.NullRow || cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                                dst.SetNull();
                            else
                                dst.SetInt64(cur.IndexData.Entries[cur.IndexReadIdx].Rowid);

                            _v.Pc = nextPc + 1;
                            return StepResult.Row;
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
                    }

                case Opcode.IdxInsert:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.IndexData == null) break;
                        int nCols = op.P3;
                        long rowid = IntVal(aMem[op.P2 + nCols]);
                        if (UsesNativePersistentIndex(cur))
                        {
                            var nativeKeys = aMem.AsSpan(op.P2, nCols);
                            bool anyNull = false;
                            for (int i = 0; i < nativeKeys.Length; i++)
                            {
                                if ((nativeKeys[i].Flags & MemFlags.Null) == 0) continue;
                                anyNull = true;
                                break;
                            }
                            if (cur.IndexData.Unique && !anyNull)
                            {
                                var conflictRc = PersistentIndexStore.HasPrefixConflict(
                                    cur.PBtCursor!, cur.IndexData, nativeKeys, rowid,
                                    out bool conflict);
                                if (conflictRc != ResultCode.OK)
                                {
                                    _v.ZErrMsg = $"persistent index conflict probe failed: {conflictRc}";
                                    _v.Rc = (int)conflictRc;
                                    _v.EVdbeState = VdbeState.Halt;
                                    return StepResult.Error;
                                }
                                if (conflict)
                                {
                                    string colName = cur.IndexData.Columns.Count > 0
                                        ? cur.IndexData.Columns[0]
                                        : "?";
                                    throw new SatsaviException(
                                        $"UNIQUE constraint failed: {cur.IndexData.TableName}.{colName}");
                                }
                            }
                            var nativeInsertRc = PersistentIndexStore.Upsert(
                                cur.PBtCursor!, nativeKeys, rowid);
                            if (nativeInsertRc != ResultCode.OK)
                            {
                                _v.ZErrMsg = $"persistent index insert failed: {nativeInsertRc}";
                                _v.Rc = (int)nativeInsertRc;
                                _v.EVdbeState = VdbeState.Halt;
                                return StepResult.Error;
                            }
                            cur.IndexData.MarkStorageStale();
                            break;
                        }
                        var keys = new global::SatsaviDB.Vdbe.Mem[nCols];
                        for (int i = 0; i < nCols; i++)
                            keys[i] = Mem.CloneMem(aMem[op.P2 + i]);

                        if (cur.IndexData.Unique && nCols > 0)
                        {
                            bool anyNull = false;
                            for (int i = 0; i < nCols; i++)
                                if ((keys[i].Flags & MemFlags.Null) != 0)
                                {
                                    anyNull = true;
                                    break;
                                }

                            if (!anyNull)
                            {
                                int chkPos = cur.IndexData.FindFirstGE(keys, nCols);
                                if (chkPos < cur.IndexData.Entries.Count)
                                {
                                    var existing = cur.IndexData.Entries[chkPos];
                                    if (SatsaviDB.Compiler.IndexInfo.CompareKeys(existing.Keys, keys, nCols) == 0
                                        && existing.Rowid != rowid)
                                    {
                                        string colName = cur.IndexData.Columns.Count > 0
                                            ? cur.IndexData.Columns[0]
                                            : "?";
                                        throw new SatsaviDB.SatsaviException(
                                            $"UNIQUE constraint failed: {cur.IndexData.TableName}.{colName}");
                                    }
                                }
                            }
                        }

                        int pos = cur.IndexData.FindInsertPos(keys, rowid, nCols);
                        if (cur.PBtCursor != null)
                        {
                            var persistRc = PersistentIndexStore.Upsert(cur.PBtCursor, keys, rowid);
                            if (persistRc != ResultCode.OK)
                            {
                                _v.ZErrMsg = $"persistent index insert failed: {persistRc}";
                                _v.Rc = (int)persistRc;
                                _v.EVdbeState = VdbeState.Halt;
                                return StepResult.Error;
                            }
                        }
                        var entry = new IndexEntry(keys, rowid);
                        if (pos == cur.IndexData.Entries.Count)
                            cur.IndexData.Entries.Add(entry);
                        else
                            cur.IndexData.Entries.Insert(pos, entry);
                        if (_v.Db is SatsaviConnection idxInsertConn)
                            idxInsertConn.RecordIndexInsert(cur.IndexData, entry);
                        cur.IndexData.InvalidateExactKeyCache(suppressRebuild: true);
                        break;
                    }

                case Opcode.IdxDelete:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.IndexData == null) break;
                        int nCols = op.P3;
                        long rowid = IntVal(aMem[op.P2 + nCols]);
                        if (UsesNativePersistentIndex(cur))
                        {
                            var nativeDeleteRc = PersistentIndexStore.Delete(
                                cur.PBtCursor!, aMem.AsSpan(op.P2, nCols), rowid);
                            if (nativeDeleteRc != ResultCode.OK &&
                                nativeDeleteRc != ResultCode.NotFound)
                            {
                                _v.ZErrMsg = $"persistent index delete failed: {nativeDeleteRc}";
                                _v.Rc = (int)nativeDeleteRc;
                                _v.EVdbeState = VdbeState.Halt;
                                return StepResult.Error;
                            }
                            cur.IndexData.MarkStorageStale();
                            break;
                        }
                        var keys = FillSearchKeyBuf(aMem, op.P2, nCols);
                        int pos = cur.IndexData.FindExact(keys, rowid, nCols);
                        if (pos >= 0)
                        {
                            var removed = cur.IndexData.Entries[pos];
                            if (cur.PBtCursor != null)
                            {
                                var persistRc = PersistentIndexStore.Delete(cur.PBtCursor, keys, rowid);
                                if (persistRc != ResultCode.OK)
                                {
                                    _v.ZErrMsg = $"persistent index delete failed: {persistRc}";
                                    _v.Rc = (int)persistRc;
                                    _v.EVdbeState = VdbeState.Halt;
                                    return StepResult.Error;
                                }
                            }
                            cur.IndexData.Entries.RemoveAt(pos);
                            if (_v.Db is SatsaviConnection idxDeleteConn)
                                idxDeleteConn.RecordIndexDelete(cur.IndexData, removed);
                            cur.IndexData.InvalidateExactKeyCache(suppressRebuild: true);
                        }

                        break;
                    }

                case Opcode.Transaction:
                    {
                        var transactionRc = _v.Btree?.BeginTrans(op.P2, out _) ?? ResultCode.OK;
                        if (transactionRc != ResultCode.OK)
                        {
                            _v.Rc = (int)transactionRc;
                            _v.ZErrMsg = $"cannot begin transaction: {transactionRc}";
                            _v.EVdbeState = VdbeState.Halt;
                            return StepResult.Error;
                        }
                        break;
                    }

                case Opcode.IdxConflict:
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
                        int chkPos = cur.IndexData.FindFirstGE(keys, nCols);
                        if (chkPos < cur.IndexData.Entries.Count)
                        {
                            var existing = cur.IndexData.Entries[chkPos];
                            if (IndexInfo.CompareKeys(existing.Keys, keys, nCols) == 0)
                            {
                                pc = op.P2;
                                continue;
                            }
                        }

                        break;
                    }

                case Opcode.SeekLE:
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
                                pc = op.P2;
                                continue;
                            }
                            cur.NullRow = false;
                            InvalidateCursorRowCache(cur);
                            break;
                        }
                        if (cur?.IndexData == null)
                        {
                            if (cur?.PBtCursor == null) break;

                            long rid = IntVal(aMem[op.P3]);
                            var rc2 = cur.PBtCursor.TableSeekLowerBound(rid, strictGreater: true, out bool foundHigher);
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
                                pc = op.P2;
                                continue;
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
                            pc = op.P2;
                            continue;
                        }

                        cur.IndexReadIdx = pos;
                        cur.NullRow = false;
                        break;
                    }

                case Opcode.SeekLT:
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
                                pc = op.P2;
                                continue;
                            }
                            cur.NullRow = false;
                            InvalidateCursorRowCache(cur);
                            break;
                        }
                        if (cur?.IndexData == null)
                        {
                            if (cur?.PBtCursor == null) break;

                            long rid = IntVal(aMem[op.P3]);
                            var rc2 = cur.PBtCursor.TableSeekLowerBound(rid, strictGreater: false, out bool foundGreaterOrEqual);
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
                                pc = op.P2;
                                continue;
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
                            pc = op.P2;
                            continue;
                        }

                        cur.IndexReadIdx = pos;
                        cur.NullRow = false;
                        break;
                    }

                case Opcode.SeekRowid:
                    {
                        var cur = _v.Cursor(op.P1);
                        long rid = IntVal(aMem[op.P3]);
                        bool found = false;
                        if (cur?.PBtCursor != null)
                        {
                            var rc2 = cur.PBtCursor.TableMoveto(rid, 0, out int pRes);
                            found = rc2 == ResultCode.OK && pRes == 0;
                            InvalidateCursorRowCache(cur);
                            _v.CacheCtr++;
                        }

                        cur!.NullRow = !found;
                        if (!found)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.HaltIfNull:
                    {
                        if ((aMem[op.P3].Flags & MemFlags.Null) != 0)
                        {
                            _v.ZErrMsg = op.P4.Z ?? "NOT NULL constraint failed";
                            _v.EVdbeState = VdbeState.Halt;
                            _v.Rc = op.P1 != 0 ? op.P1 : 19;
                            return StepResult.Error;
                        }

                        break;
                    }

                case Opcode.ResetSorter:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter != null)
                        {
                            cur.PSorter.Reset();
                        }

                        break;
                    }

                case Opcode.IfNotZero:
                    {
                        long v = IntVal(aMem[op.P1]);
                        if (v != 0)
                        {
                            if (v > 0) aMem[op.P1].SetInt64(v - 1);
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.MemMax:
                    {
                        long a = IntVal(aMem[op.P1]);
                        long b = IntVal(aMem[op.P2]);
                        if (b > a) aMem[op.P1].SetInt64(b);
                        break;
                    }

                case Opcode.Savepoint:
                    {
                        string? spName = op.P4.Z;
                        if (spName == null) break;
                        if (_v.Btree == null) break;
                        switch (op.P1)
                        {
                            case 0: _v.Btree.BeginSavepoint(spName); break;
                            case 1: _v.Btree.ReleaseSavepoint(spName); break;
                            case 2:
                                {
                                    var rollbackRc = _v.Btree.RollbackSavepoint(spName);
                                    if (rollbackRc != ResultCode.OK)
                                    {
                                        _v.ZErrMsg = $"cannot roll back savepoint: {rollbackRc}";
                                        _v.Rc = (int)rollbackRc;
                                        _v.EVdbeState = VdbeState.Halt;
                                        return StepResult.Error;
                                    }
                                    if (_v.Db is SatsaviConnection rollbackConnection)
                                        rollbackConnection.ReloadIndexesAfterStorageRollback();
                                    break;
                                }
                        }

                        break;
                    }

                case Opcode.AutoCommit:
                    {
                        if (_v.Db is global::SatsaviDB.SatsaviConnection acConn)
                        {
                            if (op.P1 == 0)
                            {
                                if (acConn.InExplicitTransaction)
                                {
                                    _v.ZErrMsg = "cannot start a transaction within a transaction";
                                    _v.Rc = (int)ResultCode.Error;
                                    _v.EVdbeState = VdbeState.Halt;
                                    return StepResult.Error;
                                }

                                acConn.OnExplicitTransactionStarted();
                            }
                            else
                            {
                                if (!acConn.InExplicitTransaction)
                                {
                                    _v.ZErrMsg = op.P2 == 1
                                        ? "cannot rollback - no transaction is active"
                                        : "cannot commit - no transaction is active";
                                    _v.Rc = (int)ResultCode.Error;
                                    _v.EVdbeState = VdbeState.Halt;
                                    return StepResult.Error;
                                }

                                try
                                {
                                    if (op.P2 == 1)
                                        acConn.RollbackTransactionDirect();
                                    else
                                        acConn.CommitTransactionDirect();
                                }
                                catch (global::SatsaviDB.SatsaviException ex)
                                {
                                    _v.ZErrMsg = ex.Message;
                                    _v.Rc = ex.SatsaviExtendedErrorCode != 0
                                        ? ex.SatsaviExtendedErrorCode
                                        : ex.SatsaviErrorCode;
                                    _v.EVdbeState = VdbeState.Halt;
                                    return StepResult.Error;
                                }
                            }
                        }

                        break;
                    }

                case Opcode.CreateBtree:
                    {
                        string? tblTag = op.P4.Z;
                        BTree? targetBtree = _v.Btree;

                        if (tblTag != null && _v.Db is global::SatsaviDB.SatsaviConnection sconnCb)
                        {
                            var dotCb = tblTag.IndexOf('.');
                            if (dotCb > 0)
                            {
                                string schemaCb = tblTag[..dotCb];
                                string tableOnlyCb = tblTag[(dotCb + 1)..];
                                var attachedBtreeCb = sconnCb.GetAttachedBtree(schemaCb);
                                if (attachedBtreeCb != null)
                                {
                                    attachedBtreeCb.BeginTrans(1, out _);
                                    targetBtree = attachedBtreeCb;
                                    tblTag = tableOnlyCb;
                                }
                            }
                        }

                        if (targetBtree != null)
                        {
                            var rc2 = targetBtree.CreateTable(out uint rootPage, op.P1);
                            if (rc2 != ResultCode.OK)
                            {
                                _v.ZErrMsg = $"CreateBtree failed: {rc2}";
                                _v.EVdbeState = VdbeState.Halt;
                                _v.Rc = 1;
                                return StepResult.Error;
                            }

                            aMem[op.P2].SetInt64((long)rootPage);

                            if (tblTag != null && _v.Db is global::SatsaviDB.SatsaviConnection sconn2)
                            {
                                if (op.P3 == 1)
                                {
                                    var index = sconn2.Schema.FindIndex(tblTag);
                                    if (index != null) index.RootPage = (int)rootPage;
                                }
                                else
                                {
                                    var tbl = sconn2.Schema.FindTable(tblTag) ??
                                              sconn2.Schema.FindTable(op.P4.Z ?? tblTag);
                                    if (tbl != null) tbl.RootPage = (int)rootPage;
                                }
                            }
                        }

                        break;
                    }

                case Opcode.ReadCookie:
                    if (_v.Btree != null)
                    {
                        _v.Btree.GetMeta(op.P3, out var cval);
                        aMem[op.P2].SetInt64(cval);
                    }
                    else
                    {
                        aMem[op.P2].SetInt64(0);
                    }

                    break;

                case Opcode.SetCookie:
                    if (_v.Btree != null)
                        _v.Btree.UpdateMeta(op.P3, (uint)aMem[op.P2].I);
                    break;

                case Opcode.Affinity:
                    {
                        string? affinities = op.P4.Z;
                        if (affinities != null)
                            for (int i = 0; i < affinities.Length && i < op.P2; i++)
                                VdbeMem.ApplyAffinity(ref aMem[op.P1 + i], (Affinity)affinities[i], TextEncoding.Utf8);
                        break;
                    }

                case Opcode.Cast:
                    {
                        int srcReg = op.P1;
                        int dstReg = op.P2;
                        string? affStr = op.P4.Z;
                        if (srcReg != dstReg)
                            ShallowCopy(aMem[srcReg], ref aMem[dstReg]);
                        if (!string.IsNullOrEmpty(affStr))
                        {
                            var aff = affStr[0] switch
                            {
                                'I' or 'D' or 'd' => Affinity.Integer,
                                'R' or 'E' or 'e' => Affinity.Real,
                                'N' or 'C' or 'c' => Affinity.Numeric,
                                'T' or 'B' or 'b' => Affinity.Text,
                                _ => Affinity.Blob,
                            };
                            VdbeMem.ApplyAffinity(ref aMem[dstReg], aff, TextEncoding.Utf8);
                        }

                        break;
                    }

                case Opcode.LikePrefix:
                    {
                        ref readonly var value = ref aMem[op.P1];
                        bool matched = false;
                        if ((value.Flags & MemFlags.Str) != 0 && value.Z != null && op.P4.Z != null)
                        {
                            byte[] prefix = op.P4.Blob ??= Encoding.UTF8.GetBytes(op.P4.Z);
                            bool caseSensitive = _v.Db is SatsaviConnection likeConn && likeConn.CaseSensitiveLike;
                            matched = LikePrefixMatch(prefix.AsSpan(0, prefix.Length), value.Z.AsSpan(0, value.N), caseSensitive);
                        }

                        if (op.P3 != 0)
                            matched = !matched;
                        aMem[op.P2].SetInt64(matched ? 1 : 0);
                        break;
                    }

                case Opcode.LikePrefixColumn:
                    {
                        bool matched = false;
                        bool known = false;
                        if (op.P4.Z != null)
                        {
                            var cur = _v.Cursor(op.P1);
                            if (cur != null && !cur.NullRow)
                            {
                                byte[] prefix = op.P4.Blob ??= Encoding.UTF8.GetBytes(op.P4.Z);
                                bool caseSensitive = _v.Db is SatsaviConnection likeConn && likeConn.CaseSensitiveLike;
                                known = TryReadTextColumnPrefixMatch(
                                    cur,
                                    op.P2,
                                    prefix.AsSpan(0, prefix.Length),
                                    caseSensitive,
                                    _v.CacheCtr,
                                    out matched);
                            }
                        }

                        if (!known)
                            matched = false;
                        if (op.P5 != 0)
                            matched = !matched;
                        aMem[op.P3].SetInt64(matched ? 1 : 0);
                        break;
                    }

                case Opcode.Function:
                case Opcode.Function0:
                case Opcode.PureFunc:
                case Opcode.PureFunc0:
                    {
                        int nArgs = op.P1;
                        int baseArg = op.P2;
                        int resReg = op.P3;

                        var func = op.P4.FuncCache;
                        if (func == null)
                        {
                            func = FunctionRegistry.Lookup(op.P4.Z);
                            op.P4.FuncCache = func;
                        }

                        if (func?.Scalar == null)
                        {
                            aMem[resReg].SetNull();
                            break;
                        }

                        if (nArgs == 1 && TryFastUnaryStringFunction(op.P4.Z, in aMem[baseArg], ref aMem[resReg]))
                            break;

                        var argsBuf = RentArgsBuf(nArgs);
                        for (int ai = 0; ai < nArgs; ai++)
                            argsBuf[ai] = aMem[baseArg + ai];

                        _frame.FunctionContext.Reset(aMem, resReg, nArgs, _v.Db);
                        func.Scalar(_frame.FunctionContext, argsBuf);
                        break;
                    }

                case Opcode.AggStep:
                case Opcode.AggStep1:
                    {
                        int nArgs = op.P1;
                        int baseArg = op.P2;
                        int accReg = op.P3;

                        var func = op.P4.FuncCache;
                        if (func == null)
                        {
                            func = FunctionRegistry.Lookup(op.P4.Z);
                            op.P4.FuncCache = func;
                        }

                        if (!TryGetAgg(accReg, out var agg))
                        {
                            agg = AggregateContextPool.Rent();
                            SetAgg(accReg, agg);
                        }
                        var aggContext = agg!;

                        if (TryStepAggFast(func?.AggFastKind ?? SatsaviAggFastKind.None, nArgs, aMem, baseArg, aggContext))
                            break;

                        if (func?.Step == null) break;

                        var stepArgsBuf = RentArgsBuf(nArgs);
                        for (int ai = 0; ai < nArgs; ai++)
                            stepArgsBuf[ai] = aMem[baseArg + ai];

                        aggContext.ArgCount = nArgs;
                        func.Step(aggContext, stepArgsBuf);
                        break;
                    }

                case Opcode.AggFinal:
                case Opcode.AggValue:
                    {
                        int accReg = op.P1;
                        int resReg = op.P2 != 0 ? op.P2 : op.P1;

                        var func = op.P4.FuncCache;
                        if (func == null)
                        {
                            func = FunctionRegistry.Lookup(op.P4.Z);
                            op.P4.FuncCache = func;
                        }

                        if (func?.Final == null)
                        {
                            aMem[resReg].SetNull();
                            break;
                        }

                        var rentedForFinalOnly = false;
                        if (!TryGetAgg(accReg, out var agg))
                        {
                            agg = AggregateContextPool.Rent();
                            rentedForFinalOnly = true;
                        }
                        var aggContext = agg!;

                        if (TryFinalAggFast(func.AggFastKind, aggContext, ref aMem[resReg]))
                        {
                            if (rentedForFinalOnly)
                                AggregateContextPool.Return(aggContext);
                            else
                                RemoveAgg(accReg);
                            break;
                        }

                        _frame.FunctionContext.Reset(aMem, resReg, 0);
                        func.Final(aggContext, _frame.FunctionContext);

                        if (rentedForFinalOnly)
                            AggregateContextPool.Return(aggContext);
                        else
                            RemoveAgg(accReg);
                        break;
                    }

                case Opcode.Once:
                    {
                        int onceIdx = op.P1 >= 0 ? op.P1 : pc;
                        if (_frame.OnceFlags == null || onceIdx >= _frame.OnceFlags.Length)
                        {
                            int newLen = Math.Max(onceIdx + 1, _frame.OnceFlags?.Length * 2 ?? 16);
                            Array.Resize(ref _frame.OnceFlags, newLen);
                        }

                        if (_frame.OnceFlags[onceIdx] != 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        _frame.OnceFlags[onceIdx] = 1;
                    }
                    break;

                case Opcode.IncMaxid:
                    aMem[op.P2].SetInt64(1);
                    break;

                case Opcode.GroupAggOpen:
                    {
                        if (op.P4.P is GroupAggSpec spec)
                            OpenGroupAgg(spec);
                        break;
                    }

                case Opcode.GroupAggStep:
                    {
                        if (op.P4.P is GroupAggSpec spec)
                            StepGroupAgg(spec, aMem, op.P2, op.P3);
                        break;
                    }

                case Opcode.GroupAggRewind:
                    {
                        if (!RewindGroupAgg(op.P1))
                        {
                            pc = op.P2;
                            continue;
                        }
                        break;
                    }

                case Opcode.GroupAggLoad:
                    {
                        if (op.P4.P is GroupAggSpec spec)
                            LoadGroupAgg(spec, aMem, op.P2);
                        break;
                    }

                case Opcode.GroupAggNext:
                    {
                        if (NextGroupAgg(op.P1))
                        {
                            pc = op.P2;
                            continue;
                        }
                        break;
                    }

                case Opcode.TableAgg:
                    {
                        if (op.P4.P is TableAggSpec spec)
                            ExecuteTableAgg(spec, op.P1, op.P2);
                        break;
                    }

                case Opcode.RowidJoinSum:
                    {
                        var outer = _v.Cursor(op.P1);
                        var inner = _v.Cursor(op.P2);
                        if (outer?.PBtCursor != null && inner?.PBtCursor != null && op.P4.Ai is { Length: >= 6 } spec)
                            ExecuteRowidJoinSum(outer, inner, op.P3, spec);
                        else
                            aMem[op.P3].SetNull();
                        break;
                    }

                case Opcode.RowidJoinGroupLabelCountSum:
                    {
                        var outer = _v.Cursor(op.P1);
                        var inner = _v.Cursor(op.P2);
                        if (outer?.PBtCursor != null && inner?.PBtCursor != null && op.P4.Ai is { Length: >= 8 } spec)
                            ExecuteRowidJoinGroupLabelCountSum(outer, inner, op.P3, spec);
                        break;
                    }

                case Opcode.RowidJoinGroupRewind:
                    {
                        if (!RewindRowidJoinGroupResult(op.P1))
                        {
                            pc = op.P2;
                            continue;
                        }
                        break;
                    }

                case Opcode.RowidJoinGroupLoad:
                    {
                        LoadRowidJoinGroupResult(op.P1, op.P2);
                        break;
                    }

                case Opcode.RowidJoinGroupNext:
                    {
                        if (NextRowidJoinGroupResult(op.P1))
                        {
                            pc = op.P2;
                            continue;
                        }
                        break;
                    }

                case Opcode.MovingSumRowsResult:
                    {
                        if (op.P4.P is MovingSumRowsSpec spec)
                        {
                            var step = ExecuteMovingSumRowsResult(pc, nextPc, in op, spec, aMem);
                            if (step == StepResult.Row)
                                return StepResult.Row;
                            if (step == StepResult.Done)
                            {
                                pc = op.P3 > 0 ? op.P3 : nextPc;
                                continue;
                            }
                        }

                        break;
                    }

                case Opcode.LagLeadDiffRowsResult:
                    {
                        if (op.P4.P is LagLeadDiffRowsSpec spec)
                        {
                            var step = ExecuteLagLeadDiffRowsResult(pc, nextPc, in op, spec, aMem);
                            if (step == StepResult.Row)
                                return StepResult.Row;
                            if (step == StepResult.Done)
                            {
                                pc = op.P3 > 0 ? op.P3 : nextPc;
                                continue;
                            }
                        }

                        break;
                    }

                case Opcode.GroupIndexCount:
                    {
                        var idxCur = _v.Cursor(op.P1);
                        var sorterCur = _v.Cursor(op.P2);
                        var index = idxCur?.IndexData;
                        var sorter = sorterCur?.PSorter;
                        if (index == null || sorter == null || index.Entries.Count == 0)
                            break;

                        int tempBase = op.P3;
                        int groupStart = 0;
                        var entries = index.Entries;
                        for (int i = 1; i <= entries.Count; i++)
                        {
                            bool groupEnded = i == entries.Count ||
                                IndexInfo.CompareFirstKey(entries[groupStart].Keys, in entries[i].Keys[0]) != 0;
                            if (!groupEnded)
                                continue;

                            long count = i - groupStart;
                            aMem[tempBase].SetInt64(count);
                            Copy(entries[groupStart].Keys[0], ref aMem[tempBase + 1]);
                            aMem[tempBase + 2].SetInt64(count);
                            sorter.AddRow(aMem, tempBase, 3);
                            groupStart = i;
                        }
                        break;
                    }

                case Opcode.GroupIndexCountSum:
                    {
                        var idxCur = _v.Cursor(op.P1);
                        var sorterCur = _v.Cursor(op.P2);
                        var index = idxCur?.IndexData;
                        var sorter = sorterCur?.PSorter;
                        if (index == null || sorter == null || index.Entries.Count == 0)
                            break;

                        int tempBase = op.P3;
                        int sumColumn = op.P4.I;
                        int groupStart = 0;
                        var entries = index.Entries;
                        for (int i = 1; i <= entries.Count; i++)
                        {
                            bool groupEnded = i == entries.Count ||
                                IndexInfo.CompareFirstKey(entries[groupStart].Keys, in entries[i].Keys[0]) != 0;
                            if (!groupEnded)
                                continue;

                            long count = i - groupStart;
                            long sumInt = 0;
                            double sumReal = 0;
                            bool hasReal = false;
                            bool hasValue = false;

                            for (int j = groupStart; j < i; j++)
                            {
                                var keys = entries[j].Keys;
                                if (sumColumn < 0 || sumColumn >= keys.Length)
                                    continue;

                                ref readonly var value = ref keys[sumColumn];
                                if ((value.Flags & MemFlags.Real) != 0)
                                {
                                    if (!hasReal)
                                    {
                                        sumReal = sumInt;
                                        hasReal = true;
                                    }
                                    sumReal += value.R;
                                    hasValue = true;
                                }
                                else if ((value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
                                {
                                    if (hasReal)
                                        sumReal += value.I;
                                    else
                                        sumInt += value.I;
                                    hasValue = true;
                                }
                            }

                            Copy(entries[groupStart].Keys[0], ref aMem[tempBase]);
                            Copy(entries[groupStart].Keys[0], ref aMem[tempBase + 1]);
                            aMem[tempBase + 2].SetInt64(count);
                            if (!hasValue)
                                aMem[tempBase + 3].SetNull();
                            else if (hasReal)
                                aMem[tempBase + 3].SetDouble(sumReal);
                            else
                                aMem[tempBase + 3].SetInt64(sumInt);
                            sorter.AddRow(aMem, tempBase, 4);
                            groupStart = i;
                        }
                        break;
                    }

                case Opcode.SorterOpen:
                    ExecuteSorterOpen(in op);
                    break;

                case Opcode.SorterInsert:
                    ExecuteSorterInsert(in op, aMem);
                    break;

                case Opcode.SorterCheck:
                    if (ShouldJumpSorterCheck(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.SorterCheckColumnProduct:
                    if (ShouldJumpSorterColumnProduct(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.SorterSort:
                    ExecuteSorterSort(in op);
                    break;

                case Opcode.SorterData:
                    if (ExecuteSorterData(in op, nextPc, nOp, aOp, aMem))
                        return StepResult.Row;
                    break;

                case Opcode.SorterNext:
                    if (ExecuteSorterNext(in op))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.SorterKeys:
                    ExecuteSorterKeys(in op, aMem);
                    break;

                case Opcode.SorterRow:
                    ExecuteSorterRow(in op, aMem);
                    break;

                case Opcode.SorterCompare:
                    if (ShouldJumpSorterCompare(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.EphCount:
                    {
                        var cur = _v.Cursor(op.P1);
                        int count = (cur?.IsEphemeral == true && cur.EphRows != null) ? cur.EphRows.Count : 0;
                        aMem[op.P2].SetInt64(count);
                        break;
                    }

                case Opcode.EphClear:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.IsEphemeral == true && cur.EphRows != null)
                        {
                            if (cur.EphRows is EphemeralRowList erl) erl.Reset();
                            else cur.EphRows.Clear();
                            cur.EphRowHashes?.Clear();
                            cur.EphRowFingerprints?.Clear();
                            EphemeralSetPool.Return(cur.EphValueSet as EphemeralStringSet);
                            cur.EphValueSet = null;
                            EphemeralRowFingerprintSetPool.Return(cur.EphFingerprintSet as EphemeralRowFingerprintSet);
                            cur.EphFingerprintSet = null;
                            cur.EphReadIdx = 0;
                            cur.EphScanEnd = int.MaxValue;
                            cur.ARow = null;
                            cur.CacheStatus = uint.MaxValue;
                            cur.NullRow = true;
                        }

                        break;
                    }

                case Opcode.EphSeekFrom:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.IsEphemeral != true || cur.EphRows == null)
                        {
                            pc = op.P3;
                            continue;
                        }

                        var startIdx = (int)IntVal(aMem[op.P2]);
                        cur.EphScanEnd = (op.P5 > 0) ? (int)IntVal(aMem[op.P5]) : int.MaxValue;
                        int limit = Math.Min(cur.EphScanEnd, cur.EphRows.Count);
                        if (startIdx >= limit)
                        {
                            cur.NullRow = true;
                            pc = op.P3;
                            continue;
                        }

                        cur.EphReadIdx = startIdx;
                        cur.NullRow = false;
                        cur.ARow = cur.EphRows[startIdx];
                        cur.CacheStatus = 0;

                        _v.CacheCtr++;
                        break;
                    }

                case Opcode.IfSizeBetween:
                    {
                        var cur = _v.Cursor(op.P1);
                        long sz = -1;
                        if (cur?.PBtCursor != null)
                        {
                            cur.PBtCursor.First(out var res);
                            if (res == 0)
                            {
                                var est = BTree.RowCountEst(cur.PBtCursor) + 1;
                                sz = 0;
                                while (est > 1)
                                {
                                    sz++;
                                    est >>= 1;
                                }

                                sz *= 10;
                            }
                        }
                        else if (cur?.IsEphemeral == true && cur.EphRows != null)
                        {
                            var cnt = (long)cur.EphRows.Count;
                            if (cnt > 0)
                            {
                                sz = 0;
                                while (cnt > 1)
                                {
                                    sz++;
                                    cnt >>= 1;
                                }

                                sz *= 10;
                            }
                        }

                        if (sz >= op.P3 && sz <= op.P4.I)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.InitCoroutine:
                    {
                        aMem[op.P1].SetInt64(op.P3 - 1);
                        if (op.P2 != 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.AttachDb:
                    {
                        string raw = op.P4.Z ?? "";
                        int sep = raw.IndexOf("|||", StringComparison.Ordinal);
                        string filename = sep >= 0 ? raw[..sep] : raw;
                        string schemaName = sep >= 0 ? raw[(sep + 3)..] : "aux";
                        if (_v.Db is SatsaviDB.SatsaviConnection conn2)
                            conn2.AttachDatabase(filename, schemaName);
                        break;
                    }

                case Opcode.DetachDb:
                    {
                        string schemaName = op.P4.Z ?? "";
                        if (_v.Db is SatsaviDB.SatsaviConnection conn3)
                            conn3.DetachDatabase(schemaName);
                        break;
                    }

                case Opcode.JsonEachOpen:
                    ExecuteJsonEachOpen(in op);
                    break;

                case Opcode.TvfOpen:
                    ExecuteTableFunctionOpen(in op);
                    break;

                case Opcode.TypeCheck:
                    {
                        var tcMem = _v.AMem[op.P1];
                        if ((tcMem.Flags & MemFlags.Null) != 0) break;
                        int typeCode = op.P2;
                        bool typeOk = typeCode switch
                        {
                            1 =>
                                (tcMem.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ||
                                ((tcMem.Flags & MemFlags.Real) != 0 && tcMem.R == Math.Floor(tcMem.R)),
                            2 =>
                                (tcMem.Flags & (MemFlags.Int | MemFlags.IntReal | MemFlags.Real)) != 0,
                            3 =>
                                (tcMem.Flags & MemFlags.Str) != 0,
                            4 =>
                                (tcMem.Flags & MemFlags.Blob) != 0,
                            _ => true
                        };
                        if (!typeOk)
                        {
                            string typeNames2 = typeCode switch
                            {
                                1 => "INTEGER",
                                2 => "REAL",
                                3 => "TEXT",
                                4 => "BLOB",
                                _ => "?"
                            };
                            throw new InvalidOperationException(
                                $"cannot store {GetMemTypeName(tcMem)} value in {typeNames2} column {op.P4.Z}");
                        }

                        break;
                    }

                case Opcode.Analyze:
                    {
                        if (_v.Db is SatsaviConnection analyzeConn)
                        {
                            analyzeConn.RefreshIndexStatistics();
                            analyzeConn.RefreshTableStatistics();
                            GlobalConfig.Instance.QueryPlanCache.Clear();
                            analyzeConn.ClearQueryPlanCache();
                            analyzeConn.InvalidateSchemaKey();
                        }
                        break;
                    }

                case Opcode.SeekScan:
                    break;

                case Opcode.SeekHit:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur != null)
                        {
                            if (cur.SeekHit < (ushort)op.P2) cur.SeekHit = (ushort)op.P2;
                            else if (cur.SeekHit > (ushort)op.P3) cur.SeekHit = (ushort)op.P3;
                        }

                        break;
                    }

                case Opcode.SeekEnd:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur == null) break;
                        cur.SeekResult = -1;
                        if (cur.PBtCursor != null && cur.PBtCursor.EState != CursorState.Valid)
                        {
                            cur.PBtCursor.Last(out var res);
                            cur.NullRow = res != 0;
                            cur.DeferredMoveto = false;
                        }

                        break;
                    }

                case Opcode.IfNotOpen:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur == null || cur.NullRow)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IfNoHope:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur != null && cur.SeekHit >= (ushort)op.P4.I) break;
                        goto case Opcode.NotFound;
                    }
                case Opcode.Expire:
                case Opcode.TableLock:
                case Opcode.CursorLock:
                case Opcode.CursorUnlock:
                case Opcode.Trace:
                case Opcode.CursorHint:
                case Opcode.Abortable:
                case Opcode.ReleaseReg:
                case Opcode.BeginSubrtn:
                    break;

                case Opcode.IfEmpty:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur == null || cur.NullRow)
                            nextPc = op.P2;
                        break;
                    }

                case Opcode.SequenceTest:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur != null && cur.SeqCount > 0)
                            nextPc = op.P2;
                        break;
                    }

                case Opcode.RowCell:
                    {
                        var src = _v.Cursor(op.P2);
                        var dst = _v.Cursor(op.P1);
                        if (src != null && dst != null)
                            dst.ARow = src.ARow;
                        break;
                    }

                case Opcode.IncrVacuum:
                    break;

                case Opcode.Vacuum:
                    {
                        if (_v.Db is SatsaviConnection vacConn)
                            vacConn.PerformVacuum();
                        break;
                    }

                case Opcode.RowSetAdd:
                    {
                        ref Mem rsReg = ref aMem[op.P1];
                        if (rsReg.RowSet == null) rsReg.SetPooledRowSet(Utils.Memory.RowSetPool.Rent());
                        rsReg.RowSet.Add(IntVal(aMem[op.P2]));
                        break;
                    }
                case Opcode.RowSetRead:
                    {
                        ref Mem rsReg = ref aMem[op.P1];
                        if (rsReg.RowSet == null || rsReg.RowSet.Count == 0)
                        {
                            nextPc = op.P2;
                        }
                        else
                        {
                            long first = rsReg.RowSet.Min;
                            rsReg.RowSet.Remove(first);
                            aMem[op.P3].SetInt64(first);
                        }

                        break;
                    }
                case Opcode.RowSetTest:
                    {
                        ref Mem rsReg = ref aMem[op.P1];
                        long rowid = IntVal(aMem[op.P3]);
                        if (rsReg.RowSet != null && rsReg.RowSet.Contains(rowid))
                            nextPc = op.P2;
                        else
                        {
                            if (rsReg.RowSet == null) rsReg.SetPooledRowSet(Utils.Memory.RowSetPool.Rent());
                            rsReg.RowSet.Add(rowid);
                        }

                        break;
                    }

                case Opcode.RowidListAdd:
                    {
                        ref Mem listReg = ref aMem[op.P1];
                        if (listReg.Obj is not PooledRowidList list)
                        {
                            listReg.ReleaseTransientCollections();
                            list = PooledRowidListPool.Rent();
                            listReg.Obj = list;
                        }
                        list.Add(IntVal(aMem[op.P2]));
                        break;
                    }

                case Opcode.RowidListRead:
                    {
                        ref Mem listReg = ref aMem[op.P1];
                        if (listReg.Obj is not PooledRowidList list ||
                            !list.TryRead(out long rowid))
                        {
                            nextPc = op.P2;
                        }
                        else
                        {
                            aMem[op.P3].SetInt64(rowid);
                        }
                        break;
                    }

                case Opcode.Param:
                    {
                        if (_v.TriggerParams != null && op.P1 < _v.TriggerParams.Length)
                            aMem[op.P2] = _v.TriggerParams[op.P1];
                        else
                            aMem[op.P2].SetNull();
                        break;
                    }

                case Opcode.FkCounter:
                    {
                        bool treatAsDeferred = op.P1 == 0 ||
                                               (_v.Db is global::SatsaviDB.SatsaviConnection fkDfConn0 &&
                                                fkDfConn0.DeferForeignKeys);
                        if (treatAsDeferred && _v.Db is global::SatsaviDB.SatsaviConnection fkConn)
                            fkConn.DeferredFkViolations += op.P2;
                        else
                            _v.FkViolations += op.P2;
                        break;
                    }
                case Opcode.FkIfZero:
                    {
                        int count;
                        if (op.P1 == 0 && _v.Db is global::SatsaviDB.SatsaviConnection fkConn2)
                            count = fkConn2.DeferredFkViolations;
                        else
                            count = op.P1 == 0 ? _v.FkViolations : _v.FkImmViolations;
                        if (count == 0) nextPc = op.P2;
                        break;
                    }
                case Opcode.FkCheck:
                    break;

                case Opcode.Pagecount:
                    {
                        long pgcnt = _v.Btree == null
                            ? 0L
                            : op.P1 == 1
                                ? _v.Btree.FreelistCount()
                                : _v.Btree.LastPage();
                        aMem[op.P2].SetInt64(pgcnt);
                        break;
                    }
                case Opcode.MaxPgcnt:
                    {
                        if (op.P3 > 0 && _v.Btree != null)
                            _v.Btree.MaxPageCount((uint)op.P3);
                        long cur2 = _v.Btree != null ? (long)_v.Btree.LastPage() : 0L;
                        aMem[op.P2].SetInt64(cur2);
                        break;
                    }

                case Opcode.ReadDbPageSize:
                    {
                        var pgsz = _v.Btree?.GetPageSize() ?? (int)DbHeader.DefaultPageSize;
                        aMem[op.P2].SetInt64(pgsz);
                        break;
                    }

                case Opcode.ForeignKeyCheck:
                    {
                        if (!(_v.Db is global::SatsaviDB.SatsaviConnection fkConn)) break;
                        var fkTargetTable = op.P4.Z;
                        var fkSchema = fkConn.Schema;
                        var fkBase = op.P1;
                        var fkQueries = _fkQueryBuilder ??= new StringBuilder(512);
                        fkQueries.Clear();
                        var first = true;
                        var fkGlobalId = 0;

                        foreach (var fkTbl in fkSchema.AllTables())
                        {
                            if (fkTargetTable != null &&
                                !string.Equals(fkTbl.Name, fkTargetTable, System.StringComparison.OrdinalIgnoreCase))
                            {
                                fkGlobalId += fkTbl.ForeignKeys.Count;
                                continue;
                            }

                            for (var fki = 0; fki < fkTbl.ForeignKeys.Count; fki++)
                            {
                                var fk = fkTbl.ForeignKeys[fki];
                                var parentTbl = fkSchema.FindTable(fk.ParentTable);
                                string parentPkCol;
                                if (fk.ParentColName != null)
                                    parentPkCol = fk.ParentColName;
                                else if (parentTbl != null)
                                {
                                    var pkc = parentTbl.PkColumnIndex >= 0
                                        ? parentTbl.Columns[parentTbl.PkColumnIndex]
                                        : (parentTbl.Columns.Count > 0 ? parentTbl.Columns[0] : null);
                                    parentPkCol = pkc?.Name ?? "rowid";
                                }
                                else
                                    parentPkCol = "rowid";

                                var childCol = fkTbl.Columns.Count > fk.LocalColIndex
                                    ? fkTbl.Columns[fk.LocalColIndex].Name
                                    : "rowid";

                                if (!first) fkQueries.Append(" UNION ALL ");
                                fkQueries.Append(
                                    $"SELECT '{fkTbl.Name.Replace("'", "''")}', child.rowid, '{fk.ParentTable.Replace("'", "''")}', {fkGlobalId + fki} FROM \"{fkTbl.Name}\" AS child WHERE child.\"{childCol}\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"{fk.ParentTable}\" AS parent WHERE parent.\"{parentPkCol}\" = child.\"{childCol}\")");
                                first = false;
                            }

                            fkGlobalId += fkTbl.ForeignKeys.Count;
                        }

                        if (first) break;

                        using var fkStmt = fkConn.Prepare(fkQueries.ToString());
                        fkStmt.Vdbe.NoAutoCommit = true;
                        while (fkStmt.Step() == StepResult.Row)
                        {
                            var fkRow = fkStmt.Vdbe.PResultRow;
                            if (fkRow == null || fkRow.Length < 4) continue;
                            for (var ri = 0; ri < 4 && ri < fkRow.Length; ri++)
                                Copy(fkRow[ri], ref aMem[fkBase + ri]);

                            var fkResultBuf = _frame.EnsureResultRow(4);
                            ShallowCopy(aMem[fkBase], ref fkResultBuf[0]);
                            ShallowCopy(aMem[fkBase + 1], ref fkResultBuf[1]);
                            ShallowCopy(aMem[fkBase + 2], ref fkResultBuf[2]);
                            ShallowCopy(aMem[fkBase + 3], ref fkResultBuf[3]);
                            _v.Pc = nextPc;
                            pc = nextPc;
                            return StepResult.Row;
                        }

                        break;
                    }

                case Opcode.SetSubtype:
                    {
                        ShallowCopy(aMem[op.P1], ref aMem[op.P2]);
                        aMem[op.P2].ESubtype = (byte)op.P3;
                        break;
                    }
                case Opcode.GetSubtype:
                    {
                        aMem[op.P2].SetInt64(aMem[op.P1].ESubtype);
                        break;
                    }
                case Opcode.ClrSubtype:
                    {
                        aMem[op.P1].ESubtype = 0;
                        break;
                    }

                case Opcode.FilterAdd:
                    {
                        ref Mem fReg = ref aMem[op.P1];
                        if (fReg.BloomFilter == null) fReg.BloomFilter = new HashSet<long>(16);
                        long h = 0;
                        for (int i = 0; i < op.P4.I; i++)
                            h = HashMem(aMem[op.P3 + i], h);
                        fReg.BloomFilter.Add(h);
                        break;
                    }
                case Opcode.Filter:
                    {
                        ref Mem fReg = ref aMem[op.P1];
                        if (fReg.BloomFilter == null)
                        {
                            nextPc = op.P2;
                            break;
                        }

                        long h2 = 0;
                        for (int i = 0; i < op.P4.I; i++)
                            h2 = HashMem(aMem[op.P3 + i], h2);
                        if (!fReg.BloomFilter.Contains(h2))
                            nextPc = op.P2;
                        break;
                    }

                case Opcode.SetDbFlag:
                    {
                        if (_v.Db is SatsaviConnection flagConn)
                        {
                            var flagName = op.P4.Z ?? "";
                            var flagVal = op.P1 != 0;
                            switch (flagName)
                            {
                                case "vdbe_trace": flagConn.VdbeTrace = flagVal; break;
                                case "vdbe_listing": flagConn.VdbeListing = flagVal; break;
                                case "query_only": flagConn.QueryOnly = flagVal; break;
                                case "parser_trace": flagConn.ParserTrace = flagVal; break;
                                case "case_sensitive_like": flagConn.CaseSensitiveLike = flagVal; break;
                                case "writable_schema": flagConn.WritableSchema = flagVal; break;
                                case "recursive_triggers": flagConn.RecursiveTriggers = flagVal; break;
                                case "read_uncommitted": flagConn.ReadUncommitted = flagVal; break;
                                case "defer_foreign_keys": flagConn.DeferForeignKeys = flagVal; break;
                            }
                        }

                        break;
                    }

                case Opcode.GetDbFlag:
                    {
                        if (_v.Db is SatsaviConnection flagConn2)
                        {
                            var flagName2 = op.P4.Z ?? "";
                            bool flagVal2 = flagName2 switch
                            {
                                "vdbe_trace" => flagConn2.VdbeTrace,
                                "vdbe_listing" => flagConn2.VdbeListing,
                                "query_only" => flagConn2.QueryOnly,
                                "parser_trace" => flagConn2.ParserTrace,
                                "case_sensitive_like" => flagConn2.CaseSensitiveLike,
                                "writable_schema" => flagConn2.WritableSchema,
                                "recursive_triggers" => flagConn2.RecursiveTriggers,
                                "read_uncommitted" => flagConn2.ReadUncommitted,
                                "defer_foreign_keys" => flagConn2.DeferForeignKeys,
                                _ => false,
                            };
                            aMem[op.P2].SetInt64(flagVal2 ? 1 : 0);
                        }

                        break;
                    }

                case Opcode.SetDbInt:
                    {
                        if (_v.Db is SatsaviConnection siConn)
                        {
                            var siName = op.P4.Z ?? "";
                            var siVal = op.P1;
                            switch (siName)
                            {
                                case "auto_vacuum": siConn.AutoVacuum = siVal; break;
                                case "wal_autocheckpoint": siConn.WalAutoCheckpoint = siVal; break;
                                case "busy_timeout": siConn.BusyTimeout = siVal; break;
                                case "synchronous": siConn.Synchronous = siVal; break;
                            }
                        }

                        break;
                    }

                case Opcode.GetDbInt:
                    {
                        if (_v.Db is SatsaviConnection giConn)
                        {
                            var giName = op.P4.Z ?? "";
                            int giVal = giName switch
                            {
                                "auto_vacuum" => giConn.AutoVacuum,
                                "wal_autocheckpoint" => giConn.WalAutoCheckpoint,
                                "busy_timeout" => giConn.BusyTimeout,
                                "synchronous" => giConn.Synchronous,
                                _ => 0,
                            };
                            aMem[op.P2].SetInt64(giVal);
                        }

                        break;
                    }

                case Opcode.SetDbStr:
                    {
                        if (_v.Db is SatsaviConnection ssConn)
                        {
                            var sepIdx = (op.P4.Z ?? "").IndexOf("|||", StringComparison.Ordinal);
                            var ssName = sepIdx >= 0 ? op.P4.Z!.AsSpan(0, sepIdx) : (op.P4.Z ?? "").AsSpan();
                            var ssVal = sepIdx >= 0 ? op.P4.Z!.AsSpan(sepIdx + 3) : ReadOnlySpan<char>.Empty;
                            switch (ssName)
                            {
                                case "locking_mode": ssConn.LockingMode = ssVal.ToString().ToLowerInvariant(); break;
                                case "encoding": ssConn.Encoding = ssVal.ToString().ToUpperInvariant(); break;
                            }
                        }

                        break;
                    }

                case Opcode.GetDbStr:
                    {
                        if (_v.Db is SatsaviConnection gsConn)
                        {
                            var gsName = op.P4.Z ?? "";
                            string gsVal = gsName switch
                            {
                                "locking_mode" => gsConn.LockingMode,
                                "encoding" => gsConn.Encoding,
                                _ => "",
                            };
                            var gsBytes = System.Text.Encoding.UTF8.GetBytes(gsVal);
                            aMem[op.P2].SetString(gsBytes, gsBytes.Length);
                        }

                        break;
                    }

                case Opcode.CreateVirtualTable:
                    {
                        if (!(_v.Db is SatsaviConnection vtConn)) break;
                        var parts = (op.P4.Z ?? "").Split("|||");
                        if (parts.Length < 2) break;
                        var vtName = parts[0];
                        var moduleName = parts[1];
                        var moduleArgs = new List<string>(parts.Length - 2);
                        for (int _mi = 2; _mi < parts.Length; _mi++)
                            if (parts[_mi].Length > 0) moduleArgs.Add(parts[_mi]);
                        var vtSchema = vtConn.Schema;

                        if (vtSchema.FindTable(vtName) != null) break;

                        switch (moduleName)
                        {
                            case "fts5":
                                {
                                    var cols = new List<string>(moduleArgs.Count);
                                    foreach (var a in moduleArgs)
                                    {
                                        if (a.Contains('=')) continue;
                                        var trimmed = a.Trim().Trim('\'', '"');
                                        if (trimmed.Length > 0) cols.Add(trimmed);
                                    }
                                    var ti = new TableInfo { Name = vtName, IsFts5 = true };
                                    ti.Columns.Add(new ColumnInfo { Name = vtName, TypeName = "TEXT" });
                                    foreach (var col in cols)
                                        ti.Columns.Add(new ColumnInfo { Name = col, TypeName = "TEXT" });
                                    ti.FtsIndex = new FtsIndex { ContentColumns = cols };
                                    vtSchema.AddTable(ti);
                                    break;
                                }
                            case "fts5vocab":
                                {
                                    var src = moduleArgs.Count > 0 ? moduleArgs[0].Trim().Trim('\'', '"') : "";
                                    var ti = new TableInfo { Name = vtName, IsFts5Vocab = true, Fts5VocabSource = src };
                                    ti.Columns.Add(new ColumnInfo { Name = "term", TypeName = "TEXT" });
                                    ti.Columns.Add(new ColumnInfo { Name = "doc", TypeName = "INTEGER" });
                                    ti.Columns.Add(new ColumnInfo { Name = "cnt", TypeName = "INTEGER" });
                                    vtSchema.AddTable(ti);
                                    break;
                                }
                            case "rtree":
                            case "rtree_i32":
                                {
                                    var colNames = new List<string>(moduleArgs.Count);
                                    foreach (var a in moduleArgs)
                                        colNames.Add(a.Trim().Trim('\'', '"'));
                                    var ti = new TableInfo { Name = vtName, IsRTree = true };
                                    for (var ci = 0; ci < colNames.Count; ci++)
                                    {
                                        var colType = ci == 0 ? "INTEGER" : "REAL";
                                        var isPk = ci == 0;
                                        ti.Columns.Add(new ColumnInfo
                                        { Name = colNames[ci], TypeName = colType, PrimaryKey = isPk });
                                    }

                                    var rtIdx = new RTreeIndex();
                                    if (colNames.Count > 0) rtIdx.IdColumn = colNames[0];
                                    rtIdx.CoordColumns = colNames.Count > 1 ? colNames.GetRange(1, colNames.Count - 1) : new List<string>();
                                    ti.RTreeIndex = rtIdx;
                                    ti.PkColumnIndex = 0;
                                    vtSchema.AddTable(ti);
                                    break;
                                }
                        }

                        break;
                    }

                case Opcode.Yield:
                    {
                        var tmp = IntVal(aMem[op.P1]);
                        aMem[op.P1].SetInt64(pc + 1);
                        pc = (int)tmp;
                        continue;
                    }

                case Opcode.EndCoroutine:
                    {
                        var yieldPc = (int)IntVal(aMem[op.P1]);
                        aMem[op.P1].SetNull();
                        if (yieldPc >= 0 && yieldPc < nOp && aOp[yieldPc].Opcode == Opcode.Yield)
                            pc = aOp[yieldPc].P2;
                        else
                            pc = op.P2;
                        continue;
                    }

                case Opcode.MustBeInt:
                    {
                        ref var m = ref aMem[op.P1];
                        if ((m.Flags & MemFlags.Int) != 0) break;
                        if ((m.Flags & MemFlags.Real) != 0 && m.R == Math.Floor(m.R))
                        {
                            aMem[op.P1].SetInt64((long)m.R);
                            break;
                        }

                        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
                        {
                            if (Utf8Parser.TryParse(m.Z.AsSpan(0, m.N), out long iv, out _))
                            {
                                aMem[op.P1].SetInt64(iv);
                                break;
                            }
                        }

                        if (op.P2 != 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        _v.ZErrMsg = "type mismatch";
                        _v.EVdbeState = VdbeState.Halt;
                        _v.Rc = 20;
                        return StepResult.Error;
                    }

                case Opcode.RealAffinity:
                    {
                        ref var m = ref aMem[op.P1];
                        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
                            aMem[op.P1].SetDouble((double)m.I);
                        break;
                    }

                case Opcode.IsTrue:
                    {
                        ref var m = ref aMem[op.P1];
                        bool result;
                        if ((m.Flags & MemFlags.Null) != 0)
                            result = op.P3 != 0;
                        else
                            result = IntVal(m) != 0;
                        if (op.P4.I != 0) result = !result;
                        aMem[op.P2].SetInt64(result ? 1 : 0);
                        break;
                    }

                case Opcode.IsType:
                    {
                        ref var m = ref aMem[op.P2];
                        var typeMask = op.P4.I;
                        var matches =
                            ((typeMask & 1) != 0 && (m.Flags & MemFlags.Null) != 0) ||
                            ((typeMask & 2) != 0 && (m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) ||
                            ((typeMask & 4) != 0 && (m.Flags & MemFlags.Real) != 0) ||
                            ((typeMask & 8) != 0 && (m.Flags & MemFlags.Str) != 0) ||
                            ((typeMask & 16) != 0 && (m.Flags & MemFlags.Blob) != 0);
                        if (matches)
                        {
                            pc = op.P3;
                            continue;
                        }

                        break;
                    }

                case Opcode.ElseEq:
                case Opcode.CollSeq:
                case Opcode.ColumnsUsed:
                case Opcode.LoadAnalysis:
                case Opcode.ParseSchema:
                    break;

                case Opcode.Permutation:
                    {
                        _frame.Permutation = op.P4.Ai;
                        break;
                    }

                case Opcode.ResetCount:
                    _v.NChange = 0;
                    break;

                case Opcode.Count:
                    {
                        var cur = _v.Cursor(op.P1);
                        long count = 0;
                        if (cur != null)
                        {
                            if (cur.IsEphemeral && cur.EphRows != null)
                                count = cur.EphRows.Count;
                            else if (cur.PBtCursor != null)
                            {
                                cur.PBtCursor.First(out int pRes);
                                while (pRes == 0 && cur.PBtCursor.EState == CursorState.Valid)
                                {
                                    count++;
                                    var nrc = cur.PBtCursor.Next(0);
                                    if (nrc != ResultCode.OK || cur.PBtCursor.Eof()) break;
                                }
                            }
                            else if (cur.IndexData != null)
                                count = cur.IndexData.Entries.Count;
                        }

                        aMem[op.P2].SetInt64(count);
                        break;
                    }

                case Opcode.RowData:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur == null || cur.NullRow)
                        {
                            aMem[op.P2].SetNull();
                            break;
                        }

                        if (cur.ARow != null)
                        {
                            aMem[op.P2].SetBlobSpan(cur.ARow.AsSpan());
                        }
                        else if (cur.ECurType == CursorType.Pseudo && cur.PseudoReg > 0)
                        {
                            ref var srcMem = ref aMem[cur.PseudoReg];
                            if ((srcMem.Flags & MemFlags.Blob) != 0 && srcMem.Z != null)
                            {
                                aMem[op.P2].SetBlobSpan(srcMem.Z.AsSpan(0, srcMem.N));
                            }
                            else
                                aMem[op.P2].SetNull();
                        }
                        else
                            aMem[op.P2].SetNull();

                        break;
                    }

                case Opcode.Offset:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.AOffset == null || op.P2 >= cur.NField)
                        {
                            aMem[op.P3].SetNull();
                            break;
                        }

                        aMem[op.P3].SetInt64((long)cur.AOffset[op.P2]);
                        break;
                    }

                case Opcode.OffsetLimit:
                    {
                        var limit = IntVal(aMem[op.P1]);
                        var offset = op.P3 > 0 ? IntVal(aMem[op.P3]) : 0L;
                        if (offset < 0) offset = 0;
                        var combined = limit < 0 ? -1L :
                            limit > long.MaxValue - offset ? long.MaxValue : limit + offset;
                        aMem[op.P2].SetInt64(combined);
                        break;
                    }

                case Opcode.Sort:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter != null)
                        {
                            var s = cur.PSorter;
                            if (s.RowCount == 0)
                            {
                                pc = op.P2;
                                continue;
                            }

                            s.EnsureSortedIdx();

                            var comparer = new SorterComparer(s.Buf, s.Stride, s.NOrderBy, s.Desc, s.Collations);
                            Array.Sort(s.SortedIdx, 0, s.RowCount, comparer);

                            s.ReadIdx = -1;
                        }
                        else if (cur?.IsEphemeral == true && cur.EphRows != null && cur.EphRows.Count == 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.OpenDup:
                    {
                        EnsureCursor(op.P1);
                        var src = _v.Cursor(op.P2);
                        if (src == null) break;
                        var dst = _v.ApCsr[op.P1];
                        dst.ECurType = src.ECurType;
                        dst.PBtCursor = src.PBtCursor;
                        dst.IsEphemeral = src.IsEphemeral;
                        dst.EphRows = src.EphRows;
                        dst.EphRowHashes = src.EphRowHashes;
                        dst.EphRowFingerprints = src.EphRowFingerprints;
                        dst.EphFingerprintSet = src.EphFingerprintSet;
                        dst.NullRow = src.NullRow;
                        dst.IsTable = src.IsTable;
                        dst.PgnoRoot = src.PgnoRoot;
                        dst.NField = src.NField;
                        dst.IndexData = src.IndexData;
                        break;
                    }

                case Opcode.OpenPseudo:
                    {
                        EnsureCursor(op.P1);
                        var cur = _v.ApCsr[op.P1];
                        cur.ECurType = CursorType.Pseudo;
                        cur.PseudoReg = op.P2;
                        cur.NField = (short)op.P3;
                        cur.NullRow = true;
                        cur.IsTable = true;
                        break;
                    }

                case Opcode.ReopenIdx:
                    {
                        EnsureCursor(op.P1);
                        var cur = _v.ApCsr[op.P1];
                        if (cur.IndexData != null || cur.PBtCursor != null) break;
                        if (!(_v.Db is SatsaviConnection reopConn)) break;
                        var idxName = op.P4.Z ?? "";
                        var idxInfo = reopConn.Schema.FindIndex(idxName);
                        if (idxInfo != null)
                        {
                            cur.IndexData = idxInfo;
                            cur.IndexReadIdx = 0;
                            cur.NullRow = true;
                            cur.IsTable = false;
                        }

                        break;
                    }

                case Opcode.DeferredSeek:
                    {
                        var idxCur = _v.Cursor(op.P1);
                        var tblCur = _v.Cursor(op.P3);
                        if (idxCur == null || tblCur == null) break;
                        long rowid = 0;
                        if (idxCur.IndexData != null && idxCur.IndexReadIdx >= 0 &&
                            idxCur.IndexReadIdx < idxCur.IndexData.Entries.Count)
                            rowid = idxCur.IndexData.Entries[idxCur.IndexReadIdx].Rowid;
                        else if (idxCur.PBtCursor != null)
                            rowid = idxCur.PBtCursor.IntegerKey();
                        if (tblCur.PBtCursor != null)
                        {
                            tblCur.PBtCursor.TableMoveto(rowid, 0, out _);
                            InvalidateCursorRowCache(tblCur);
                            tblCur.NullRow = false;
                        }
                        else
                        {
                            tblCur.MovetoTarget = rowid;
                            tblCur.DeferredMoveto = true;
                        }

                        break;
                    }

                case Opcode.FinishSeek:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur != null && cur.DeferredMoveto && cur.PBtCursor != null)
                        {
                            cur.PBtCursor.TableMoveto(cur.MovetoTarget, 0, out _);
                            InvalidateCursorRowCache(cur);
                            cur.NullRow = false;
                            cur.DeferredMoveto = false;
                        }

                        break;
                    }

                case Opcode.NoConflict:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.IndexData == null)
                        {
                            pc = op.P2;
                            continue;
                        }

                        var nCols = op.P4.I > 0 ? op.P4.I : 1;
                        var keys = FillSearchKeyBuf(aMem, op.P3, nCols);
                        var anyNull = false;
                        for (int i = 0; i < nCols; i++)
                            if ((keys[i].Flags & MemFlags.Null) != 0)
                            {
                                anyNull = true;
                                break;
                            }

                        if (anyNull)
                        {
                            pc = op.P2;
                            continue;
                        }

                        if (UsesNativePersistentIndex(cur))
                        {
                            var conflictRc = PersistentIndexStore.HasPrefixConflict(
                                cur.PBtCursor!, cur.IndexData,
                                aMem.AsSpan(op.P3, nCols), long.MinValue,
                                out bool nativeConflict);
                            if (conflictRc != ResultCode.OK)
                            {
                                _v.ZErrMsg = $"persistent index conflict probe failed: {conflictRc}";
                                _v.Rc = (int)conflictRc;
                                _v.EVdbeState = VdbeState.Halt;
                                return StepResult.Error;
                            }
                            if (!nativeConflict)
                            {
                                pc = op.P2;
                                continue;
                            }
                            break;
                        }

                        var pos = cur.IndexData.FindFirstGE(keys, nCols);
                        var hasConflict = pos < cur.IndexData.Entries.Count &&
                                          IndexInfo.CompareKeys(cur.IndexData.Entries[pos].Keys, keys, nCols) == 0;
                        if (!hasConflict)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IFindKey:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur == null)
                        {
                            pc = op.P2;
                            continue;
                        }

                        ref var keyMem = ref aMem[op.P3];
                        var found = false;
                        if (cur.PBtCursor != null)
                        {
                            cur.PBtCursor.TableMoveto(IntVal(keyMem), 0, out var res);
                            found = res == 0;
                            if (found)
                            {
                                cur.NullRow = false;
                                InvalidateCursorRowCache(cur);
                            }
                        }
                        else if (cur.IndexData != null)
                        {

                            if (_frame.SearchKeyBuffer == null)
                                _frame.SearchKeyBuffer = MemArrayPool.Rent(16);

                            _frame.SearchKeyBuffer[0] = keyMem;
                            var pos = cur.IndexData.FindFirstGE(_frame.SearchKeyBuffer, 1);
                            if (pos < cur.IndexData.Entries.Count &&
                                IndexInfo.CompareKeys(cur.IndexData.Entries[pos].Keys, _frame.SearchKeyBuffer, 1) == 0)
                            {
                                cur.IndexReadIdx = pos;
                                cur.NullRow = false;
                                found = true;
                            }
                        }

                        if (!found)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.Clear:
                    {
                        if (_v.Btree != null)
                        {
                            _v.Btree.ClearTable((uint)op.P1, out var nDel);
                            if (op.P3 > 0) aMem[op.P3].SetInt64(IntVal(aMem[op.P3]) + nDel);
                            _v.NChange += nDel;
                        }

                        break;
                    }

                case Opcode.Destroy:
                    {
                        if (_v.Btree != null)
                            _v.Btree.DropTable((uint)op.P1, out _);
                        aMem[op.P2].SetInt64(0);
                        break;
                    }

                case Opcode.Checkpoint:
                    {
                        int nLog = 0, nCkpt = 0, busy = 0;
                        if (_v.Btree != null)
                        {
                            var ckRc = _v.Btree.Checkpoint(op.P2, out nLog, out nCkpt);
                            busy = (ckRc == ResultCode.Busy) ? 1 : 0;
                        }
                        if (op.P1 > 0)
                        {
                            aMem[op.P1].SetInt64(busy);
                            aMem[op.P1 + 1].SetInt64(nLog);
                            aMem[op.P1 + 2].SetInt64(nCkpt);
                        }
                        break;
                    }

                case Opcode.JournalMode:
                    {
                        var modeNames = new[] { "delete", "persist", "off", "truncate", "memory", "wal" };
                        int actualMode = _v.Btree?.GetJournalMode() ?? 0;
                        if (op.P3 >= 0 && op.P3 < modeNames.Length && _v.Btree != null)
                        {
                            var rc = _v.Btree.SetJournalMode(op.P3, out actualMode);
                            if (rc != ResultCode.OK)
                                throw new SatsaviDB.SatsaviException($"failed to set journal mode: {rc}");
                        }

                        var mode = (actualMode >= 0 && actualMode < modeNames.Length) ? modeNames[actualMode] : "delete";
                        var b = Encoding.UTF8.GetBytes(mode);
                        aMem[op.P2].SetString(b, b.Length);
                        break;
                    }

                case Opcode.IntegrityCk:
                    {
                        string ickResult = "ok";
                        if (_v.Db is SatsaviConnection ickConn)
                        {
                            var ickSchema = ickConn.Schema;
                            var ickSb = _fkQueryBuilder ??= new StringBuilder(512);
                            ickSb.Clear();
                            foreach (var ickTbl in ickSchema.AllTables())
                            {
                                for (var fi = 0; fi < ickTbl.ForeignKeys.Count; fi++)
                                {
                                    var fk = ickTbl.ForeignKeys[fi];
                                    var parentTbl = ickSchema.FindTable(fk.ParentTable);
                                    string parentPkCol;
                                    if (fk.ParentColName != null)
                                        parentPkCol = fk.ParentColName;
                                    else if (parentTbl != null)
                                    {
                                        var pkc = parentTbl.PkColumnIndex >= 0
                                            ? parentTbl.Columns[parentTbl.PkColumnIndex]
                                            : (parentTbl.Columns.Count > 0 ? parentTbl.Columns[0] : null);
                                        parentPkCol = pkc?.Name ?? "rowid";
                                    }
                                    else
                                        parentPkCol = "rowid";

                                    var childCol = ickTbl.Columns.Count > fk.LocalColIndex
                                        ? ickTbl.Columns[fk.LocalColIndex].Name
                                        : "rowid";

                                    var fkSql = $"SELECT 1 FROM \"{ickTbl.Name}\" AS child WHERE child.\"{childCol}\" IS NOT NULL AND NOT EXISTS (SELECT 1 FROM \"{fk.ParentTable}\" AS parent WHERE parent.\"{parentPkCol}\" = child.\"{childCol}\") LIMIT 1";
                                    try
                                    {
                                        using var fkChk = ickConn.Prepare(fkSql);
                                        fkChk.Vdbe.NoAutoCommit = true;
                                        if (fkChk.Step() == StepResult.Row)
                                        {
                                            if (ickSb.Length > 0) ickSb.Append('\n');
                                            ickSb.Append($"FOREIGN KEY constraint violation in table \"{ickTbl.Name}\" referencing \"{fk.ParentTable}\"");
                                        }
                                    }
                                    catch { /* skip tables that fail to query */ }
                                }
                            }
                            ickConn.AppendIndexIntegrityErrors(ickSb);
                            ickConn.AppendBTreeIntegrityErrors(ickSb);
                            if (ickSb.Length > 0) ickResult = ickSb.ToString();
                        }
                        var ickBytes = Encoding.UTF8.GetBytes(ickResult);
                        aMem[op.P2].SetString(ickBytes, ickBytes.Length);
                        break;
                    }

                case Opcode.DropTable:
                    {
                        var name = op.P4.Z;
                        if (name != null && _v.Db is SatsaviConnection dtConn)
                            dtConn.Schema.RemoveTable(name, op.P2 == 0 ? "main" : "temp");
                        break;
                    }

                case Opcode.DropIndex:
                    {
                        var name = op.P4.Z;
                        if (name != null && _v.Db is SatsaviConnection diConn)
                            diConn.Schema.DropIndex(name);
                        break;
                    }

                case Opcode.DropTrigger:
                    {
                        var name = op.P4.Z;
                        if (name != null && _v.Db is SatsaviConnection dtrigConn)
                            dtrigConn.Schema.DropTrigger(name);
                        break;
                    }

                case Opcode.SqlExec:
                    {
                        var sql = op.P4.Z;
                        if (!string.IsNullOrEmpty(sql) && _v.Db is SatsaviConnection seConn)
                        {
                            using var cmd = seConn.CreateCommand();
                            cmd.BypassOperationLease = true;
                            cmd.CommandText = sql;
                            try
                            {
                                cmd.ExecuteNonQuery();
                            }
                            catch
                            {
                            }
                        }

                        break;
                    }

                case Opcode.Program:
                    {
                        var sub = op.P4.PProgram;
                        if (sub == null || sub.NOp == 0) break;
                        var subVdbe = new Vdbe
                        {
                            Db = _v.Db,
                            Btree = _v.Btree,
                            AMem = new Mem[sub.NMem + 1],
                            ApCsr = new VdbeCursor[Math.Max(sub.NCsr + 1, 1)],
                            AOp = sub.AOp,
                            NOp = sub.NOp,
                            NMem = sub.NMem,
                            NCursor = sub.NCsr,
                            EVdbeState = VdbeState.Init,
                        };
                        for (var mi = 0; mi <= sub.NMem; mi++) subVdbe.AMem[mi] = new Mem();
                        for (var ci = 0; ci < subVdbe.ApCsr.Length; ci++) subVdbe.ApCsr[ci] = new VdbeCursor();
                        var subExec = new VdbeExecutor(subVdbe);
                        StepResult sr;
                        do
                        {
                            sr = subExec.Step();
                        } while (sr == StepResult.Row);

                        break;
                    }

                case Opcode.AggInverse:
                    {
                        var nArgs = op.P1;
                        var baseArg = op.P2;
                        var accReg = op.P3;

                        var func = op.P4.FuncCache;
                        if (func == null)
                        {
                            func = FunctionRegistry.Lookup(op.P4.Z);
                            op.P4.FuncCache = func;
                        }

                        if (func?.Inverse == null) break;

                        if (!TryGetAgg(accReg, out var agg))
                        {
                            agg = AggregateContextPool.Rent();
                            SetAgg(accReg, agg);
                        }

                        var invArgsBuf = RentArgsBuf(nArgs);
                        for (var ai = 0; ai < nArgs; ai++)
                            invArgsBuf[ai] = aMem[baseArg + ai];

                        agg.ArgCount = nArgs;
                        func.Inverse(agg, invArgsBuf);
                        break;
                    }

                case Opcode.VOpen:
                case Opcode.VFilter:
                case Opcode.VNext:
                case Opcode.VColumn:
                case Opcode.VUpdate:
                case Opcode.VCreate:
                case Opcode.VDestroy:
                case Opcode.VBegin:
                case Opcode.VCheck:
                case Opcode.VInitIn:
                case Opcode.VRename:
                    break;

                case Opcode.RTreeFilter:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.RTreeTable != null)
                        {
                            int numDims = op.P2;
                            int firstReg = op.P3;
                            var mins = new double[numDims];
                            var maxs = new double[numDims];
                            for (int d = 0; d < numDims; d++)
                            {
                                mins[d] = (aMem[firstReg + d * 2].Flags & MemFlags.Real) != 0
                                    ? aMem[firstReg + d * 2].R
                                    : (double)IntVal(aMem[firstReg + d * 2]);
                                maxs[d] = (aMem[firstReg + d * 2 + 1].Flags & MemFlags.Real) != 0
                                    ? aMem[firstReg + d * 2 + 1].R
                                    : (double)IntVal(aMem[firstReg + d * 2 + 1]);
                            }

                            cur.RTreeMatchRowids = cur.RTreeTable.QueryRange(mins, maxs);
                            cur.RTreeMatchIdx = 0;
                        }

                        break;
                    }

                case Opcode.BuildHashTable:
                    {
                        var spec = op.P4.P as HashJoinSpec;
                        if (spec != null)
                        {
                            ExecuteBuildHashTable(spec, aMem);
                        }

                        break;
                    }

                case Opcode.ProbeHashTable:
                    {
                        int hashTableId = op.P1;
                        int keyReg = op.P2;
                        int resultReg = op.P3;

                        if (_frame.HashTables.TryGetValue(hashTableId, out var hashTable))
                        {
                            ulong hashValue = HashJoinTable.HashMem(aMem[keyReg]);

                            long firstRowid = hashTable.ProbeFirst(hashValue);
                            aMem[resultReg].SetInt64(firstRowid);
                        }
                        else
                        {
                            aMem[resultReg].SetInt64(0);
                        }

                        break;
                    }

                case Opcode.NextHashMatch:
                    {
                        int hashTableId = op.P1;
                        int resultReg = op.P2;

                        if (_frame.HashTables.TryGetValue(hashTableId, out var hashTable))
                        {
                            long nextRowid = hashTable.ProbeNext();
                            aMem[resultReg].SetInt64(nextRowid);
                        }
                        else
                        {
                            aMem[resultReg].SetInt64(0);
                        }

                        break;
                    }

                case Opcode.AddRowToHashTable:
                    {
                        int hashTableId = op.P1;
                        int cursorIdx = op.P2;
                        int keyReg = op.P3;

                        if (_frame.HashTables.TryGetValue(hashTableId, out var hashTable))
                        {
                            var cursor = _v.Cursor(cursorIdx);
                            if (cursor != null)
                            {
                                ulong hashValue = HashJoinTable.HashMem(aMem[keyReg]);

                                long rowid = 0;
                                if (!cursor.NullRow)
                                {
                                    if (cursor.IsEphemeral)
                                        rowid = cursor.EphReadIdx + 1; // 1-based rowid for ephemeral rows
                                    else if (cursor.FtsTable != null)
                                        rowid = cursor.FtsCurrentRowid;
                                    else if (cursor.RTreeTable != null)
                                        rowid = cursor.RTreeCurrentRowid;
                                    else if (cursor.PBtCursor != null)
                                        rowid = cursor.PBtCursor.IntegerKey();
                                }

                                var rowData = new RowData
                                {
                                    Cursor = cursorIdx,
                                    RowId = rowid,
                                    Values = null,
                                    EstimatedMemoryUsage = 50
                                };

                                hashTable.Insert(hashValue, rowData);
                            }
                        }

                        break;
                    }

                    _v.ZErrMsg = $"Unimplemented opcode: {op.Opcode}";
                    _v.EVdbeState = VdbeState.Halt;
                    _v.Rc = 1;
                    return StepResult.Error;
            }

            pc = nextPc;
        }

        _v.Pc = pc;
        _v.EVdbeState = VdbeState.Halt;
        _v.Rc = 0;
        return StepResult.Done;
    }

    private void EnsureCursor(int idx)
    {
        if (_v.ApCsr.Length <= idx)
        {
            Array.Resize(ref _v.ApCsr, idx + 4);
            for (int i = _v.NCursor; i < _v.ApCsr.Length; i++)
                _v.ApCsr[i] = new VdbeCursor();
        }

        _v.ApCsr[idx] ??= new VdbeCursor();
        _v.NCursor = Math.Max(_v.NCursor, idx + 1);
    }

    // Returns a compiled subquery statement, reusing a cached one (reset to PC=0) when possible.
    // This avoids repeated parse+compile for both correlated and non-correlated subqueries.
    private SatsaviStatement GetOrPrepareStatement(global::SatsaviDB.SatsaviConnection conn, string key, string sql)
    {
        if (_frame.PreparedStatements.TryGetValue(key, out var stmt))
        {
            stmt.Reset();
            return stmt;
        }
        stmt = conn.GetOrPrepareSubquery(sql);
        _frame.PreparedStatements[key] = stmt;
        return stmt;
    }

    private Mem[] FillSearchKeyBuf(Mem[] aMem, int keyBase, int nCols)
    {
        if (_frame.SearchKeyBuffer == null || _frame.SearchKeyBuffer.Length < nCols)
        {
            if (_frame.SearchKeyBuffer != null)
            {
                Array.Clear(_frame.SearchKeyBuffer);
                MemArrayPool.Return(_frame.SearchKeyBuffer, clearBuffer: false);
            }
            _frame.SearchKeyBuffer = MemArrayPool.Rent(nCols * 2);
        }

        for (int i = 0; i < nCols; i++)
            _frame.SearchKeyBuffer[i] = aMem[keyBase + i];
        return _frame.SearchKeyBuffer;
    }

}
