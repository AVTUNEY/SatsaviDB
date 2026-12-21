using System.Buffers.Text;
using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Functions;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Common;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Infrastructure.Statistics;

namespace SatsaviDB.Execution;

internal enum StepResult
{
    Row = 100,
    Done = 101,
    Error = 1,
    Busy = 5,
    Misuse = 21,
}

internal sealed partial class VdbeExecutor
{
    private const ushort NotExistsExistsOnly = 0x01;
    private const ushort NotExistsPayloadCache = 0x02;
    private const ushort NotExistsPayloadCacheOnRepeat = 0x04;
    private const int RowidExistsCacheSize = 64;
    private const int RowidPayloadCacheSize = 512;
    private const int RowidColumnCacheSize = 64;
    private const int MaxCachedRowPayloadBytes = 4096;

    private Vdbe _v;
    private readonly ExecutionFrame _frame;

    private AggSlot[] _aggSlots = null!;
    private int _aggCount = 0;
    private Dictionary<int, int>? _aggSlotIndex;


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
                    _v.EVdbeState = VdbeState.Halt;
                    _v.Rc = op.P1;
                    _haltConstraintAction = op.P1 != 0 ? op.P2 : ConstraintAction.Abort;
                    if (op.P3 > 0)
                        _v.ZErrMsg = MemToInvariantString(in aMem[op.P3]);
                    else if (!string.IsNullOrEmpty(op.P4.Z))
                        _v.ZErrMsg = op.P4.Z;
                    if (op.P1 == 0)
                    {
                        if (op.P2 == ConstraintAction.IgnoreRow)
                            (_v.Db as global::SatsaviDB.SatsaviConnection)?.RequestRowIgnore();
                        if (!ForeignKeysHoldAtStatementEnd())
                        {
                            ReportForeignKeyFailure();
                            return StepResult.Error;
                        }
                        bool inExplicit = _v.Db is global::SatsaviDB.SatsaviConnection hc && hc.InExplicitTransaction;
                        if (!_v.NoAutoCommit && !inExplicit && !_statementJoinedWriteTransaction)
                        {
                            if (_v.Db is global::SatsaviDB.SatsaviConnection fkConnection && !fkConnection.DeferredForeignKeysHold())
                            {
                                ReportForeignKeyFailure(atCommit: true);
                                return StepResult.Error;
                            }
                            bool wasWrite = _v.Btree?.TxnState() == (int)TransactionStatePublic.Write;
                            var commitRc = _v.Db is global::SatsaviDB.SatsaviConnection commitConnection
                                ? commitConnection.CommitDatabases()
                                : _v.Btree?.Commit() ?? ResultCode.OK;
                            if (commitRc != ResultCode.OK)
                            {
                                _v.Btree?.Rollback((int)commitRc, 0);
                                (_v.Db as global::SatsaviDB.SatsaviConnection)?.MarkVirtualTablesStale();
                                _v.Rc = (int)commitRc;
                                _v.ZErrMsg = $"commit failed: {commitRc}";
                                return StepResult.Error;
                            }
                            if (wasWrite && _v.Db is global::SatsaviDB.SatsaviConnection committedConnection)
                                committedConnection.AutoCheckpointWalIfNeeded();
                        }
                        return StepResult.Done;
                    }

                    return StepResult.Error;

                case Opcode.Noop:
                case Opcode.Explain:
                    break;

                case Opcode.IfTriggerIgnoredRow:
                    if (_triggerIgnoredRow)
                    {
                        _triggerIgnoredRow = false;
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.VCallStmt:
                    ExecuteTriggerStatement(in op, aMem);
                    break;

                case Opcode.SubQueryEval:
                    ExecuteSubquery(in op, aMem);
                    break;

                case Opcode.EphHas:
                    if (ShouldJumpEphemeralSetContains(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.EphAdd:
                    ExecuteEphemeralSetAdd(in op, aMem);
                    break;

                case Opcode.IntSetTest:
                    if (ShouldJumpIntegerSetTest(in op, aMem))
                        nextPc = op.P2;
                    break;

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
                    aMem[op.P2].SetNull();
                    aMem[op.P2].Flags |= MemFlags.Cleared;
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
                    BitwiseOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], Opcode.BitAnd);
                    break;

                case Opcode.BitOr:
                    BitwiseOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], Opcode.BitOr);
                    break;

                case Opcode.BitNot:
                    BitNotOp(aMem[op.P1], ref aMem[op.P2]);
                    break;

                case Opcode.ShiftLeft:
                    BitwiseOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], Opcode.ShiftLeft);
                    break;

                case Opcode.ShiftRight:
                    BitwiseOp(aMem[op.P1], aMem[op.P2], ref aMem[op.P3], Opcode.ShiftRight);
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
                        else aMem[op.P2].SetInt64(IsTrue(src) ? 0 : 1);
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
                        if (IsTrue(m))
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.IfNot:
                    {
                        ref var m = ref aMem[op.P1];
                        if ((m.Flags & MemFlags.Null) != 0)
                        {
                            if (op.P3 == 0)
                            {
                                pc = op.P2;
                                continue;
                            }
                            break;
                        }
                        if (!IsTrue(m))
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
                            if (cur?.PBtCursor != null && TryRowidKey(in _v.AVar[varNo], out long rid))
                            {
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
                    ExecuteSequence(in op, aMem);
                    break;

                case Opcode.ResultRow:
                    return ExecuteResultRow(in op, nextPc, aMem);

                case Opcode.ResultRow2:
                    return ExecuteResultRow2(in op, nextPc, aMem);

                case Opcode.ResultRow3:
                    return ExecuteResultRow3(in op, nextPc, aMem);

                case Opcode.RowidRangeResult:
                    if (ExecuteRowidRangeResult(in op, nextPc))
                        return StepResult.Row;
                    pc = op.P2;
                    continue;

                case Opcode.IsNullRowidResult:
                    if (ExecuteIsNullRowidResult(in op, nextPc))
                        return StepResult.Row;
                    pc = op.P2;
                    continue;

                case Opcode.IndexRowidKeyResult:
                    if (ExecuteIndexRowidKeyResult(in op, nextPc))
                        return StepResult.Row;
                    pc = op.P2;
                    continue;

                case Opcode.IndexRowidResult:
                    if (ExecuteIndexRowidResult(in op, nextPc))
                        return StepResult.Row;
                    pc = op.P2;
                    continue;

                case Opcode.IndexCoveredResult:
                    if (ExecuteIndexCoveredResult(in op, nextPc))
                        return StepResult.Row;
                    pc = op.P2;
                    continue;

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
                    ExecuteNullRow(in op);
                    break;

                case Opcode.Rowid:
                    ExecuteRowid(in op, aMem);
                    break;

                case Opcode.NewRowid:
                    if (!ExecuteNewRowid(in op, aMem))
                        return StepResult.Error;
                    break;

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
                    var patchOutcome = ExecutePatchRecord(in op, aMem);
                    if (patchOutcome == RecordPatchOutcome.Error)
                        return StepResult.Error;
                    if (patchOutcome == RecordPatchOutcome.UpdatedInPlace)
                    {
                        if (nextPc >= nOp || aOp[nextPc].Opcode != Opcode.Insert)
                            return StepResult.Error;
                        nextPc++;
                    }
                    break;

                case Opcode.Insert:
                case Opcode.InsertInt:
                    if (!ExecuteInsert(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.Delete:
                    if (!ExecuteDelete(in op))
                        return StepResult.Error;
                    break;

                case Opcode.NotExists:
                    switch (ExecuteNotExists(in op, nextPc, nOp, aOp, aMem))
                    {
                        case TableSeekOutcome.Jump:
                            pc = op.P2;
                            continue;
                        case TableSeekOutcome.Row:
                            return StepResult.Row;
                    }
                    break;

                case Opcode.Found:
                    if (ExecuteFound(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.NotFound:
                    if (ExecuteNotFound(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.SeekGE:
                    if (ExecuteSeekGreaterOrEqual(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.SeekGT:
                    if (ExecuteSeekGreaterThan(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.IdxGT:
                    if (ShouldJumpIndexGreaterThan(in op, aMem, nextPc, nOp, aOp))
                    {
                        pc = op.P2;
                        continue;
                    }
                    if (TryReturnMaterializedCoveredJoinResult(
                            in op, pc, nextPc, nOp, aOp, aMem))
                        return StepResult.Row;
                    break;

                case Opcode.IdxGE:
                    if (ShouldJumpIndexGreaterOrEqual(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.IdxLT:
                    if (ShouldJumpIndexLessThan(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.IdxLE:
                    if (ShouldJumpIndexLessOrEqual(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.IndexColumnStringNe:
                    if (ShouldJumpIndexColumnStringNotEqual(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.IndexCountRange:
                    ExecuteIndexCountRange(in op, aMem);
                    break;

                case Opcode.IdxRowid:
                    if (ExecuteIndexRowid(in op, nextPc, nOp, aOp, aMem))
                        return StepResult.Row;
                    break;

                case Opcode.IdxInsert:
                    if (!ExecuteIndexInsert(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.IdxDelete:
                    if (!ExecuteIndexDelete(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.Transaction:
                    if (!ExecuteTransaction(in op))
                        return StepResult.Error;
                    break;

                case Opcode.IdxConflict:
                    if (ShouldJumpIndexConflict(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.SeekLE:
                    if (ExecuteSeekLessOrEqual(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.SeekLT:
                    if (ExecuteSeekLessThan(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.SeekRowid:
                    if (ExecuteSeekRowid(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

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
                    if (!ExecuteSavepoint(in op))
                        return StepResult.Error;
                    break;

                case Opcode.AutoCommit:
                    if (!ExecuteAutoCommit(in op))
                        return StepResult.Error;
                    break;

                case Opcode.CreateBtree:
                    if (!ExecuteCreateBtree(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.ReadCookie:
                    if (!ExecuteReadCookie(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.SetCookie:
                    if (!ExecuteSetCookie(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.Affinity:
                    {
                        string? affinities = op.P4.Z;
                        if (affinities == null)
                            break;
                        if (op.P3 != 0)
                        {
                            for (int i = 0; i < affinities.Length && i < op.P2; i++)
                                VdbeMem.ApplyStorageAffinity(ref aMem[op.P1 + i], (Affinity)affinities[i], TextEncoding.Utf8);
                        }
                        else
                        {
                            for (int i = 0; i < affinities.Length && i < op.P2; i++)
                                VdbeMem.ApplyAffinity(ref aMem[op.P1 + i], (Affinity)affinities[i], TextEncoding.Utf8);
                        }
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
                            CastValue(ref aMem[dstReg], char.ToUpperInvariant(affStr[0]));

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
                        var cur = _v.Cursor(op.P1);
                        if (cur == null || cur.NullRow)
                        {
                            aMem[op.P3].SetNull();
                            break;
                        }
                        if (cur.IndexData != null && !UsesNativePersistentIndex(cur))
                        {
                            ExecuteColumn(in op, nOp, nOp, aOp, aMem);
                            MatchColumnPrefix(in op, ref aMem[op.P3]);
                            break;
                        }

                        if (op.P4.Z != null)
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

                        if (!known)
                            matched = false;
                        if (!matched && IsCachedFieldNull(cur, op.P2))
                        {
                            aMem[op.P3].SetNull();
                            break;
                        }
                        if (op.P5 != 0)
                            matched = !matched;
                        aMem[op.P3].SetInt64(matched ? 1 : 0);
                        break;
                    }

                case Opcode.Function:
                case Opcode.Function0:
                case Opcode.PureFunc:
                case Opcode.PureFunc0:
                    ExecuteScalarFunction(ref op, aMem);
                    break;

                case Opcode.AggStep:
                case Opcode.AggStep1:
                    ExecuteAggregateStep(ref op, aMem);
                    break;

                case Opcode.AggFinal:
                case Opcode.AggValue:
                    ExecuteAggregateFinal(ref op, aMem);
                    break;

                case Opcode.AggSkipsBareColumns:
                    if (!TryGetAgg(op.P1, out var minMaxAggregate) || minMaxAggregate!.SkipBareColumnLoad)
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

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

                case Opcode.WindowRow:
                    ExecuteWindowRow(in op, (WindowRowSpec)op.P4.P!, aMem);
                    break;

                case Opcode.WindowFrame:
                    ExecuteWindowFrame(in op, (WindowFrameSpec)op.P4.P!, aMem);
                    break;

                case Opcode.WindowFrameOffset:
                    ExecuteWindowFrameOffset(in op, aMem);
                    break;

                case Opcode.WindowAggregate:
                    ExecuteWindowAggregate(in op, (WindowAggregateSpec)op.P4.P!, aMem);
                    break;

                case Opcode.WindowValue:
                    ExecuteWindowValue(in op, (WindowValueSpec)op.P4.P!, aMem);
                    break;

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
                        if (index != null && !index.StorageCurrent &&
                            _v.Db is SatsaviConnection groupConn)
                            groupConn.EnsurePersistentIndexCurrent(index);
                        if (index == null || sorter == null || index.Entries.Count == 0)
                            break;

                        int tempBase = op.P3;
                        int groupStart = 0;
                        var entries = index.Entries;
                        for (int i = 1; i <= entries.Count; i++)
                        {
                            bool groupEnded = i == entries.Count ||
                                index.CompareFirstKey(entries[groupStart].Keys, in entries[i].Keys[0]) != 0;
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
                        if (index != null && !index.StorageCurrent &&
                            _v.Db is SatsaviConnection groupConn)
                            groupConn.EnsurePersistentIndexCurrent(index);
                        if (index == null || sorter == null || index.Entries.Count == 0)
                            break;

                        int tempBase = op.P3;
                        int sumColumn = op.P4.I;
                        int groupStart = 0;
                        var entries = index.Entries;
                        for (int i = 1; i <= entries.Count; i++)
                        {
                            bool groupEnded = i == entries.Count ||
                                index.CompareFirstKey(entries[groupStart].Keys, in entries[i].Keys[0]) != 0;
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
                        long count = cur?.PVCur is JsonTableCursorState jsonState
                            ? jsonState.CountRows()
                            : (cur?.IsEphemeral == true && cur.HasEphemeralStore)
                                ? cur.EphRowCount
                                : 0;
                        aMem[op.P2].SetInt64(count);
                        break;
                    }

                case Opcode.EphClear:
                    {
                        var cur = _v.Cursor(op.P1);
                        if (cur?.IsEphemeral == true && cur.HasEphemeralStore)
                        {
                            cur.ClearEphemeralRows();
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
                        if (cur?.IsEphemeral != true || !cur.HasEphemeralStore)
                        {
                            pc = op.P3;
                            continue;
                        }

                        var startIdx = (int)IntVal(aMem[op.P2]);
                        cur.EphScanEnd = (op.P5 > 0) ? (int)IntVal(aMem[op.P5]) : int.MaxValue;
                        int limit = Math.Min(cur.EphScanEnd, cur.EphRowCount);
                        if (startIdx >= limit)
                        {
                            cur.NullRow = true;
                            pc = op.P3;
                            continue;
                        }

                        cur.EphReadIdx = startIdx;
                        cur.NullRow = false;
                        cur.LoadEphemeralRow(startIdx);
                        cur.CacheStatus = 0;

                        _v.CacheCtr++;
                        break;
                    }

                case Opcode.EphTakeNext:
                    if (!TakeNextRecursionRow(in op))
                    {
                        pc = op.P2;
                        continue;
                    }

                    break;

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
                        else if (cur?.IsEphemeral == true && cur.HasEphemeralStore)
                        {
                            var cnt = (long)cur.EphRowCount;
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
                        string filename = MemToInvariantString(aMem[op.P2]);
                        string schemaName = op.P4.Z ?? "aux";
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
                            1 => (tcMem.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0,
                            2 => (tcMem.Flags & (MemFlags.Int | MemFlags.IntReal | MemFlags.Real)) != 0,
                            3 => (tcMem.Flags & MemFlags.Str) != 0,
                            4 => (tcMem.Flags & MemFlags.Blob) != 0,
                            _ => true
                        };
                        if (!typeOk)
                        {
                            throw new SatsaviException(
                                $"cannot store {GetStrictValueTypeName(tcMem)} value in {op.P4.Z}",
                                (int)ResultCode.Constraint, ExtendedResultCode.ConstraintDataType);
                        }

                        break;
                    }

                case Opcode.Analyze:
                    ExecuteAnalyze(in op);
                    break;

                case Opcode.SeekScan:
                    break;

                case Opcode.SeekHit:
                    ExecuteSeekHit(in op);
                    break;

                case Opcode.SeekEnd:
                    ExecuteSeekEnd(in op);
                    break;

                case Opcode.IfNotOpen:
                    if (ShouldJumpIfNotOpen(in op))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.IfNoHope:
                    if (HasSeekHope(in op))
                        break;
                    if (ExecuteNotFound(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;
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
                    if (ShouldJumpIfEmpty(in op))
                        nextPc = op.P2;
                    break;

                case Opcode.SequenceTest:
                    if (ShouldJumpSequenceTest(in op))
                        nextPc = op.P2;
                    break;

                case Opcode.RowCell:
                    ExecuteRowCell(in op);
                    break;

                case Opcode.IncrVacuum:
                    ExecuteIncrementalVacuumMarker(in op);
                    break;

                case Opcode.UpgradeIndexKeyOrder:
                    if (!ExecuteUpgradeIndexKeyOrder(in op, out bool skipIndexKeyOrderUpgrade))
                        return StepResult.Error;
                    if (skipIndexKeyOrderUpgrade)
                        nextPc = op.P2;
                    break;

                case Opcode.Vacuum:
                    if (!ExecuteVacuum(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.RowSetAdd:
                    ExecuteRowSetAdd(in op, aMem);
                    break;

                case Opcode.RowSetRead:
                    if (ShouldJumpRowSetRead(in op, aMem))
                        nextPc = op.P2;
                    break;

                case Opcode.RowSetTest:
                    if (ShouldJumpRowSetTest(in op, aMem))
                        nextPc = op.P2;
                    break;

                case Opcode.RowidListAdd:
                    ExecuteRowidListAdd(in op, aMem);
                    break;

                case Opcode.RowidListRead:
                    if (ShouldJumpRowidListRead(in op, aMem))
                        nextPc = op.P2;
                    break;

                case Opcode.Param:
                    ExecuteTriggerParameter(in op, aMem);
                    break;

                case Opcode.FkCheck:
                    if (!PassesForeignKeyCheck(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.Pagecount:
                    ExecutePageCount(in op, aMem);
                    break;

                case Opcode.MaxPgcnt:
                    ExecuteMaxPageCount(in op, aMem);
                    break;

                case Opcode.ReadDbPageSize:
                    ExecuteReadDatabasePageSize(in op, aMem);
                    break;

                case Opcode.SetSubtype:
                    ExecuteSetSubtype(in op, aMem);
                    break;

                case Opcode.GetSubtype:
                    ExecuteGetSubtype(in op, aMem);
                    break;

                case Opcode.ClrSubtype:
                    ExecuteClearSubtype(in op, aMem);
                    break;

                case Opcode.FilterAdd:
                    ExecuteFilterAdd(in op, aMem);
                    break;

                case Opcode.Filter:
                    if (ShouldJumpFilter(in op, aMem))
                        nextPc = op.P2;
                    break;

                case Opcode.SetDbFlag:
                    ExecuteSetDatabaseFlag(in op);
                    break;

                case Opcode.GetDbFlag:
                    ExecuteGetDatabaseFlag(in op, aMem);
                    break;

                case Opcode.SetDbInt:
                    ExecuteSetDatabaseInteger(in op);
                    break;

                case Opcode.GetDbInt:
                    ExecuteGetDatabaseInteger(in op, aMem);
                    break;

                case Opcode.SetDbStr:
                    ExecuteSetDatabaseString(in op);
                    break;

                case Opcode.GetDbStr:
                    ExecuteGetDatabaseString(in op, aMem);
                    break;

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
                        if ((m.Flags & MemFlags.Null) == 0)
                            VdbeMem.ApplyAffinity(ref m, Affinity.Numeric, TextEncoding.Utf8);
                        if ((m.Flags & MemFlags.Int) != 0) break;

                        if (op.P2 != 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        _v.ZErrMsg = "datatype mismatch";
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
                            result = IsTrue(m);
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
                    break;

                case Opcode.LoadAnalysis:
                    ExecuteLoadAnalysis(in op);
                    break;

                case Opcode.ParseSchema:
                    ExecuteParseSchema(in op);
                    break;

                case Opcode.Permutation:
                    {
                        _frame.Permutation = op.P4.Ai;
                        break;
                    }

                case Opcode.ResetCount:
                    ExecuteResetChangeCount();
                    break;

                case Opcode.Count:
                    if (nextPc < nOp &&
                        aOp[nextPc].Opcode == Opcode.ResultRow &&
                        aOp[nextPc].P1 == op.P2 &&
                        aOp[nextPc].P2 == 1)
                    {
                        var countRow = _frame.EnsureResultRow(1);
                        countRow[0].SetInt64(ReadCount(op.P1));
                        _v.Pc = nextPc + 1;
                        return StepResult.Row;
                    }
                    ExecuteCount(in op, aMem);
                    break;

                case Opcode.RowData:
                    ExecuteRowData(in op, aMem);
                    break;

                case Opcode.Offset:
                    ExecuteOffset(in op, aMem);
                    break;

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
                        else if (cur?.IsEphemeral == true && cur.HasEphemeralStore && cur.EphRowCount == 0)
                        {
                            pc = op.P2;
                            continue;
                        }

                        break;
                    }

                case Opcode.OpenDup:
                    ExecuteOpenDuplicate(in op);
                    break;

                case Opcode.OpenPseudo:
                    ExecuteOpenPseudo(in op);
                    break;

                case Opcode.ReopenIdx:
                    ExecuteReopenIndex(in op);
                    break;

                case Opcode.DeferredSeek:
                    ExecuteDeferredSeek(in op);
                    break;

                case Opcode.FinishSeek:
                    ExecuteFinishSeek(in op);
                    break;

                case Opcode.NoConflict:
                    switch (ExecuteNoConflict(in op, aMem))
                    {
                        case IndexConstraintOutcome.Jump:
                            pc = op.P2;
                            continue;
                        case IndexConstraintOutcome.Error:
                            return StepResult.Error;
                    }
                    break;

                case Opcode.IFindKey:
                    if (ShouldJumpIndexFindKey(in op, aMem))
                    {
                        pc = op.P2;
                        continue;
                    }
                    break;

                case Opcode.Clear:
                    if (!ExecuteClear(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.Destroy:
                    if (!ExecuteDestroy(in op, aMem))
                        return StepResult.Error;
                    break;

                case Opcode.Checkpoint:
                    ExecuteCheckpoint(in op, aMem);
                    break;

                case Opcode.JournalMode:
                    ExecuteJournalMode(in op, aMem);
                    break;

                case Opcode.IntegrityCk:
                    ExecuteIntegrityCheck(in op, aMem);
                    break;

                case Opcode.DropTable:
                    ExecuteDropTable(in op);
                    break;

                case Opcode.DropIndex:
                    ExecuteDropIndex(in op);
                    break;

                case Opcode.DropTrigger:
                    ExecuteDropTrigger(in op);
                    break;

                case Opcode.SqlExec:
                    ExecuteSql(in op);
                    break;

                case Opcode.Program:
                    ExecuteProgram(in op);
                    break;

                case Opcode.AggInverse:
                    {
                        var nArgs = op.P1;
                        var baseArg = op.P2;
                        var accReg = op.P3;

                        var func = op.P4.FuncCache;
                        if (func == null)
                        {
                            func = FunctionRegistry.LookupAggregate(op.P4.Z);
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

                        agg!.ArgCount = nArgs;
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
                    ExecuteVirtualTableMarker(in op);
                    break;

                case Opcode.RTreeFilter:
                    ExecuteRTreeFilter(in op, aMem);
                    break;

                case Opcode.FtsScan:
                    ExecuteFtsScan(in op, aMem);
                    break;

                case Opcode.BuildHashTable:
                    ExecuteBuildHashTable(in op, aMem);
                    break;

                case Opcode.ProbeHashTable:
                    ExecuteProbeHashTable(in op, aMem);
                    break;

                case Opcode.NextHashMatch:
                    ExecuteNextHashMatch(in op, aMem);
                    break;

                case Opcode.AddRowToHashTable:
                    ExecuteAddRowToHashTable(in op, aMem);
                    break;

                default:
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

    private SatsaviStatement GetOrPrepareStatement(global::SatsaviDB.SatsaviConnection conn, string key, string sql)
    {
        if (_frame.PreparedStatements.TryGetValue(key, out var stmt))
        {
            stmt.ResetForNextEvaluation();
            BindOuterParameters(stmt);
            return stmt;
        }
        stmt = conn.GetOrPrepareSubquery(sql);
        stmt.RetainBuildStructures();
        _frame.PreparedStatements[key] = stmt;
        BindOuterParameters(stmt);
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
