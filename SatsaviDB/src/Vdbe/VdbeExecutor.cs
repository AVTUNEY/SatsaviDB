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

public sealed class VdbeExecutor
{
    private readonly Vdbe _v;
    private readonly IndexSeekBuffer _seekBuffer;
    private readonly Utf8ConversionCache _utf8Cache;

    private AggSlot[] _aggSlots = null!;
    private int _aggCount = 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetAgg(int key, out SatsaviAggContext? agg)
    {
        if (_aggSlots == null)
        {
            agg = null;
            return false;
        }

        for (int i = 0; i < _aggCount; i++)
            if (_aggSlots[i].Key == key)
            {
                agg = _aggSlots[i].Val;
                return true;
            }

        agg = null;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SetAgg(int key, SatsaviAggContext val)
    {

        if (_aggSlots == null)
        {
            // Optimization: Use initial capacity of 8 instead of 4 to reduce array copies
            _aggSlots = AggSlotArrayPool.Rent(8);
            _aggCount = 0;
        }

        for (int i = 0; i < _aggCount; i++)
            if (_aggSlots[i].Key == key)
            {
                _aggSlots[i].Val = val;
                return;
            }

        if (_aggCount == _aggSlots.Length)
        {
            // Optimization: Use growth factor of 1.5x instead of 2x for better memory use
            int newCapacity = (_aggSlots.Length * 3) / 2;
            AggSlot[] newArray = AggSlotArrayPool.Rent(newCapacity);
            Array.Copy(_aggSlots, newArray, _aggCount);
            AggSlotArrayPool.Return(_aggSlots);
            _aggSlots = newArray;
        }

        _aggSlots[_aggCount++] = new AggSlot { Key = key, Val = val };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RemoveAgg(int key)
    {
        for (int i = 0; i < _aggCount; i++)
        {
            if (_aggSlots[i].Key == key)
            {
                var agg = _aggSlots[i].Val;
                _aggSlots[i] = _aggSlots[--_aggCount];
                _aggSlots[_aggCount] = default;
                AggregateContextPool.Return(agg);
                return;
            }
        }
    }

    private readonly SatsaviContext _funcCtx = new();
    private readonly Mem[]?[] _funcArgsBySize = new Mem[]?[16];
    private Mem[]? _searchKeyBuf = null;

    private readonly Dictionary<int, HashJoinTable> _hashTables = new();
    private readonly HashJoinTablePool _hashTablePool = new(50);

    private readonly Dictionary<string, (HashSet<string>? inSet, object? scalarValue, bool cached)> _subqueryCache = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Mem[] RentArgsBuf(int n)
    {
        if ((uint)n < (uint)_funcArgsBySize.Length)
        {
            if (_funcArgsBySize[n] == null)
                _funcArgsBySize[n] = MemArrayPool.Rent(n);
            return _funcArgsBySize[n]!;
        }

        return MemArrayPool.Rent(n);
    }

    public VdbeExecutor(Vdbe v)
    {
        _v = v;
        _seekBuffer = new IndexSeekBuffer(GlobalConfig.Instance.IndexSeekBufferSize);
        _utf8Cache = new Utf8ConversionCache(capacity: 32);
    }

    private void CleanupHashTables()
    {
        foreach (var hashTable in _hashTables.Values)
        {
            _hashTablePool.Return(hashTable);
        }

        _hashTables.Clear();
    }

    private void ExecuteBuildHashTable(HashJoinSpec spec, Mem[] aMem)
    {
        if (!_hashTables.TryGetValue(spec.HashTableId, out _))
        {
            var hashTable = _hashTablePool.Rent(spec.EstimatedRows);
            _hashTables[spec.HashTableId] = hashTable;
        }
    }

    private void AddRowToHashTable(int hashTableId, ulong hashKey, Mem[] aMem, int firstValReg, int valueCount)
    {
        if (!_hashTables.TryGetValue(hashTableId, out var hashTable))
            return;

        var rowData = new RowData
        {
            Values = new object?[valueCount],
            EstimatedMemoryUsage = 50
        };

        for (int i = 0; i < valueCount; i++)
        {
            var val = aMem[firstValReg + i];
            object? objVal = null;

            if ((val.Flags & MemFlags.Int) != 0)
                objVal = val.I;
            else if ((val.Flags & MemFlags.Real) != 0)
                objVal = val.R;
            else if ((val.Flags & MemFlags.Str) != 0)
                objVal = val.Z != null ? _utf8Cache.GetOrCreate(val.Z, 0, val.N) : null;
            else if ((val.Flags & MemFlags.Blob) != 0)
                objVal = val.Z != null ? val.Z[..val.N] : null;

            rowData.Values[i] = objVal;
            if (objVal is string str)
                rowData.EstimatedMemoryUsage += str.Length;
            else if (objVal is byte[] bytes)
                rowData.EstimatedMemoryUsage += bytes.Length;
        }

        hashTable.Insert(hashKey, rowData);
    }

    public StepResult Step()
    {
        if (_v.EVdbeState == VdbeState.Halt)
            return (StepResult)_v.Rc;

        if (_v.EVdbeState == VdbeState.Init)
        {
            _v.Pc = 0;
            _v.EVdbeState = VdbeState.Run;

            _aggSlots = AggSlotArrayPool.Rent(4);
            _aggCount = 0;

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
            if (_v.EVdbeState == VdbeState.Halt && _aggSlots != null)
            {
                AggSlotArrayPool.Return(_aggSlots);
                _aggSlots = null!;
                _aggCount = 0;
            }

            if (_v.EVdbeState == VdbeState.Halt)
            {
                CleanupHashTables();
            }
        }
    }

    private StepResult ExecuteLoop()
    {
        Mem[] aMem = _v.AMem;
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
                        if (!_v.NoAutoCommit && !inExplicit) _v.Btree?.Commit();
                        return StepResult.Done;
                    }

                    _v.Btree?.Rollback(op.P1, 0);
                    return StepResult.Error;

                case Opcode.Noop:
                case Opcode.Explain:
                    break;

                case Opcode.VCallStmt:
                    {
                        var encoded = op.P4.Z;
                        if (!string.IsNullOrEmpty(encoded) && _v.Db is global::SatsaviDB.SatsaviConnection trigConn)
                        {
                            int sep1 = encoded.IndexOf('\x01');
                            string tableName = sep1 >= 0 ? encoded[..sep1] : "";
                            string rest = sep1 >= 0 ? encoded[(sep1 + 1)..] : encoded;
                            int sep2 = rest.IndexOf('\x02');
                            string whenSql = sep2 >= 0 ? rest[..sep2] : "";
                            string sql = sep2 >= 0 ? rest[(sep2 + 1)..] : rest;

                            int newBase = op.P1;
                            int nCols2 = op.P2;
                            int oldBase = op.P3;

                            if (nCols2 > 0 && !string.IsNullOrEmpty(tableName))
                            {
                                var trigTable = trigConn.Schema.FindTable(tableName, "main");
                                if (trigTable != null)
                                {
                                    trigConn.Schema.TriggerTableInfo = trigTable;
                                    if (newBase > 0)
                                    {
                                        var newRow = MemArrayPool.Rent(nCols2);
                                        for (int ni = 0; ni < nCols2; ni++)
                                        {
                                            int ri = newBase + ni;
                                            newRow[ni] = ri < aMem.Length ? aMem[ri] : new Mem();
                                        }

                                        trigConn.Schema.TriggerNewRow = newRow;
                                    }

                                    if (oldBase > 0)
                                    {
                                        var oldRow = MemArrayPool.Rent(nCols2);
                                        for (int oi = 0; oi < nCols2; oi++)
                                        {
                                            int ri = oldBase + oi;
                                            oldRow[oi] = ri < aMem.Length ? aMem[ri] : new Mem();
                                        }

                                        trigConn.Schema.TriggerOldRow = oldRow;
                                    }
                                }
                            }

                            bool shouldFire = true;
                            if (!string.IsNullOrEmpty(whenSql))
                            {
                                try
                                {
                                    using var whenCmd = trigConn.CreateCommand();
                                    whenCmd.CommandText = $"SELECT CASE WHEN ({whenSql}) THEN 1 ELSE 0 END";
                                    var whenResult = whenCmd.ExecuteScalar();
                                    shouldFire = whenResult != null && whenResult.ToString() != "0";
                                }
                                catch
                                {
                                    shouldFire = false;
                                }
                            }

                            try
                            {
                                if (shouldFire && !string.IsNullOrEmpty(sql))
                                {
                                    using var trigCmd = trigConn.CreateCommand();
                                    trigCmd.CommandText = sql;
                                    trigCmd.ExecuteNonQuery();
                                }
                            }
                            finally
                            {
                                trigConn.Schema.TriggerNewRow = null;
                                trigConn.Schema.TriggerOldRow = null;
                                trigConn.Schema.TriggerTableInfo = null;
                            }
                        }

                        break;
                    }

                case Opcode.SubQueryEval:
                    {
                        string? sqSql = op.P4.Z;
                        if (string.IsNullOrEmpty(sqSql)) break;
                        if (!(_v.Db is global::SatsaviDB.SatsaviConnection sqConn)) break;

                        int mode = op.P2;



                        var cacheKey = sqSql;

                        if (mode == 4)
                        {



                            if (_subqueryCache.TryGetValue(cacheKey, out var cached) && cached.inSet != null)
                            {
                                aMem[op.P1].Obj = cached.inSet;
                                break;
                            }

                            if (aMem[op.P1].Obj != null) break;
                            var inSet = EphemeralSetPool.Rent();
                            var inSub = sqConn.GetOrPrepareSubquery(sqSql);
                            inSub.Vdbe.NoAutoCommit = true;
                            while (inSub.Step() == StepResult.Row)
                            {
                                var inRow = inSub.Vdbe.PResultRow;
                                if (inRow?.Length > 0)
                                    inSet.Add(MemToString(inRow[0]));
                            }

                            aMem[op.P1].Obj = inSet;


                            _subqueryCache[cacheKey] = (inSet, null, true);
                            break;
                        }

                        var sub = sqConn.GetOrPrepareSubquery(sqSql);
                        sub.Vdbe.NoAutoCommit = true;

                        if (mode == 2)
                        {



                            if (_subqueryCache.TryGetValue(cacheKey, out var cached) && cached.cached)
                            {
                                if (cached.scalarValue is Mem cachedMem)
                                {
                                    Copy(cachedMem, ref aMem[op.P1]);
                                }
                                else
                                {
                                    aMem[op.P1].SetNull();
                                }

                                break;
                            }

                            if (sub.Step() == StepResult.Row)
                            {
                                var row = sub.Vdbe.PResultRow;
                                if (row?.Length > 0)
                                {
                                    Copy(row[0], ref aMem[op.P1]);

                                    var cachedMem = row[0];
                                    _subqueryCache[cacheKey] = (null, (object)cachedMem, true);
                                }
                                else
                                {
                                    aMem[op.P1].SetNull();
                                    _subqueryCache[cacheKey] = (null, null, true);
                                }
                            }
                            else
                            {
                                aMem[op.P1].SetNull();
                                _subqueryCache[cacheKey] = (null, null, true);
                            }
                        }
                        else if (mode == 3)
                        {
                            aMem[op.P1].SetInt64(sub.Step() == StepResult.Row ? 1L : 0L);
                        }
                        else if (mode == 5)
                        {
                            var eph = _v.Cursor(op.P1);
                            if (eph?.EphRows == null) break;
                            var subSet = EphemeralSetPool.Rent();
                            while (sub.Step() == StepResult.Row)
                            {
                                var row = sub.Vdbe.PResultRow;
                                if (row != null && row.Length > 0)
                                    subSet.Add(MakeRowHash(row));
                            }

                            eph.EphRows.RemoveAll(r =>
                            {
                                var desRow = DeserializeEphRow(r);
                                return !subSet.Contains(MakeRowHash(desRow));
                            });
                            var ephValueSet = EphemeralSetPool.Rent();
                            foreach (var r in eph.EphRows)
                            {
                                ephValueSet.Add(MakeRowHash(DeserializeEphRow(r)));
                            }

                            EphemeralSetPool.Return(eph.EphValueSet as EphemeralStringSet);
                            eph.EphValueSet = ephValueSet;
                            EphemeralSetPool.Return(subSet);
                        }
                        else if (mode == 6)
                        {
                            var eph = _v.Cursor(op.P1);
                            if (eph?.EphRows == null) break;
                            var subSet = EphemeralSetPool.Rent();
                            while (sub.Step() == StepResult.Row)
                            {
                                var row = sub.Vdbe.PResultRow;
                                if (row != null && row.Length > 0)
                                    subSet.Add(MakeRowHash(row));
                            }

                            eph.EphRows.RemoveAll(r =>
                            {
                                var desRow = DeserializeEphRow(r);
                                return subSet.Contains(MakeRowHash(desRow));
                            });
                            var ephValueSet = EphemeralSetPool.Rent();
                            foreach (var r in eph.EphRows)
                            {
                                ephValueSet.Add(MakeRowHash(DeserializeEphRow(r)));
                            }

                            EphemeralSetPool.Return(eph.EphValueSet as EphemeralStringSet);
                            eph.EphValueSet = ephValueSet;
                            EphemeralSetPool.Return(subSet);
                        }
                        else if (mode == 7)
                        {
                            var eph = _v.Cursor(op.P1);
                            if (eph?.EphRows == null) break;


                            var mergeSet = EphemeralSetPool.Rent();
                            var dedupedRows = EphemeralRowListPool.Rent();
                            foreach (var existRow in eph.EphRows)
                            {
                                var desRow = DeserializeEphRow(existRow);
                                if (mergeSet.Add(MakeRowHash(desRow)))
                                    dedupedRows.Add(existRow);
                            }

                            EphemeralRowListPool.Return(eph.EphRows);
                            eph.EphRows = dedupedRows;
                            EphemeralSetPool.Return(eph.EphValueSet as EphemeralStringSet);
                            eph.EphValueSet = mergeSet;


                            while (sub.Step() == StepResult.Row)
                            {
                                var row = sub.Vdbe.PResultRow;
                                if (row == null || row.Length == 0) continue;
                                string hash = MakeRowHash(row);
                                if (!eph.EphValueSet.Add(hash)) continue;
                                eph.EphRows.Add(SerializeMemRow(row));
                            }
                        }
                        else
                        {
                            var eph = _v.Cursor(op.P1);
                            if (eph?.EphRows == null) break;
                            bool dedup = mode == 1;
                            if (dedup && eph.EphValueSet == null)
                                eph.EphValueSet = EphemeralSetPool.Rent();

                            while (sub.Step() == StepResult.Row)
                            {
                                var row = sub.Vdbe.PResultRow;
                                if (row == null || row.Length == 0) continue;

                                if (dedup)
                                {
                                    string hash = MakeRowHash(row);
                                    if (!eph.EphValueSet!.Add(hash)) continue;
                                }

                                byte[] record = SerializeMemRow(row);
                                eph.EphRows.Add(record);

                                if (!dedup)
                                {
                                    if (eph.EphValueSet == null)
                                        eph.EphValueSet = EphemeralSetPool.Rent();
                                    eph.EphValueSet.Add(MemToString(row[0]));
                                }
                            }
                        }

                        break;
                    }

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
                    {
                        string? s = op.P4.Z;
                        if (s == null)
                        {
                            aMem[op.P2].SetNull();
                            break;
                        }

                        byte[] b = Encoding.UTF8.GetBytes(s);
                        aMem[op.P2].SetString(b, b.Length);
                        break;
                    }

                case Opcode.Null:

                    for (int i = op.P2; i <= (op.P3 >= op.P2 ? op.P3 : op.P2); i++)
                        aMem[i].SetNull();
                    break;

                case Opcode.Blob:
                    {
                        byte[]? b = op.P4.Blob;
                        if (b == null)
                        {
                            aMem[op.P2].SetBlob(Array.Empty<byte>(), 0);
                            break;
                        }

                        aMem[op.P2].SetBlob(b, op.P1);
                        break;
                    }

                case Opcode.SoftNull:
                    aMem[op.P2].Flags = MemFlags.Null | MemFlags.Cleared;
                    break;

                case Opcode.Move:
                    {
                        int n = op.P3;
                        for (int i = 0; i < n; i++)
                        {
                            Copy(aMem[op.P1 + i], ref aMem[op.P2 + i]);
                            aMem[op.P1 + i].SetNull();
                        }

                        break;
                    }

                case Opcode.Copy:
                    {
                        int n = op.P3 + 1;
                        for (int i = 0; i < n; i++)
                            Copy(aMem[op.P1 + i], ref aMem[op.P2 + i]);
                        break;
                    }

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
                    ArithOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], '/');
                    break;

                case Opcode.Remainder:
                    ArithOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], '%');
                    break;

                case Opcode.Concat:
                    ConcatOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3]);
                    break;

                case Opcode.Negative:
                    {
                        ref var src = ref aMem[op.P1];
                        if ((src.Flags & MemFlags.Int) != 0) aMem[op.P2].SetInt64(-src.I);
                        else if ((src.Flags & MemFlags.Real) != 0) aMem[op.P2].SetDouble(-src.R);
                        else aMem[op.P2].SetNull();
                        break;
                    }

                case Opcode.AbsValue:
                    {
                        ref var src = ref aMem[op.P1];
                        if ((src.Flags & MemFlags.Int) != 0) aMem[op.P2].SetInt64(Math.Abs(src.I));
                        else if ((src.Flags & MemFlags.Real) != 0) aMem[op.P2].SetDouble(Math.Abs(src.R));
                        else Copy(src, ref aMem[op.P2]);
                        break;
                    }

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
                    {
                        ref var m = ref aMem[op.P1];
                        long v = (m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? m.I
                            : (m.Flags & MemFlags.Real) != 0 ? (long)m.R : 0L;
                        aMem[op.P1].SetInt64(v + op.P2);
                        break;
                    }

                case Opcode.IfPos:
                    {
                        ref var m = ref aMem[op.P1];
                        long v = (m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? m.I
                            : (m.Flags & MemFlags.Real) != 0 ? (long)m.R : 0L;
                        if (v > 0)
                        {
                            if (op.P3 != 0) aMem[op.P1].SetInt64(v - op.P3);
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.DecrJumpZero:
                    {
                        ref var m = ref aMem[op.P1];
                        long v = (m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0 ? m.I : 0L;
                        if (v > long.MinValue) v--;
                        aMem[op.P1].SetInt64(v);
                        if (v == 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.Eq:
                case Opcode.Ne:
                case Opcode.Lt:
                case Opcode.Le:
                case Opcode.Gt:
                case Opcode.Ge:
                    {
                        int cmp = VdbeMem.Compare(aMem[op.P1], aMem[op.P3], null);
                        bool jump = op.Opcode switch
                        {
                            Opcode.Eq => cmp == 0,
                            Opcode.Ne => cmp != 0,
                            Opcode.Lt => cmp < 0,
                            Opcode.Le => cmp <= 0,
                            Opcode.Gt => cmp > 0,
                            Opcode.Ge => cmp >= 0,
                            _ => false,
                        };

                        bool anyNull = (aMem[op.P1].Flags & MemFlags.Null) != 0 ||
                                       (aMem[op.P3].Flags & MemFlags.Null) != 0;
                        if (anyNull)
                        {
                            jump = (op.P5 & 0x10) != 0;
                            if (!jump)
                            {
                                break;
                            }
                        }

                        if (jump)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.Compare:

                    _lastCompare = VdbeMem.Compare(aMem[op.P1], aMem[op.P3], null);
                    break;

                case Opcode.Jump:
                    if (_lastCompare < 0)
                    {
                        pc = op.P1;
                        continue;
                    }
                    else if (_lastCompare == 0)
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
                    {
                        int n = op.P2;
                        if (_v.PResultRow == null || _v.PResultRow.Length != n)
                            _v.PResultRow = MemArrayPool.Rent(n);
                        var row = _v.PResultRow;
                        for (int i = 0; i < n; i++)
                            row[i] = aMem[op.P1 + i];
                        _v.Pc = nextPc;
                        return StepResult.Row;
                    }

                case Opcode.OpenRead:
                case Opcode.OpenWrite:
                    {
                        int csr = op.P1;
                        EnsureCursor(csr);
                        var cur = _v.ApCsr[csr];
                        cur.ECurType = CursorType.BTree;
                        cur.PgnoRoot = (uint)op.P2;
                        cur.NullRow = true;
                        cur.ARow = null;
                        cur.IsTable = op.P4Type != P4Type.KeyInfo;

                        if (_v.Db is SatsaviConnection vtOpenConn)
                        {
                            var tblName = op.P4.Z;
                            if (tblName != null)
                            {
                                var dotIdx = tblName.IndexOf('.');
                                if (dotIdx > 0)
                                {
                                    string schemaPrefix = tblName[..dotIdx];
                                    var attachedBtree = vtOpenConn.GetAttachedBtree(schemaPrefix);
                                    if (attachedBtree != null)
                                    {
                                        bool wrFlag2 = op.Opcode == Opcode.OpenWrite;
                                        var rc3 = attachedBtree.OpenCursor(out BtCursor? btc2, cur.PgnoRoot, wrFlag2, null,
                                            _v.CursorPool);
                                        if (rc3 == ResultCode.OK && btc2 != null)
                                            cur.PBtCursor = btc2;
                                        break;
                                    }
                                }

                                var vtTbl = vtOpenConn.Schema.FindTable(tblName);
                                if (vtTbl?.IsFts5 == true)
                                {
                                    cur.FtsTable = vtTbl.FtsIndex;
                                    break;
                                }

                                if (vtTbl?.IsRTree == true)
                                {
                                    cur.RTreeTable = vtTbl.RTreeIndex;
                                    break;
                                }

                                if (vtTbl?.IsFts5Vocab == true)
                                {
                                    var srcFts = vtOpenConn.Schema.FindTable(vtTbl.Fts5VocabSource ?? "");
                                    if (srcFts?.FtsIndex != null)
                                    {
                                        cur.Fts5VocabRows = srcFts.FtsIndex.Inverted
                                            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                                            .Select(kv => (kv.Key, (long)kv.Value.Count, (long)kv.Value.Count))
                                            .ToList();
                                    }
                                    else
                                    {
                                        cur.Fts5VocabRows = new();
                                    }

                                    cur.Fts5VocabIdx = 0;
                                    break;
                                }

                                if (cur.PgnoRoot == 0 && vtTbl != null && vtTbl.RootPage > 0)
                                    cur.PgnoRoot = (uint)vtTbl.RootPage;
                            }
                        }

                        if (_v.Btree != null)
                        {
                            bool wrFlag = op.Opcode == Opcode.OpenWrite;
                            var existing = cur.PBtCursor;
                            if (existing != null && existing.PgnoRoot == cur.PgnoRoot
                                                 && (((existing.CurFlags & CursorFlags.Write) != 0) == wrFlag)
                                                 && existing.EState != CursorState.Fault)
                            {
                                _v.Btree.MoveToRootPub(existing);
                            }
                            else
                            {
                                existing?.Close(_v.CursorPool);
                                var rc2 = _v.Btree.OpenCursor(out BtCursor? btc, cur.PgnoRoot, wrFlag, null, _v.CursorPool);
                                if (rc2 == ResultCode.OK && btc != null)
                                    cur.PBtCursor = btc;
                            }
                        }

                        break;
                    }

                case Opcode.OpenEphemeral:
                case Opcode.OpenAutoindex:
                    {
                        int csr = op.P1;
                        EnsureCursor(csr);
                        _v.ApCsr[csr].ECurType = CursorType.BTree;
                        _v.ApCsr[csr].IsEphemeral = true;
                        _v.ApCsr[csr].NullRow = true;
                        _v.ApCsr[csr].EphRows = EphemeralRowListPool.Rent();
                        _v.ApCsr[csr].EphReadIdx = -1;
                        break;
                    }

                case Opcode.OpenIndex:
                    {
                        int csr = op.P1;
                        EnsureCursor(csr);
                        var cur = _v.ApCsr[csr];
                        cur.ECurType = CursorType.BTree;
                        cur.NullRow = true;
                        cur.ARow = null;
                        if (_v.Db is global::SatsaviDB.SatsaviConnection sconn2)
                        {
                            var idxInfo = sconn2.Schema.FindIndex(op.P4.Z ?? "");
                            cur.IndexData = idxInfo;
                        }

                        cur.IndexReadIdx = 0;
                        break;
                    }

                case Opcode.Close:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur != null)
                        {
                            cur.PBtCursor?.Close(_v.CursorPool);
                            cur.PBtCursor = null;
                            cur.PSorter?.ReleaseBuffers();
                            cur.PSorter = null;
                            cur.NullRow = true;
                        }

                        break;
                    }

                case Opcode.Rewind:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur == null)
                        {
                            pc = op.P2;
                            continue;
                        }

                        if (cur.FtsTable != null)
                        {
                            cur.FtsScanEnum = cur.FtsTable.Docs.Keys.GetEnumerator();
                            if (!cur.FtsScanEnum.MoveNext())
                            {
                                cur.NullRow = true;
                                pc = op.P2;
                                continue;
                            }

                            cur.FtsCurrentRowid = cur.FtsScanEnum.Current;
                            cur.NullRow = false;
                            break;
                        }

                        if (cur.Fts5VocabRows != null)
                        {
                            cur.Fts5VocabIdx = 0;
                            if (cur.Fts5VocabRows.Count == 0)
                            {
                                cur.NullRow = true;
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = false;
                            break;
                        }

                        if (cur.RTreeTable != null)
                        {
                            if (cur.RTreeMatchRowids != null)
                            {
                                cur.RTreeMatchIdx = 0;
                                if (cur.RTreeMatchRowids.Count == 0)
                                {
                                    cur.NullRow = true;
                                    pc = op.P2;
                                    continue;
                                }

                                cur.RTreeCurrentRowid = cur.RTreeMatchRowids[0];
                                cur.RTreeMatchIdx = 1;
                            }
                            else
                            {
                                cur.RTreeScanEnum = cur.RTreeTable.Entries.Keys.GetEnumerator();
                                if (!cur.RTreeScanEnum.MoveNext())
                                {
                                    cur.NullRow = true;
                                    pc = op.P2;
                                    continue;
                                }

                                cur.RTreeCurrentRowid = cur.RTreeScanEnum.Current;
                            }

                            cur.NullRow = false;
                            break;
                        }

                        if (cur.ECurType == CursorType.Sorter)
                        {
                            var s = cur.PSorter;
                            if (s == null || s.RowCount == 0)
                            {
                                cur.NullRow = true;
                                pc = op.P2;
                                continue;
                            }

                            s.ReadIdx = 0;
                            cur.NullRow = false;
                            break;
                        }

                        if (cur.IndexData != null)
                        {
                            cur.IndexReadIdx = 0;
                            if (cur.IndexData.Entries.Count == 0)
                            {
                                cur.NullRow = true;
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = false;
                            break;
                        }

                        if (cur.IsEphemeral && cur.EphRows != null)
                        {
                            if (cur.EphRows.Count == 0)
                            {
                                cur.NullRow = true;
                                pc = op.P2;
                                continue;
                            }

                            cur.EphReadIdx = 0;
                            cur.EphScanEnd = int.MaxValue;
                            cur.NullRow = false;
                            cur.ARow = cur.EphRows[0];
                            cur.CacheStatus = 0;
                            break;
                        }

                        if (cur.PBtCursor == null)
                        {
                            pc = op.P2;
                            continue;
                        }

                        var rc2 = cur.PBtCursor.First(out int pRes);
                        if (rc2 != ResultCode.OK || pRes != 0)
                        {
                            cur.NullRow = true;
                            pc = op.P2;
                            continue;
                        }

                        cur.NullRow = false;
                        cur.ARow = null;
                        break;
                    }

                case Opcode.Next:
                    {
                        var cur = _v.Cursor(op.P1);

                        if (cur?.FtsTable != null)
                        {
                            if (cur.FtsScanEnum != null && cur.FtsScanEnum.MoveNext())
                            {
                                cur.FtsCurrentRowid = cur.FtsScanEnum.Current;
                                cur.NullRow = false;
                                _v.CacheCtr++;
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = true;
                            break;
                        }

                        if (cur?.Fts5VocabRows != null)
                        {
                            cur.Fts5VocabIdx++;
                            if (cur.Fts5VocabIdx < cur.Fts5VocabRows.Count)
                            {
                                cur.NullRow = false;
                                _v.CacheCtr++;
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = true;
                            break;
                        }

                        if (cur?.RTreeTable != null)
                        {
                            if (cur.RTreeMatchRowids != null)
                            {
                                if (cur.RTreeMatchIdx < cur.RTreeMatchRowids.Count)
                                {
                                    cur.RTreeCurrentRowid = cur.RTreeMatchRowids[cur.RTreeMatchIdx++];
                                    cur.NullRow = false;
                                    _v.CacheCtr++;
                                    pc = op.P2;
                                    continue;
                                }

                                cur.NullRow = true;
                                break;
                            }

                            if (cur.RTreeScanEnum != null && cur.RTreeScanEnum.MoveNext())
                            {
                                cur.RTreeCurrentRowid = cur.RTreeScanEnum.Current;
                                cur.NullRow = false;
                                _v.CacheCtr++;
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = true;
                            break;
                        }

                        if (cur?.IndexData != null)
                        {
                            cur.IndexReadIdx++;
                            if (cur.IndexReadIdx < cur.IndexData.Entries.Count)
                            {
                                cur.NullRow = false;
                                _v.CacheCtr++;
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = true;
                            break;
                        }

                        if (cur?.IsEphemeral == true && cur.EphRows != null)
                        {
                            cur.EphReadIdx++;
                            int ephLimit = Math.Min(cur.EphScanEnd, cur.EphRows.Count);
                            if (cur.EphReadIdx < ephLimit)
                            {
                                cur.NullRow = false;
                                cur.ARow = cur.EphRows[cur.EphReadIdx];
                                cur.CacheStatus = 0;
                                _v.CacheCtr++;
                                pc = op.P2;
                                continue;
                            }

                            cur.NullRow = true;
                            break;
                        }

                        if (cur?.PBtCursor == null || cur.NullRow) break;
                        var rc2 = cur.PBtCursor.Next(0);
                        if (rc2 == ResultCode.OK && !cur.PBtCursor.Eof())
                        {
                            cur.NullRow = false;
                            cur.ARow = null;
                            _v.CacheCtr++;
                            pc = op.P2;
                            continue;
                        }

                        cur.NullRow = true;
                        break;
                    }

                case Opcode.Prev:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PBtCursor == null || cur.NullRow) break;
                        var rc2 = cur.PBtCursor.Previous(0);
                        if (rc2 == ResultCode.OK && !cur.PBtCursor.Eof())
                        {
                            cur.NullRow = false;
                            cur.ARow = null;
                            _v.CacheCtr++;
                            pc = op.P2;
                            continue;
                        }

                        cur.NullRow = true;
                        break;
                    }

                case Opcode.Last:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PBtCursor == null)
                        {
                            pc = op.P2;
                            continue;
                        }

                        var rc2 = cur.PBtCursor.Last(out int pRes);
                        if (rc2 != ResultCode.OK || pRes != 0)
                        {
                            cur.NullRow = true;
                            pc = op.P2;
                            continue;
                        }

                        cur.NullRow = false;
                        cur.ARow = null;
                        break;
                    }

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
                            rowid = cur.FtsTable.Docs.Count > 0 ? cur.FtsTable.Docs.Keys.Max() + 1 : 1;
                        }
                        else if (cur?.RTreeTable != null)
                        {
                            rowid = cur.RTreeTable.Entries.Count > 0 ? cur.RTreeTable.Entries.Keys.Max() + 1 : 1;
                        }
                        else if (cur?.PBtCursor != null)
                        {
                            var lrc = cur.PBtCursor.Last(out int pRes);
                            if (lrc == ResultCode.OK && pRes == 0 && !cur.PBtCursor.Eof())
                                rowid = cur.PBtCursor.IntegerKey() + 1;
                        }
                        else if (cur != null)
                            rowid = ++cur.SeqCount;

                        aMem[op.P2].SetInt64(rowid);
                        break;
                    }

                case Opcode.Column:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur == null || cur.NullRow)
                        {
                            aMem[op.P3].SetNull();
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
                                var docBytes = Encoding.UTF8.GetBytes(docVals[op.P2]);
                                aMem[op.P3].SetString(docBytes, docBytes.Length);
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
                                            var termBytes = Encoding.UTF8.GetBytes(vr.term);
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

                        if (cur.PBtCursor == null)
                        {
                            aMem[op.P3].SetNull();
                            break;
                        }

                        if (cur.ARow == null || cur.CacheStatus != _v.CacheCtr)
                        {
                            uint payloadSz = cur.PBtCursor.PayloadSize();
                            if (payloadSz == 0)
                            {
                                aMem[op.P3].SetNull();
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
                            VdbeMem.SerialGet(cur.ARow!.AsSpan((int)cur.AOffset[col]), cur.AType[col], ref aMem[op.P3]);
                        else
                            aMem[op.P3].SetNull();
                        break;
                    }

                case Opcode.MakeRecord:
                    {
                        int nField = op.P2;
                        int regBase = op.P1;

                        uint[] types = ArrayPool<uint>.Shared.Rent(nField);

                        int total = 0;
                        for (int i = 0; i < nField; i++)
                        {
                            types[i] = VdbeMem.SerialType(aMem[regBase + i], 4);
                            total += VdbeMem.SerialTypeLen(types[i]);
                        }

                        int maxHdrBytes = nField * 9 + 9;
                        byte[] hdrBuf = ArrayPool<byte>.Shared.Rent(maxHdrBytes);

                        int hdrLen = 0;
                        for (int i = 0; i < nField; i++)
                            hdrLen += WriteVarint(hdrBuf.AsSpan(hdrLen), types[i]);

                        int hdrTotal = hdrLen + VarIntLen((ulong)(hdrLen + 1));
                        int recordSize = hdrTotal + total;

                        var recordBuf = ArrayPool<byte>.Shared.Rent(recordSize);
                        int pos = WriteVarint(recordBuf.AsSpan(), (ulong)hdrTotal);
                        for (int i = 0; i < nField; i++) pos += WriteVarint(recordBuf.AsSpan(pos), types[i]);
                        for (int i = 0; i < nField; i++)
                            pos += VdbeMem.SerialPut(recordBuf.AsSpan(pos), aMem[regBase + i], types[i]);

                        aMem[op.P3].SetBlobSpan(recordBuf.AsSpan(0, pos));
                        ArrayPool<byte>.Shared.Return(recordBuf);
                        ArrayPool<byte>.Shared.Return(hdrBuf);
                        ArrayPool<uint>.Shared.Return(types);
                        break;
                    }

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
                            byte[] recDataFts = (recDataBuf.Length == recDataLen) ? recDataBuf : recDataBuf[..recDataLen];
                            var vals = DecodeRecordStrings(recDataFts);
                            cur.FtsTable.Remove(rowid);
                            cur.FtsTable.Index(rowid, vals);
                            _v.NChange++;
                            if (_v.Db is SatsaviConnection connFts)
                            {
                                connFts.LastInsertRowid = rowid;
                                connFts.Changes++;
                                connFts.TotalChanges++;
                            }

                            break;
                        }

                        if (cur.RTreeTable != null)
                        {
                            byte[] recDataRt = (recDataBuf.Length == recDataLen) ? recDataBuf : recDataBuf[..recDataLen];
                            var vals = DecodeRecordDoubles(recDataRt);
                            if (vals.Length > 0)
                            {
                                var coords = vals.Length > 1 ? vals[1..] : vals;
                                cur.RTreeTable.Entries[rowid] = coords;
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
                            byte[] recDataEph = recDataBuf.AsSpan(0, recDataLen).ToArray();
                            cur.EphRows.Add(recDataEph);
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
                            var irc = cur.PBtCursor.Insert(payload, 0, 0);
                            if (irc != ResultCode.OK)
                                _v.ZErrMsg = $"Insert failed: {irc}";
                        }

                        cur.ARow = null;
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
                                _v.NChange++;
                                if (_v.Db is SatsaviConnection connDel)
                                {
                                    connDel.Changes++;
                                    connDel.TotalChanges++;
                                }
                            }

                            cur.ARow = null;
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
                        else if (cur?.PBtCursor != null)
                        {
                            var rc2 = cur.PBtCursor.TableMoveto(rid, 0, out int pRes);
                            exists = rc2 == ResultCode.OK && pRes == 0;
                            cur.ARow = null;
                            if (exists) cur.NullRow = false;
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
                            cur.ARow = null;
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
                            cur.ARow = null;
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
                        if (cur?.IndexData == null) break;
                        int nCols = op.P4.I;
                        var keys = FillSearchKeyBuf(aMem, op.P3, nCols);


                        cur.IndexReadIdx = cur.IndexData.FindFirstGE(keys, nCols);
                        if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            cur.NullRow = true;
                            pc = op.P2;
                            continue;
                        }

                        cur.NullRow = false;


                        if (GlobalConfig.Instance.EnableIndexSeekBatching &&
                            cur.IndexReadIdx < cur.IndexData.Entries.Count - 1)
                        {
                            int prefetchCount = Math.Min(8, cur.IndexData.Entries.Count - cur.IndexReadIdx - 1);
                            for (int i = 1; i <= prefetchCount; i++)
                            {
                                if (cur.IndexReadIdx + i < cur.IndexData.Entries.Count)
                                {


                                    _ = cur.IndexData.Entries[cur.IndexReadIdx + i];
                                }
                            }
                        }
                        break;
                    }

                case Opcode.SeekGT:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.IndexData == null) break;
                        int nCols = op.P4.I;
                        var keys = FillSearchKeyBuf(aMem, op.P3, nCols);


                        cur.IndexReadIdx = cur.IndexData.FindFirstGT(keys, nCols);
                        if (cur.IndexReadIdx >= cur.IndexData.Entries.Count)
                        {
                            cur.NullRow = true;
                            pc = op.P2;
                            continue;
                        }

                        cur.NullRow = false;


                        if (GlobalConfig.Instance.EnableIndexSeekBatching &&
                            cur.IndexReadIdx < cur.IndexData.Entries.Count - 1)
                        {
                            int prefetchCount = Math.Min(8, cur.IndexData.Entries.Count - cur.IndexReadIdx - 1);
                            for (int i = 1; i <= prefetchCount; i++)
                            {
                                if (cur.IndexReadIdx + i < cur.IndexData.Entries.Count)
                                {
                                    _ = cur.IndexData.Entries[cur.IndexReadIdx + i];
                                }
                            }
                        }
                        break;
                    }

                case Opcode.IdxGT:
                    {
                        var cur = _v.Cursor(op.P1);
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
                        var keys = FillSearchKeyBuf(aMem, op.P3, nCols);
                        int cmp = IndexInfo.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, keys, nCols);
                        if (cmp > 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IdxGE:
                    {
                        var cur = _v.Cursor(op.P1);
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
                        var keys = FillSearchKeyBuf(aMem, op.P3, nCols);
                        int cmp = IndexInfo.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, keys, nCols);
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
                        var keys = FillSearchKeyBuf(aMem, op.P3, nCols);
                        int cmp = IndexInfo.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, keys, nCols);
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
                        var keys = FillSearchKeyBuf(aMem, op.P3, nCols);
                        int cmp = IndexInfo.CompareKeys(cur.IndexData.Entries[cur.IndexReadIdx].Keys, keys, nCols);
                        if (cmp <= 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IdxRowid:
                    {
                        var cur = _v.Cursor(op.P1);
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
                        var keys = new global::SatsaviDB.Vdbe.Mem[nCols];
                        for (int i = 0; i < nCols; i++)
                            keys[i] = Mem.CloneMem(aMem[op.P2 + i]);
                        long rowid = IntVal(aMem[op.P2 + nCols]);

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
                        cur.IndexData.Entries.Insert(pos, new IndexEntry(keys, rowid));
                        break;
                    }

                case Opcode.IdxDelete:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.IndexData == null) break;
                        int nCols = op.P3;
                        var keys = FillSearchKeyBuf(aMem, op.P2, nCols);
                        long rowid = IntVal(aMem[op.P2 + nCols]);
                        int pos = cur.IndexData.FindFirstGE(keys, nCols);
                        while (pos < cur.IndexData.Entries.Count)
                        {
                            var e = cur.IndexData.Entries[pos];
                            int cmp = IndexInfo.CompareKeys(e.Keys, keys, nCols);
                            if (cmp != 0) break;
                            if (e.Rowid == rowid)
                            {
                                cur.IndexData.Entries.RemoveAt(pos);
                                break;
                            }

                            pos++;
                        }

                        break;
                    }

                case Opcode.Transaction:
                    {
                        _v.Btree?.BeginTrans(op.P2, out _);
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
                        if (cur?.IndexData == null) break;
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
                        if (cur?.IndexData == null) break;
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
                            cur.ARow = null;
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
                            case 2: _v.Btree.RollbackSavepoint(spName); break;
                        }

                        break;
                    }

                case Opcode.AutoCommit:
                    {
                        if (_v.Db is global::SatsaviDB.SatsaviConnection acConn)
                        {
                            if (op.P1 == 0)
                            {
                                acConn.InExplicitTransaction = true;
                            }
                            else
                            {
                                acConn.InExplicitTransaction = false;
                                if (op.P2 == 1)
                                {
                                    acConn.DeferredFkViolations = 0;
                                    _v.Btree?.Rollback(0, 0);
                                }
                                else
                                {
                                    if (acConn.DeferredFkViolations > 0)
                                    {
                                        acConn.DeferredFkViolations = 0;
                                        _v.Btree?.Rollback(0, 0);
                                        _v.ZErrMsg = "FOREIGN KEY constraint failed";
                                        _v.Rc = ExtendedResultCode.ConstraintForeignKey;
                                        _v.EVdbeState = VdbeState.Halt;
                                        return StepResult.Error;
                                    }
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
                                var tbl = sconn2.Schema.FindTable(tblTag) ??
                                          sconn2.Schema.FindTable(op.P4.Z ?? tblTag);
                                if (tbl != null) tbl.RootPage = (int)rootPage;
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

                        var argsBuf = RentArgsBuf(nArgs);
                        for (int ai = 0; ai < nArgs; ai++)
                            argsBuf[ai] = aMem[baseArg + ai];

                        _funcCtx.Reset(aMem, resReg, nArgs, _v.Db);
                        func.Scalar(_funcCtx, argsBuf);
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

                        if (func?.Step == null) break;

                        if (!TryGetAgg(accReg, out var agg))
                        {
                            agg = AggregateContextPool.Rent();
                            SetAgg(accReg, agg);
                        }

                        var stepArgsBuf = RentArgsBuf(nArgs);
                        for (int ai = 0; ai < nArgs; ai++)
                            stepArgsBuf[ai] = aMem[baseArg + ai];

                        agg.ArgCount = nArgs;
                        func.Step(agg, stepArgsBuf);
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

                        _funcCtx.Reset(aMem, resReg, 0);
                        func.Final(agg, _funcCtx);

                        if (rentedForFinalOnly)
                            AggregateContextPool.Return(agg);
                        else
                            RemoveAgg(accReg);
                        break;
                    }

                case Opcode.Once:

                    break;

                case Opcode.IncMaxid:
                    aMem[op.P2].SetInt64(1);
                    break;

                case Opcode.SorterOpen:
                    {
                        int csr = op.P1;
                        int nOrderBy = op.P2;
                        EnsureCursor(csr);
                        var cur = _v.ApCsr[csr];
                        cur.ECurType = CursorType.Sorter;
                        cur.NullRow = true;

                        bool[] desc = null;
                        if (op.P4.Ai != null)
                        {
                            desc = Utils.Memory.SortComparisonBufferPool.RentBoolArray(op.P4.Ai.Length);
                            for (int i = 0; i < op.P4.Ai.Length; i++)
                                desc[i] = op.P4.Ai[i] != 0;
                        }
                        else
                        {
                            desc = Utils.Memory.SortComparisonBufferPool.RentBoolArray(Math.Max(nOrderBy, 0));
                        }

                        string?[]? collations = op.P4.P as string?[];
                        var sorter = new SorterState { NOrderBy = nOrderBy, Collations = collations };
                        sorter.SetPooledDesc(desc);

                        if (_v.SortMetadata != null && _v.SortMetadata.TryGetValue(csr, out var sortMeta))
                        {
                            sorter.UseExternalSort = sortMeta.UseExternalSort;
                            sorter.ExternalSortLimit = sortMeta.Limit;
                        }

                        cur.PSorter = sorter;
                        break;
                    }

                case Opcode.SorterInsert:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter == null) break;

                        var sorter = cur.PSorter;
                        int nCols2 = op.P3;

                        if (sorter.UseExternalSort && sorter.ExternalSortLimit.HasValue)
                        {
                            sorter.AddRow(aMem, op.P2, nCols2);

                            if (sorter.TopKHeapInstance == null)
                            {
                                sorter.TopKHeapInstance = new TopKHeap(
                                    k: sorter.ExternalSortLimit.Value,
                                    bufGetter: () => sorter.Buf,
                                    strideGetter: () => sorter.Stride,
                                    nOrderBy: sorter.NOrderBy,
                                    desc: sorter.Desc,
                                    collations: sorter.Collations
                                );
                            }

                            int rowIndex = sorter.RowCount - 1;
                            if (!sorter.TopKHeapInstance.TryAddRow(rowIndex))
                                sorter.RemoveLastRow();
                        }
                        else
                        {
                            sorter.AddRow(aMem, op.P2, nCols2);
                        }

                        break;
                    }

                case Opcode.SorterSort:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter == null) break;
                        var s = cur.PSorter;

                        if (s.UseExternalSort && s.TopKHeapInstance != null)
                        {
                            var sortedIndices = s.TopKHeapInstance.ExtractSorted();

                            s.EnsureSortedIdx();
                            for (int i = 0; i < sortedIndices.Length; i++)
                                s.SortedIdx[i] = sortedIndices[i];

                            for (int i = sortedIndices.Length; i < s.SortedIdx.Length; i++)
                                s.SortedIdx[i] = i;
                        }
                        else
                        {
                            s.EnsureSortedIdx();
                            var idx = s.SortedIdx;
                            int rowCount = s.RowCount;

                            var comparer = new SorterComparer(s.Buf, s.Stride, s.NOrderBy, s.Desc, s.Collations);
                            Array.Sort(idx, 0, rowCount, comparer);
                        }

                        s.ReadIdx = -1;
                        break;
                    }

                case Opcode.SorterData:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter == null) break;
                        var s = cur.PSorter;
                        if (s.ReadIdx < 0 || s.ReadIdx >= s.RowCount) break;
                        int physIdx = s.SortedIdx.Length >= s.RowCount ? s.SortedIdx[s.ReadIdx] : s.ReadIdx;
                        var row = s.Row(physIdx);
                        int dataStart = s.NOrderBy;
                        int nData2 = op.P3;
                        for (int k = 0; k < nData2 && (dataStart + k) < row.Length; k++)
                            Copy(row[dataStart + k], ref aMem[op.P2 + k]);
                        break;
                    }

                case Opcode.SorterNext:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter == null) break;
                        var s = cur.PSorter;
                        s.ReadIdx++;
                        if (s.ReadIdx < s.RowCount)
                        {
                            cur.NullRow = false;
                            pc = op.P2;
                            continue;
                        }

                        cur.NullRow = true;
                        break;
                    }

                case Opcode.SorterKeys:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter == null) break;
                        var s = cur.PSorter;
                        if (s.ReadIdx < 0 || s.ReadIdx >= s.RowCount) break;
                        int physIdx = s.SortedIdx.Length >= s.RowCount ? s.SortedIdx[s.ReadIdx] : s.ReadIdx;
                        var row = s.Row(physIdx);
                        int nKeys = op.P3;
                        for (int k = 0; k < nKeys && k < row.Length; k++)
                            Copy(row[k], ref aMem[op.P2 + k]);
                        break;
                    }

                case Opcode.SorterRow:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter == null) break;
                        var s = cur.PSorter;
                        var requestedIdx = (int)IntVal(aMem[op.P2]);
                        if (requestedIdx < 0 || requestedIdx >= s.RowCount)
                        {
                            aMem[op.P3].SetNull();
                            break;
                        }

                        int physIdx = s.SortedIdx.Length >= s.RowCount ? s.SortedIdx[requestedIdx] : requestedIdx;
                        var row = s.Row(physIdx);
                        int pos = op.P4.I >= 0
                            ? s.NOrderBy + op.P4.I
                            : -(op.P4.I + 1);
                        if (pos >= 0 && pos < row.Length)
                            Copy(row[pos], ref aMem[op.P3]);
                        else
                            aMem[op.P3].SetNull();
                        break;
                    }

                case Opcode.SorterCompare:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.PSorter == null) break;
                        var s = cur.PSorter;
                        if (s.ReadIdx < 0 || s.ReadIdx >= s.RowCount) break;
                        int physIdx = s.SortedIdx.Length >= s.RowCount ? s.SortedIdx[s.ReadIdx] : s.ReadIdx;
                        var row = s.Row(physIdx);
                        var nKeyCol = op.P4.I;
                        ref var keyMem = ref aMem[op.P3];
                        bool different = false;
                        if ((keyMem.Flags & MemFlags.Blob) != 0 && keyMem.Z != null)
                        {
                            var blobData = keyMem.Z;
                            var blobPos = 0;
                            var hdrSize = (int)ReadVarint(blobData, ref blobPos);
                            var serialTypes = new List<uint>();
                            while (blobPos < hdrSize) serialTypes.Add((uint)ReadVarint(blobData, ref blobPos));
                            var dataPos = hdrSize;
                            for (int i = 0; i < nKeyCol && i < row.Length && i < serialTypes.Count; i++)
                            {
                                var decoded = MemValuePool.RentBlob();
                                dataPos += VdbeMem.SerialGet(blobData.AsSpan(dataPos), serialTypes[i], ref decoded);
                                var cmp = VdbeMem.Compare(row[i], decoded, null);
                                MemValuePool.ReturnBlob(decoded);
                                if (cmp != 0)
                                {
                                    different = true;
                                    break;
                                }
                            }
                        }
                        else
                        {
                            for (int i = 0; i < nKeyCol && i < row.Length; i++)
                            {
                                var cmp = VdbeMem.Compare(row[i], aMem[op.P3 + i], null);
                                if (cmp != 0)
                                {
                                    different = true;
                                    break;
                                }
                            }
                        }

                        if (different)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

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
                            cur.EphRows.Clear();
                            cur.EphReadIdx = 0;
                            cur.NullRow = true;
                            cur.ARow = null;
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
                    {
                        int csr = op.P1;
                        int argR = op.P2;
                        int nArgsJ = op.P3;
                        bool isTree = op.P4.Z != null && op.P4.Z.EndsWith("_tree", StringComparison.OrdinalIgnoreCase);

                        EnsureCursor(csr);
                        var cur = _v.ApCsr[csr];
                        cur.IsEphemeral = true;
                        cur.NullRow = false;
                        if (cur.EphRows == null)
                            cur.EphRows = EphemeralRowListPool.Rent();
                        cur.EphRows.Clear();
                        cur.EphReadIdx = -1;

                        string? jsonText = null;
                        var jm = _v.AMem[argR];
                        if ((jm.Flags & MemFlags.Str) != 0 && jm.Z != null)
                            jsonText = _utf8Cache.GetOrCreate(jm.Z, 0, jm.N);
                        else if ((jm.Flags & MemFlags.Int) != 0)
                            jsonText = jm.I.ToString();
                        else if ((jm.Flags & MemFlags.Real) != 0)
                            jsonText = jm.R.ToString(System.Globalization.CultureInfo.InvariantCulture);

                        string basePath = "$";
                        if (nArgsJ >= 2)
                        {
                            var pm = _v.AMem[argR + 1];
                            if ((pm.Flags & MemFlags.Str) != 0 && pm.Z != null)
                                basePath = _utf8Cache.GetOrCreate(pm.Z, 0, pm.N);
                        }

                        if (jsonText != null)
                        {
                            try
                            {
                                using var jdoc = System.Text.Json.JsonDocument.Parse(jsonText);
                                var startEl = basePath == "$"
                                    ? jdoc.RootElement
                                    : NavigateJsonPath(jdoc.RootElement, basePath);
                                if (startEl.HasValue)
                                {
                                    int idCtr = 0;
                                    JsonEachPopulate(startEl.Value, cur.EphRows, ref idCtr, 0, basePath, isTree);
                                }
                            }
                            catch
                            {
                            }
                        }

                        break;
                    }

                case Opcode.TvfOpen:
                    {
                        int csr = op.P1;
                        int arg0Reg = op.P2;
                        int nArgs = op.P3;
                        string tvfName = op.P4.Z ?? "";

                        EnsureCursor(csr);
                        var tvfCur = _v.ApCsr[csr];
                        tvfCur.IsEphemeral = true;
                        tvfCur.NullRow = false;
                        if (tvfCur.EphRows == null)
                            tvfCur.EphRows = EphemeralRowListPool.Rent();
                        tvfCur.EphRows.Clear();
                        tvfCur.EphReadIdx = -1;

                        if (string.Equals(tvfName, "json_each", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(tvfName, "json_tree", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(tvfName, "jsonb_each", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(tvfName, "jsonb_tree", StringComparison.OrdinalIgnoreCase))
                        {
                            bool isTree2 = tvfName.EndsWith("_tree", StringComparison.OrdinalIgnoreCase);
                            string? jsonText2 = null;
                            var jm2 = _v.AMem[arg0Reg];
                            if ((jm2.Flags & MemFlags.Str) != 0 && jm2.Z != null)
                                jsonText2 = _utf8Cache.GetOrCreate(jm2.Z, 0, jm2.N);
                            else if ((jm2.Flags & MemFlags.Int) != 0)
                                jsonText2 = jm2.I.ToString();
                            else if ((jm2.Flags & MemFlags.Real) != 0)
                                jsonText2 = jm2.R.ToString(System.Globalization.CultureInfo.InvariantCulture);

                            string basePath2 = "$";
                            if (nArgs >= 2)
                            {
                                var pm2 = _v.AMem[arg0Reg + 1];
                                if ((pm2.Flags & MemFlags.Str) != 0 && pm2.Z != null)
                                    basePath2 = _utf8Cache.GetOrCreate(pm2.Z, 0, pm2.N);
                            }

                            if (jsonText2 != null)
                            {
                                try
                                {
                                    using var jdoc2 = System.Text.Json.JsonDocument.Parse(jsonText2);
                                    var startEl2 = basePath2 == "$"
                                        ? jdoc2.RootElement
                                        : NavigateJsonPath(jdoc2.RootElement, basePath2);
                                    if (startEl2.HasValue)
                                    {
                                        int idCtr2 = 0;
                                        JsonEachPopulate(startEl2.Value, tvfCur.EphRows, ref idCtr2, 0, basePath2, isTree2);
                                    }
                                }
                                catch
                                {
                                }
                            }
                        }
                        else if (string.Equals(tvfName, "pragma_table_info", StringComparison.OrdinalIgnoreCase) ||
                                 string.Equals(tvfName, "pragma_table_xinfo", StringComparison.OrdinalIgnoreCase))
                        {
                            string? tblArg = null;
                            var am0 = _v.AMem[arg0Reg];
                            if ((am0.Flags & MemFlags.Str) != 0 && am0.Z != null)
                                tblArg = _utf8Cache.GetOrCreate(am0.Z, 0, am0.N);
                            if (tblArg != null && _v.Db is SatsaviConnection ptiConn)
                            {
                                var ptiTbl = ptiConn.Schema.FindTable(tblArg, "main");
                                if (ptiTbl != null)
                                {
                                    for (int ci2 = 0; ci2 < ptiTbl.Columns.Count; ci2++)
                                    {
                                        var col2 = ptiTbl.Columns[ci2];
                                        var row2 = new Mem[6];
                                        row2[0] = new Mem { Flags = MemFlags.Int, I = ci2 };
                                        row2[1] = StringMem(col2.Name);
                                        row2[2] = StringMem(col2.TypeName ?? "");
                                        row2[3] = new Mem { Flags = MemFlags.Int, I = col2.NotNull ? 1 : 0 };
                                        row2[4] = new Mem { Flags = MemFlags.Null };
                                        row2[5] = new Mem { Flags = MemFlags.Int, I = col2.PrimaryKey ? 1 : 0 };
                                        tvfCur.EphRows.Add(SerializeMemRow(row2));
                                    }
                                }
                            }
                        }
                        else if (string.Equals(tvfName, "generate_series", StringComparison.OrdinalIgnoreCase))
                        {
                            long start = 0, stop = 0, step = 1;
                            if (nArgs >= 1)
                            {
                                var ma = _v.AMem[arg0Reg];
                                start = IntVal(ma);
                            }

                            if (nArgs >= 2)
                            {
                                var mb = _v.AMem[arg0Reg + 1];
                                stop = IntVal(mb);
                            }

                            if (nArgs >= 3)
                            {
                                var mc = _v.AMem[arg0Reg + 2];
                                step = IntVal(mc);
                                if (step == 0) step = 1;
                            }

                            if (step > 0)
                                for (long v = start; v <= stop; v += step)
                                    tvfCur.EphRows.Add(SerializeMemRow(new[] { new Mem { Flags = MemFlags.Int, I = v } }));
                            else
                                for (long v = start; v >= stop; v += step)
                                    tvfCur.EphRows.Add(SerializeMemRow(new[] { new Mem { Flags = MemFlags.Int, I = v } }));
                        }

                        break;
                    }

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
                        long pgcnt = _v.Btree != null ? (long)_v.Btree.LastPage() : 0L;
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
                        var fkQueries = new System.Text.StringBuilder();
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

                            var fkResultBuf = MemArrayPool.Rent(4);
                            fkResultBuf[0] = aMem[fkBase];
                            fkResultBuf[1] = aMem[fkBase + 1];
                            fkResultBuf[2] = aMem[fkBase + 2];
                            fkResultBuf[3] = aMem[fkBase + 3];
                            _v.PResultRow = fkResultBuf;

                            _v.Pc = nextPc;
                            pc = nextPc;
                            return StepResult.Row;
                        }

                        break;
                    }

                case Opcode.SetSubtype:
                    {
                        aMem[op.P2] = aMem[op.P1];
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
                        if (fReg.BloomFilter == null) fReg.BloomFilter = new HashSet<long>();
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
                            var ssParts = (op.P4.Z ?? "").Split("|||", 2);
                            var ssName = ssParts[0];
                            var ssVal = ssParts.Length > 1 ? ssParts[1] : "";
                            switch (ssName)
                            {
                                case "locking_mode": ssConn.LockingMode = ssVal.ToLowerInvariant(); break;
                                case "encoding": ssConn.Encoding = ssVal.ToUpperInvariant(); break;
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
                        var moduleArgs = parts.Skip(2).Where(s => s.Length > 0).ToList();
                        var vtSchema = vtConn.Schema;

                        if (vtSchema.FindTable(vtName) != null) break;

                        switch (moduleName)
                        {
                            case "fts5":
                                {
                                    var cols = moduleArgs
                                        .Where(a => !a.Contains('='))
                                        .Select(a => a.Trim().Trim('\'', '"'))
                                        .Where(a => a.Length > 0)
                                        .ToList();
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
                                    var colNames = moduleArgs.Select(a => a.Trim().Trim('\'', '"')).ToList();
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
                                    rtIdx.CoordColumns = colNames.Skip(1).ToList();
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
                        _permutation = op.P4.Ai;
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
                            else if (cur.IndexData != null)
                                count = cur.IndexData.Entries.Count;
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
                            var copy = new byte[cur.ARow.Length];
                            Array.Copy(cur.ARow, copy, cur.ARow.Length);
                            aMem[op.P2].SetBlob(copy, copy.Length);
                        }
                        else if (cur.ECurType == CursorType.Pseudo && cur.PseudoReg > 0)
                        {
                            ref var srcMem = ref aMem[cur.PseudoReg];
                            if ((srcMem.Flags & MemFlags.Blob) != 0 && srcMem.Z != null)
                            {
                                var copy = new byte[srcMem.N];
                                Array.Copy(srcMem.Z, copy, srcMem.N);
                                aMem[op.P2].SetBlob(copy, copy.Length);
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
                            tblCur.ARow = null;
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
                            cur.ARow = null;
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
                                cur.ARow = null;
                            }
                        }
                        else if (cur.IndexData != null)
                        {

                            if (_searchKeyBuf == null)
                                _searchKeyBuf = MemArrayPool.Rent(16);

                            _searchKeyBuf[0] = keyMem;
                            var pos = cur.IndexData.FindFirstGE(_searchKeyBuf, 1);
                            if (pos < cur.IndexData.Entries.Count &&
                                IndexInfo.CompareKeys(cur.IndexData.Entries[pos].Keys, _searchKeyBuf, 1) == 0)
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
                        if (_v.Btree != null)
                            _v.Btree.Checkpoint(op.P2, out _, out _);
                        if (op.P3 > 0) aMem[op.P3].SetInt64(0);
                        break;
                    }

                case Opcode.JournalMode:
                    {
                        var modeNames = new[] { "delete", "persist", "off", "truncate", "memory", "wal" };
                        var mode = (op.P3 >= 0 && op.P3 < modeNames.Length) ? modeNames[op.P3] : "delete";
                        var b = Encoding.UTF8.GetBytes(mode);
                        aMem[op.P2].SetString(b, b.Length);
                        break;
                    }

                case Opcode.IntegrityCk:
                    {
                        var b = Encoding.UTF8.GetBytes("ok");
                        aMem[op.P2].SetString(b, b.Length);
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

                            cur.RTreeMatchRowids = cur.RTreeTable.QueryRange(mins, maxs).ToList();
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

                        if (_hashTables.TryGetValue(hashTableId, out var hashTable))
                        {
                            object? keyValue = aMem[keyReg].ToObject();
                            ulong hashValue = HashJoinTable.Hash(keyValue);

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

                        if (_hashTables.TryGetValue(hashTableId, out var hashTable))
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

                        if (_hashTables.TryGetValue(hashTableId, out var hashTable))
                        {
                            var cursor = _v.Cursor(cursorIdx);
                            if (cursor != null)
                            {
                                object? keyValue = aMem[keyReg].ToObject();
                                ulong hashValue = HashJoinTable.Hash(keyValue);

                                long rowid = 0;
                                if (!cursor.NullRow)
                                {
                                    if (cursor.FtsTable != null)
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
                                    Values = Array.Empty<object>(),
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

    private int _lastCompare;
    private int[]? _permutation;

    private static string[] DecodeRecordStrings(byte[] data)
    {
        if (data == null || data.Length == 0) return Array.Empty<string>();
        int pos = 0;
        var hdrLen = (int)ReadVarint(data, ref pos);
        var types = new List<ulong>();
        var hdrEnd = hdrLen;
        while (pos < hdrEnd)
            types.Add(ReadVarint(data, ref pos));
        var results = new string[types.Count];
        for (int i = 0; i < types.Count; i++)
        {
            var t = types[i];
            if (t == 0)
            {
                results[i] = "";
                continue;
            }

            if (t >= 13 && (t & 1) == 1)
            {
                var len = (int)((t - 13) / 2);
                results[i] = Encoding.UTF8.GetString(data, pos, len);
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
                    var v = BinaryPrimitives.ReadDoubleBigEndian(data.AsSpan(pos, 8));
                    results[i] = v.ToString();
                }
                else
                {
                    long iv = 0;
                    for (int b = 0; b < sz; b++) iv = (iv << 8) | data[pos + b];
                    results[i] = iv.ToString();
                }

                pos += (int)sz;
            }
        }

        return results;
    }

    private static double[] DecodeRecordDoubles(byte[] data)
    {
        var strs = DecodeRecordStrings(data);
        var result = new double[strs.Length];
        for (int i = 0; i < strs.Length; i++)
            double.TryParse(strs[i], out result[i]);
        return result;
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

            v = (v << 7) | (ulong)(b & 0x7f);
            if ((b & 0x80) == 0) break;
        }

        return v;
    }

    private static Mem StringMem(string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        return new Mem { Flags = MemFlags.Str, Z = bytes, N = bytes.Length };
    }

    private static string GetMemTypeName(Mem m)
    {
        if ((m.Flags & MemFlags.Null) != 0) return "NULL";
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return "integer";
        if ((m.Flags & MemFlags.Real) != 0) return "real";
        if ((m.Flags & MemFlags.Str) != 0) return "text";
        if ((m.Flags & MemFlags.Blob) != 0) return "blob";
        return "unknown";
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long IntVal(Mem m)
    {
        if ((m.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0) return m.I;
        if ((m.Flags & MemFlags.Real) != 0) return (long)m.R;
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
        {
            if (System.Buffers.Text.Utf8Parser.TryParse(m.Z.AsSpan(0, m.N), out long v, out _))
                return v;
        }

        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy(Mem src, ref Mem dst)
    {
        dst.Release();
        dst.I = src.I;
        dst.R = src.R;
        dst.NZero = src.NZero;
        dst.Enc = src.Enc;
        dst.ESubtype = src.ESubtype;
        dst.Z = src.Z;
        dst.N = src.N;
        var f = src.Flags & ~MemFlags.Dyn;
        if ((f & (MemFlags.Str | MemFlags.Blob)) != 0
            && (f & (MemFlags.Static | MemFlags.Ephem)) == 0)
            f |= MemFlags.Ephem;
        dst.Flags = f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ShallowCopy(Mem src, ref Mem dst)
    {
        dst.Release();
        dst.I = src.I;
        dst.R = src.R;
        dst.NZero = src.NZero;
        dst.Z = src.Z;
        dst.N = src.N;
        dst.Enc = src.Enc;
        dst.ESubtype = src.ESubtype;
        var f = src.Flags & ~MemFlags.Dyn;
        if ((f & (MemFlags.Str | MemFlags.Blob)) != 0
            && (f & (MemFlags.Static | MemFlags.Ephem)) == 0)
            f |= MemFlags.Ephem;
        dst.Flags = f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ArithOp(Mem a, Mem b, ref Mem res, char op)
    {
        if ((a.Flags & MemFlags.Null) != 0 || (b.Flags & MemFlags.Null) != 0)
        {
            res.SetNull();
            return;
        }

        bool aInt = (a.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        bool bInt = (b.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
        if (aInt && bInt && op != '/')
        {
            long ia = a.I, ib = b.I;
            long r = op switch
            {
                '+' => ia + ib,
                '-' => ia - ib,
                '*' => ia * ib,
                '%' => ib == 0 ? 0 : ia % ib,
                _ => 0
            };
            res.SetInt64(r);
        }
        else if (aInt && bInt && op == '/')
        {
            if (b.I == 0)
            {
                res.SetNull();
                return;
            }

            res.SetInt64(a.I / b.I);
        }
        else
        {
            double da = aInt ? (double)a.I : a.R;
            double db = bInt ? (double)b.I : b.R;
            double dr = op switch
            {
                '+' => da + db,
                '-' => da - db,
                '*' => da * db,
                '/' => db == 0 ? 0.0 : da / db,
                '%' => db == 0 ? 0.0 : da % db,
                _ => 0
            };
            res.SetDouble(dr);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ConcatOp(Mem a, Mem b, ref Mem res)
    {
        if ((a.Flags & MemFlags.Null) != 0 || (b.Flags & MemFlags.Null) != 0)
        {
            res.SetNull();
            return;
        }

        VdbeMem.Stringify(ref a);
        VdbeMem.Stringify(ref b);
        int lena = a.N, lenb = b.N;
        int total = lena + lenb;
        var buf = new byte[total];
        if (a.Z != null && lena > 0) a.Z.AsSpan(0, lena).CopyTo(buf);
        if (b.Z != null && lenb > 0) b.Z.AsSpan(0, lenb).CopyTo(buf.AsSpan(lena));
        res.SetString(buf, total);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void LogicOp(Mem a, Mem b, ref Mem res, bool isOr)
    {
        bool aNul = (a.Flags & MemFlags.Null) != 0;
        bool bNul = (b.Flags & MemFlags.Null) != 0;
        long ia = aNul ? 0 : IntVal(a);
        long ib = bNul ? 0 : IntVal(b);
        if (isOr)
        {
            if (ia != 0 || ib != 0) res.SetInt64(1);
            else if (aNul || bNul) res.SetNull();
            else res.SetInt64(0);
        }
        else
        {
            if (ia == 0 || ib == 0) res.SetInt64(0);
            else if (aNul || bNul) res.SetNull();
            else res.SetInt64(1);
        }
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

    private Mem[] FillSearchKeyBuf(Mem[] aMem, int keyBase, int nCols)
    {
        if (_searchKeyBuf == null || _searchKeyBuf.Length < nCols)
        {

            _searchKeyBuf = MemArrayPool.Rent(nCols * 2);
        }

        for (int i = 0; i < nCols; i++)
            _searchKeyBuf[i] = aMem[keyBase + i];
        return _searchKeyBuf;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ParseRowHeader(VdbeCursor cur, byte[] data)
    {
        cur.ARow = data;

        ReadOnlySpan<byte> span = data;
        int pos = BTree.ReadVarInt(span, 0, out uint hdrSize);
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
            int nb = BTree.ReadVarInt(span, pos, out uint st);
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

    private static Mem[] DeserializeEphRow(byte[] data)
    {
        var (hdrSize, pos) = BTree.ReadVarInt(data, 0);
        var headerEnd = (int)hdrSize;
        const int StackMax = 64;
        Span<uint> typesSpan = stackalloc uint[StackMax];
        Span<uint> offsetsSpan = stackalloc uint[StackMax];
        uint[]? typesHeap = null;
        uint[]? offsetsHeap = null;
        int count = 0;
        uint dataOff = (uint)headerEnd;
        while (pos < headerEnd)
        {
            var (st, nb) = BTree.ReadVarInt(data, pos);
            pos += nb;
            if (count < StackMax)
            {
                offsetsSpan[count] = dataOff;
                typesSpan[count] = st;
            }
            else
            {
                if (typesHeap == null)
                {
                    typesHeap = new uint[StackMax * 2];
                    offsetsHeap = new uint[StackMax * 2];
                    typesSpan.CopyTo(typesHeap);
                    offsetsSpan.CopyTo(offsetsHeap);
                }
                else if (count == typesHeap.Length)
                {
                    Array.Resize(ref typesHeap, count * 2);
                    Array.Resize(ref offsetsHeap, count * 2);
                }

                typesHeap[count] = st;
                offsetsHeap![count] = dataOff;
            }

            dataOff += (uint)VdbeMem.SerialTypeLen(st);
            count++;
        }

        var mems = MemArrayPool.Rent(count);
        if (typesHeap == null)
        {
            for (int i = 0; i < count; i++)
            {
                mems[i] = MemValuePool.RentBlob();
                VdbeMem.SerialGet(data.AsSpan((int)offsetsSpan[i]), typesSpan[i], ref mems[i]);
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                mems[i] = MemValuePool.RentBlob();
                VdbeMem.SerialGet(data.AsSpan((int)offsetsHeap![i]), typesHeap[i], ref mems[i]);
            }
        }

        return mems;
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

    private static byte[] SerializeMemRow(Mem[] row)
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
        var record = new byte[totalSize];
        var span = record.AsSpan();
        int pos = WriteVarint(span, (ulong)hdrTotal);
        for (int i = 0; i < nField; i++) pos += WriteVarint(span.Slice(pos), types[i]);
        for (int i = 0; i < nField; i++) pos += VdbeMem.SerialPut(span.Slice(pos), row[i], types[i]);
        return record;
    }

    private string MemToString(Mem m)
    {
        if ((m.Flags & MemFlags.Null) != 0) return "\x00N";
        if ((m.Flags & MemFlags.Int) != 0) return "I" + m.I.ToString();
        if ((m.Flags & MemFlags.IntReal) != 0) return "I" + m.I.ToString();
        if ((m.Flags & MemFlags.Real) != 0)
            return "R" + m.R.ToString("G17", System.Globalization.CultureInfo.InvariantCulture);
        if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            return "B" + Convert.ToHexString(m.Z, 0, m.N);
        if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            return "S" + _utf8Cache.GetOrCreate(m.Z, 0, m.N);
        return "\x00N";
    }

    private string MakeRowHash(Mem[] row)
    {
        if (row.Length == 0) return string.Empty;
        if (row.Length == 1) return MemToString(row[0]);
        
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < row.Length; i++)
        {
            if (i > 0) sb.Append('\x01');
            sb.Append(MemToString(row[i]));
        }

        return sb.ToString();
    }

    private static void JsonEachPopulate(
        System.Text.Json.JsonElement root,
        List<byte[]> rows, ref int id, int parentId, string path, bool isTree)
    {
        if (root.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            int idx = 0;
            foreach (var el in root.EnumerateArray())
            {
                int myId = ++id;
                string fk = $"{path}[{idx}]";
                rows.Add(SerializeMemRow(BuildJsonRow(idx, el, myId, parentId, fk, path)));
                if (isTree && (el.ValueKind == System.Text.Json.JsonValueKind.Array ||
                               el.ValueKind == System.Text.Json.JsonValueKind.Object))
                    JsonEachPopulate(el, rows, ref id, myId, fk, isTree);
                idx++;
            }
        }
        else if (root.ValueKind == System.Text.Json.JsonValueKind.Object)
        {
            foreach (var prop in root.EnumerateObject())
            {
                int myId = ++id;
                string fk = $"{path}.{prop.Name}";
                rows.Add(SerializeMemRow(BuildJsonRow(prop.Name, prop.Value, myId, parentId, fk, path)));
                if (isTree && (prop.Value.ValueKind == System.Text.Json.JsonValueKind.Array ||
                               prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object))
                    JsonEachPopulate(prop.Value, rows, ref id, myId, fk, isTree);
            }
        }
    }

    private static Mem[] BuildJsonRow(object key,
        System.Text.Json.JsonElement value, int id, int parentId,
        string fullkey, string path)
    {
        var row = MemArrayPool.Rent(8);

        if (key is int ik)
        {
            row[0] = MemValuePool.RentInt();
            row[0].Flags = MemFlags.Int;
            row[0].I = ik;
        }
        else if (key is string sk)
        {
            row[0] = MakeStrMem(sk);
        }
        else
        {
            row[0] = MemValuePool.RentInt();
            row[0].Flags = MemFlags.Null;
        }

        switch (value.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Null:
                row[1] = MemValuePool.RentInt();
                row[1].Flags = MemFlags.Null;
                row[2] = MakeStrMem("null");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Null;
                break;
            case System.Text.Json.JsonValueKind.True:
                row[1] = MemValuePool.RentInt();
                row[1].Flags = MemFlags.Int;
                row[1].I = 1;
                row[2] = MakeStrMem("true");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Int;
                row[3].I = 1;
                break;
            case System.Text.Json.JsonValueKind.False:
                row[1] = MemValuePool.RentInt();
                row[1].Flags = MemFlags.Int;
                row[1].I = 0;
                row[2] = MakeStrMem("false");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Int;
                row[3].I = 0;
                break;
            case System.Text.Json.JsonValueKind.Number:
                if (value.TryGetInt64(out long lv))
                {
                    row[1] = MemValuePool.RentInt();
                    row[1].Flags = MemFlags.Int;
                    row[1].I = lv;
                    row[2] = MakeStrMem("integer");
                    row[3] = MemValuePool.RentInt();
                    row[3].Flags = MemFlags.Int;
                    row[3].I = lv;
                }
                else
                {
                    var dv = value.GetDouble();
                    row[1] = MemValuePool.RentReal();
                    row[1].Flags = MemFlags.Real;
                    row[1].R = dv;
                    row[2] = MakeStrMem("real");
                    row[3] = MemValuePool.RentReal();
                    row[3].Flags = MemFlags.Real;
                    row[3].R = dv;
                }

                break;
            case System.Text.Json.JsonValueKind.String:
                var sv = value.GetString() ?? "";
                row[1] = MakeStrMem(sv);
                row[2] = MakeStrMem("text");
                row[3] = MakeStrMem(sv);
                break;
            case System.Text.Json.JsonValueKind.Array:
                row[1] = MakeStrMem(value.GetRawText());
                row[2] = MakeStrMem("array");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Null;
                break;
            case System.Text.Json.JsonValueKind.Object:
                row[1] = MakeStrMem(value.GetRawText());
                row[2] = MakeStrMem("object");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Null;
                break;
            default:
                row[1] = MemValuePool.RentInt();
                row[1].Flags = MemFlags.Null;
                row[2] = MakeStrMem("null");
                row[3] = MemValuePool.RentInt();
                row[3].Flags = MemFlags.Null;
                break;
        }

        row[4] = MemValuePool.RentInt();
        row[4].Flags = MemFlags.Int;
        row[4].I = id;

        row[5] = parentId == 0 ? MemValuePool.RentInt() : MemValuePool.RentInt();
        row[5].Flags = parentId == 0 ? MemFlags.Null : MemFlags.Int;
        if (parentId != 0) row[5].I = parentId;

        row[6] = MakeStrMem(fullkey);

        row[7] = MakeStrMem(path);

        return row;
    }

    private static Mem MakeStrMem(string s)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(s);
        return new Mem { Flags = MemFlags.Str, Z = bytes, N = bytes.Length };
    }

    private static System.Text.Json.JsonElement? NavigateJsonPath(
        System.Text.Json.JsonElement root, string path)
    {
        if (string.IsNullOrEmpty(path) || path == "$")
            return root;

        var current = root;
        int i = 0;
        if (i < path.Length && path[i] == '$') i++;

        while (i < path.Length)
        {
            if (path[i] == '.')
            {
                i++;
                int start = i;
                while (i < path.Length && path[i] != '.' && path[i] != '[') i++;
                string key = path[start..i];
                if (current.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
                if (!current.TryGetProperty(key, out current)) return null;
            }
            else if (path[i] == '[')
            {
                i++;
                int start = i;
                while (i < path.Length && path[i] != ']') i++;
                string idxStr = path[start..i];
                if (i < path.Length) i++;
                if (!int.TryParse(idxStr, out int idx)) return null;
                if (current.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
                if (idx < 0 || idx >= current.GetArrayLength()) return null;
                current = current[idx];
            }
            else return null;
        }

        return current;
    }

    private static long HashMem(Mem m, long seed)
    {
        unchecked
        {
            var h = seed ^ (long)0x9e3779b97f4a7c15;
            if ((m.Flags & MemFlags.Int) != 0)
            {
                h ^= m.I * 2654435769L;
            }
            else if ((m.Flags & MemFlags.Real) != 0)
            {
                h ^= BitConverter.DoubleToInt64Bits(m.R) * 2654435769L;
            }
            else if ((m.Flags & MemFlags.Str) != 0 && m.Z != null)
            {
                for (int i = 0; i < m.N; i++) h = h * 31 + m.Z[i];
            }
            else if ((m.Flags & MemFlags.Blob) != 0 && m.Z != null)
            {
                for (int i = 0; i < m.N; i++) h = h * 31 + m.Z[i];
            }

            return h;
        }
    }
}
