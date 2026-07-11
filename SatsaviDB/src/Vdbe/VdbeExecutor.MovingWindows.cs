using SatsaviDB.Storage;
using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Vdbe;

public sealed partial class VdbeExecutor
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
            bool hasValue = TryReadInt64ColumnFast(current, spec.AmountColumn, _v.CacheCtr, out bool isNull, out long value) && !isNull;
            runtime.Enqueue(rowid, value, !hasValue);

            if (hasValue)
            {
                runtime.Sum += value;
                runtime.NonNullCount++;
            }

            runtime.NextReadIndex++;
            runtime.Eof = !MoveNextTableCursor(current);
        }

        if (runtime.Count == 0)
        {
            _v.Pc = nextPc;
            return StepResult.Done;
        }

        if (_v.PResultRow == null || _v.PResultRow.Length < 2)
            _v.PResultRow = MemArrayPool.Rent(2);

        var row = _v.PResultRow;
        int outputOffset = checked((int)(runtime.OutputIndex - runtime.HeadIndex));
        row[spec.RowidResultIndex].SetInt64(runtime.RowIdAt(outputOffset));
        if (runtime.NonNullCount == 0)
            row[spec.SumResultIndex].SetNull();
        else
            row[spec.SumResultIndex].SetInt64(runtime.Sum);

        if (spec.LimitReg > 0)
            aMem[spec.LimitReg].SetInt64(IntVal(aMem[spec.LimitReg]) - 1);

        runtime.OutputIndex++;
        long nextFrameStart = runtime.OutputIndex - spec.Preceding;
        while (runtime.Count > 0 && runtime.HeadIndex < nextFrameStart)
        {
            if (!runtime.NullAt(0))
            {
                runtime.Sum -= runtime.ValueAt(0);
                runtime.NonNullCount--;
            }

            runtime.Dequeue();
        }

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

        if (_v.PResultRow == null || _v.PResultRow.Length < spec.ResultColumnCount)
            _v.PResultRow = MemArrayPool.Rent(spec.ResultColumnCount);

        var row = _v.PResultRow;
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
        private readonly long[] _rowids;
        private readonly long[] _values;
        private readonly bool[] _nulls;
        private int _head;

        public MovingSumRowsRuntimeState(int capacity)
        {
            capacity = Math.Max(1, capacity);
            _rowids = new long[capacity];
            _values = new long[capacity];
            _nulls = new bool[capacity];
        }

        public long NextReadIndex;
        public long OutputIndex;
        public long HeadIndex;
        public long Sum;
        public long NonNullCount;
        public bool Eof;
        public int Count { get; private set; }

        public void Enqueue(long rowid, long value, bool isNull)
        {
            int slot = (_head + Count) % _rowids.Length;
            _rowids[slot] = rowid;
            _values[slot] = value;
            _nulls[slot] = isNull;
            Count++;
        }

        public void Dequeue()
        {
            _head = (_head + 1) % _rowids.Length;
            Count--;
            HeadIndex++;
        }

        public long RowIdAt(int offset) => _rowids[(_head + offset) % _rowids.Length];
        public long ValueAt(int offset) => _values[(_head + offset) % _values.Length];
        public bool NullAt(int offset) => _nulls[(_head + offset) % _nulls.Length];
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
