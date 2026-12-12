using SatsaviDB.Functions;
using SatsaviDB.Storage;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private StepResult ExecuteMovingSumRowsResult(
        int pc,
        int nextPc,
        in VdbeOp op,
        MovingSumRowsSpec spec,
        Mem[] aMem)
    {
        var current = _v.Cursor(op.P1);
        if (current?.PBtCursor == null)
        {
            _v.Pc = nextPc;
            return StepResult.Done;
        }

        int state = spec.StateReg;
        if (aMem[state].I == 0 || current.PVCur is not MovingSumRowsRuntimeState runtime)
        {
            aMem[state].SetInt64(1);
            runtime = new MovingSumRowsRuntimeState(spec.Preceding + spec.Following + 1);
            current.PVCur = runtime;
        }

        if (spec.LimitReg > 0 && IntVal(aMem[spec.LimitReg]) <= 0)
        {
            _v.Pc = nextPc;
            return StepResult.Done;
        }

        long frameEnd = runtime.OutputIndex + spec.Following;
        while (!runtime.Eof && runtime.NextReadIndex <= frameEnd)
        {
            long rowid = current.PBtCursor.IntegerKey();
            if (TryReadInt64ColumnFast(current, spec.AmountColumn, _v.CacheCtr, out bool isNull, out long value))
            {
                if (isNull)
                    runtime.EnqueueNull(rowid);
                else
                    runtime.EnqueueInteger(rowid, value);
            }
            else
            {
                EnqueueMovingSumValue(current, spec.AmountColumn, rowid, runtime);
            }

            runtime.NextReadIndex++;
            runtime.Eof = !MoveNextTableCursor(current);
        }

        if (runtime.Count == 0 || runtime.OutputIndex >= runtime.NextReadIndex)
        {
            _v.Pc = nextPc;
            return StepResult.Done;
        }

        _frame.EnsureResultRow(2);

        var row = _frame.ResultRow;
        int outputOffset = checked((int)(runtime.OutputIndex - runtime.HeadIndex));
        row[spec.RowidResultIndex].SetInt64(runtime.RowIdAt(outputOffset));
        SetSumResult(ref row[spec.SumResultIndex], in runtime.Sum);

        if (spec.LimitReg > 0)
            aMem[spec.LimitReg].SetInt64(IntVal(aMem[spec.LimitReg]) - 1);

        runtime.OutputIndex++;
        long nextFrameStart = runtime.OutputIndex - spec.Preceding;
        while (runtime.Count > 0 && runtime.HeadIndex < nextFrameStart)
            runtime.Dequeue();

        _v.Pc = pc;
        return StepResult.Row;
    }

    private StepResult ExecuteLagLeadDiffRowsResult(
        int pc,
        int nextPc,
        in VdbeOp op,
        LagLeadDiffRowsSpec spec,
        Mem[] aMem)
    {
        var current = _v.Cursor(op.P1);
        if (current?.PBtCursor == null)
        {
            _v.Pc = nextPc;
            return StepResult.Done;
        }

        int state = spec.StateReg;
        if (aMem[state].I == 0 || current.PVCur is not LagLeadDiffRowsRuntimeState runtime)
        {
            aMem[state].SetInt64(1);
            runtime = new LagLeadDiffRowsRuntimeState();
            current.PVCur = runtime;

            if (!ReadLagLeadCurrentRow(current, spec.AmountColumn, out runtime.CurrentRowid, out runtime.CurrentAmount))
            {
                _v.Pc = nextPc;
                return StepResult.Done;
            }

            runtime.HasCurrent = true;
            if (MoveNextTableCursor(current) &&
                ReadLagLeadCurrentRow(current, spec.AmountColumn, out runtime.NextRowid, out runtime.NextAmount))
            {
                runtime.HasNext = true;
            }
        }

        if (!runtime.HasCurrent ||
            spec.LimitReg > 0 && IntVal(aMem[spec.LimitReg]) <= 0)
        {
            _v.Pc = nextPc;
            return StepResult.Done;
        }

        _frame.EnsureResultRow(spec.ResultColumnCount);

        var row = _frame.ResultRow;
        long lagValue = runtime.HasPrevious ? runtime.PreviousAmount : runtime.CurrentAmount;
        long leadValue = runtime.HasNext ? runtime.NextAmount : runtime.CurrentAmount;
        row[spec.RowidResultIndex].SetInt64(runtime.CurrentRowid);
        row[spec.LagDiffResultIndex].SetInt64(runtime.CurrentAmount - lagValue);
        row[spec.LeadDiffResultIndex].SetInt64(leadValue - runtime.CurrentAmount);

        if (spec.LimitReg > 0)
            aMem[spec.LimitReg].SetInt64(IntVal(aMem[spec.LimitReg]) - 1);

        runtime.PreviousAmount = runtime.CurrentAmount;
        runtime.HasPrevious = true;

        if (runtime.HasNext)
        {
            runtime.CurrentRowid = runtime.NextRowid;
            runtime.CurrentAmount = runtime.NextAmount;
            if (MoveNextTableCursor(current) &&
                ReadLagLeadCurrentRow(current, spec.AmountColumn, out runtime.NextRowid, out runtime.NextAmount))
            {
                runtime.HasNext = true;
            }
            else
            {
                runtime.HasNext = false;
            }
        }
        else
        {
            runtime.HasCurrent = false;
        }

        _v.Pc = pc;
        return StepResult.Row;
    }

    private void EnqueueMovingSumValue(VdbeCursor cur, int column, long rowid, MovingSumRowsRuntimeState runtime)
    {
        ref Mem value = ref runtime.Scratch;
        if (!TryReadColumnFast(cur, column, ref value, _v.CacheCtr))
            ReadTableColumnSlow(cur, column, ref value);

        if ((value.Flags & MemFlags.Null) != 0)
            runtime.EnqueueNull(rowid);
        else if ((value.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0)
            runtime.EnqueueInteger(rowid, value.I);
        else if ((value.Flags & MemFlags.Real) == 0 &&
                 SqlNumericText.NumericType(in value, out long integer, out _) == SqlNumericKind.Integer)
            runtime.EnqueueInteger(rowid, integer);
        else
            runtime.EnqueueReal(rowid, SqlNumericText.ValueDouble(in value));
    }

    private void ReadTableColumnSlow(VdbeCursor cur, int column, ref Mem dest)
    {
        var btCursor = cur.PBtCursor!;
        uint payloadSize = btCursor.PayloadSize();
        if (payloadSize == 0)
        {
            dest.SetNull();
            return;
        }

        int needed = (int)payloadSize;
        if (cur.ARowBuf == null || cur.ARowBuf.Length < needed)
            cur.ARowBuf = new byte[Math.Max(needed, 64)];
        if (btCursor.Payload(0, payloadSize, cur.ARowBuf.AsSpan(0, needed)) != ResultCode.OK)
            throw new SatsaviException("database disk image is malformed", ResultCode.Corrupt);
        ParseRowHeader(cur, cur.ARowBuf);
        cur.CacheStatus = _v.CacheCtr;
        if (cur.AType != null && cur.AOffset != null && column < cur.NField)
            VdbeMem.SerialGet(cur.ARow!.AsSpan((int)cur.AOffset[column]), cur.AType[column], ref dest);
        else
            dest.SetNull();
    }

    private static bool ReadLagLeadCurrentRow(
        VdbeCursor cur,
        int amountColumn,
        out long rowid,
        out long amount)
    {
        rowid = 0;
        amount = 0;
        if (cur.PBtCursor == null || cur.NullRow)
            return false;

        rowid = cur.PBtCursor.IntegerKey();
        if (cur.PBtCursor.TryGetLocalPayload(out var payload))
        {
            return TryReadTwoInt64ColumnsLocalNoCache(
                payload,
                amountColumn,
                amountColumn,
                out bool isNull,
                out amount,
                out _,
                out _) &&
                !isNull;
        }

        return TryReadInt64ColumnFast(cur, amountColumn, null, out bool fallbackNull, out amount) &&
               !fallbackNull;
    }

    private bool MoveNextTableCursor(VdbeCursor cur)
    {
        if (cur.PBtCursor == null || cur.NullRow)
            return false;

        var rc = cur.PBtCursor.Next(0);
        if (rc == ResultCode.OK && !cur.PBtCursor.Eof())
        {
            cur.NullRow = false;
            InvalidateCursorRowCache(cur);
            _v.CacheCtr++;
            return true;
        }

        cur.NullRow = true;
        return false;
    }

    private sealed class MovingSumRowsRuntimeState
    {
        private const byte NullValue = 0;
        private const byte IntegerValue = 1;
        private const byte RealValue = 2;

        private readonly long[] _rowids;
        private readonly long[] _integers;
        private readonly double[] _reals;
        private readonly byte[] _kinds;
        private int _head;

        public MovingSumRowsRuntimeState(int capacity)
        {
            capacity = Math.Max(1, capacity);
            _rowids = new long[capacity];
            _integers = new long[capacity];
            _reals = new double[capacity];
            _kinds = new byte[capacity];
        }

        public long NextReadIndex;
        public long OutputIndex;
        public long HeadIndex;
        public SumAccumulator Sum;
        public Mem Scratch;
        public bool Eof;
        public int Count { get; private set; }

        public void EnqueueNull(long rowid) => Enqueue(rowid, NullValue, 0, 0.0);

        public void EnqueueInteger(long rowid, long value)
        {
            Sum.AddInteger(value);
            Enqueue(rowid, IntegerValue, value, 0.0);
        }

        public void EnqueueReal(long rowid, double value)
        {
            Sum.AddReal(value);
            Enqueue(rowid, RealValue, 0, value);
        }

        private void Enqueue(long rowid, byte kind, long integer, double real)
        {
            int slot = (_head + Count) % _rowids.Length;
            _rowids[slot] = rowid;
            _kinds[slot] = kind;
            _integers[slot] = integer;
            _reals[slot] = real;
            Count++;
        }

        public void Dequeue()
        {
            byte kind = _kinds[_head];
            if (kind == IntegerValue)
                Sum.RemoveInteger(_integers[_head]);
            else if (kind == RealValue)
                Sum.RemoveReal(_reals[_head]);
            _head = (_head + 1) % _rowids.Length;
            Count--;
            HeadIndex++;
        }

        public long RowIdAt(int offset) => _rowids[(_head + offset) % _rowids.Length];
    }

    private sealed class LagLeadDiffRowsRuntimeState
    {
        public bool HasCurrent;
        public bool HasPrevious;
        public bool HasNext;
        public long CurrentRowid;
        public long CurrentAmount;
        public long PreviousAmount;
        public long NextRowid;
        public long NextAmount;
    }
}
