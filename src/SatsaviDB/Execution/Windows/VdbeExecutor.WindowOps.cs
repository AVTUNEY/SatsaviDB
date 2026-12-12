using SatsaviDB.Compiler;
using SatsaviDB.Functions;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private static Span<Mem> SortedRow(SorterState sorter, int index)
        => sorter.Row(sorter.SortedIdx.Length >= sorter.RowCount ? sorter.SortedIdx[index] : index);

    private SorterState WindowSorter(int cursor)
        => _v.Cursor(cursor)?.PSorter ?? throw new InvalidOperationException("Window operator requires an open sorter.");

    private static void CopySortedValue(SorterState sorter, in Mem source, ref Mem destination)
    {
        if (sorter.ReusesRowBuffer)
            BuiltinFunctions.Copy(source, ref destination);
        else
            Copy(in source, ref destination);
    }

    private static int WindowRegister(Mem[] registers, int register) => (int)registers[register].I;

    private void ExecuteWindowRow(in VdbeOp op, WindowRowSpec spec, Mem[] registers)
    {
        SorterState sorter = WindowSorter(op.P1);
        int rowBase = op.P3;
        int row = sorter.ReadIdx;
        registers[rowBase + WindowRowRegisters.Row].SetInt64(row);

        bool newPartition = row == 0 || row > WindowRegister(registers, rowBase + WindowRowRegisters.PartitionLast);
        if (newPartition)
        {
            registers[rowBase + WindowRowRegisters.PartitionStart].SetInt64(row);
            registers[rowBase + WindowRowRegisters.PartitionLast].SetInt64(
                LastRowWithSameKeys(sorter, row, sorter.RowCount - 1, 0, spec.PartitionKeyCount));
        }
        else if (row <= WindowRegister(registers, rowBase + WindowRowRegisters.PeerLast))
        {
            return;
        }

        if (!spec.TracksPeers)
            return;

        int partitionLast = WindowRegister(registers, rowBase + WindowRowRegisters.PartitionLast);
        registers[rowBase + WindowRowRegisters.PeerStart].SetInt64(row);
        registers[rowBase + WindowRowRegisters.PeerLast].SetInt64(
            LastRowWithSameKeys(sorter, row, partitionLast, spec.PartitionKeyCount, spec.KeyCount));
        registers[rowBase + WindowRowRegisters.PeerOrdinal].SetInt64(
            newPartition ? 0 : registers[rowBase + WindowRowRegisters.PeerOrdinal].I + 1);
    }

    private static int LastRowWithSameKeys(SorterState sorter, int first, int limit, int keyStart, int keyEnd)
    {
        if (keyStart >= keyEnd)
            return limit;

        Mem[]? ownedKeys = null;
        ReadOnlySpan<Mem> keys = SortedRow(sorter, first)[keyStart..keyEnd];
        if (sorter.ReusesRowBuffer)
        {
            ownedKeys = new Mem[keys.Length];
            for (int i = 0; i < keys.Length; i++)
                BuiltinFunctions.Copy(keys[i], ref ownedKeys[i]);
            keys = ownedKeys;
        }

        int last = first;
        while (last < limit && SameKeys(sorter, keys, SortedRow(sorter, last + 1)[keyStart..keyEnd], keyStart))
            last++;
        if (ownedKeys != null)
        {
            for (int i = 0; i < ownedKeys.Length; i++)
                ownedKeys[i].Release();
        }

        return last;
    }

    private static bool SameKeys(SorterState sorter, ReadOnlySpan<Mem> left, ReadOnlySpan<Mem> right, int keyStart)
    {
        for (int i = 0; i < left.Length; i++)
        {
            ref readonly Mem leftKey = ref left[i];
            ref readonly Mem rightKey = ref right[i];
            if ((leftKey.Flags & rightKey.Flags & MemFlags.Int) != 0)
            {
                if (leftKey.I != rightKey.I)
                    return false;
            }
            else if (VdbeMem.Compare(in leftKey, in rightKey, sorter.CollationOf(keyStart + i)) != 0)
            {
                return false;
            }
        }

        return true;
    }

    private static void ExecuteWindowFrameOffset(in VdbeOp op, Mem[] registers)
    {
        ref Mem offset = ref registers[op.P1];
        bool isRange = op.P3 != 0;
        bool valid;
        if (isRange)
        {
            valid = (offset.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0
                ? offset.I >= 0
                : (offset.Flags & MemFlags.Real) != 0 && offset.R >= 0;
        }
        else
        {
            valid = TryRowidKey(in offset, out long rows) && rows >= 0;
            if (valid)
                offset.SetInt64(rows);
        }

        if (!valid)
            throw new SatsaviException(
                $"frame {(op.P2 != 0 ? "ending" : "starting")} offset must be a non-negative {(isRange ? "number" : "integer")}",
                ResultCode.Error);
    }

    private void ExecuteWindowFrame(in VdbeOp op, WindowFrameSpec spec, Mem[] registers)
    {
        SorterState sorter = WindowSorter(op.P1);
        int frame = op.P3;
        int partitionStart = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionStart);
        if (registers[frame + WindowFrameRegisters.TrackedPartition].I != partitionStart)
        {
            registers[frame + WindowFrameRegisters.TrackedPartition].SetInt64(partitionStart);
            registers[frame + WindowFrameRegisters.StartOrdinal].SetInt64(0);
            registers[frame + WindowFrameRegisters.StartRow].SetInt64(partitionStart);
            registers[frame + WindowFrameRegisters.LastOrdinal].SetInt64(-1);
            registers[frame + WindowFrameRegisters.LastRow].SetInt64(partitionStart - 1);
        }

        (int start, int last) = spec.Type switch
        {
            WindowFrameType.Rows => RowsFrame(spec, registers),
            WindowFrameType.Groups => GroupsFrame(sorter, spec, frame, registers),
            _ => RangeFrame(sorter, spec, registers),
        };
        registers[frame + WindowFrameRegisters.Start].SetInt64(start);
        registers[frame + WindowFrameRegisters.Last].SetInt64(last);
        SetWindowExclusion(spec, frame, registers);
    }

    private static void SetWindowExclusion(WindowFrameSpec spec, int frame, Mem[] registers)
    {
        long row = registers[spec.RowBase + WindowRowRegisters.Row].I;
        (long start, long last, long kept) = spec.Exclusion switch
        {
            WindowFrameExclusion.CurrentRow => (row, row, -1L),
            WindowFrameExclusion.Group => (
                registers[spec.RowBase + WindowRowRegisters.PeerStart].I,
                registers[spec.RowBase + WindowRowRegisters.PeerLast].I,
                -1L),
            WindowFrameExclusion.Ties => (
                registers[spec.RowBase + WindowRowRegisters.PeerStart].I,
                registers[spec.RowBase + WindowRowRegisters.PeerLast].I,
                row),
            _ => (0L, -1L, -1L),
        };
        registers[frame + WindowFrameRegisters.ExcludedStart].SetInt64(start);
        registers[frame + WindowFrameRegisters.ExcludedLast].SetInt64(last);
        registers[frame + WindowFrameRegisters.KeptRow].SetInt64(kept);
    }

    private static (int Start, int Last) RowsFrame(WindowFrameSpec spec, Mem[] registers)
    {
        int row = WindowRegister(registers, spec.RowBase + WindowRowRegisters.Row);
        int partitionStart = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionStart);
        int partitionLast = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionLast);
        int start = spec.Start switch
        {
            WindowFrameBound.Preceding => RowBefore(row, registers[spec.StartOffsetReg].I, partitionStart),
            WindowFrameBound.CurrentRow => row,
            WindowFrameBound.Following => RowAfter(row, registers[spec.StartOffsetReg].I, partitionLast + 1),
            _ => partitionStart,
        };
        int last = spec.End switch
        {
            WindowFrameBound.Preceding => RowBefore(row, registers[spec.EndOffsetReg].I, partitionStart - 1),
            WindowFrameBound.CurrentRow => row,
            WindowFrameBound.Following => RowAfter(row, registers[spec.EndOffsetReg].I, partitionLast),
            _ => partitionLast,
        };
        return (start, last);
    }

    private static int RowBefore(int row, long offset, int lowest)
        => offset >= row - lowest ? lowest : row - (int)offset;

    private static int RowAfter(int row, long offset, int highest)
        => offset >= highest - row ? highest : row + (int)offset;

    private static (int Start, int Last) GroupsFrame(
        SorterState sorter, WindowFrameSpec spec, int frame, Mem[] registers)
    {
        long ordinal = registers[spec.RowBase + WindowRowRegisters.PeerOrdinal].I;
        int partitionStart = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionStart);
        int partitionLast = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionLast);
        int start = spec.Start switch
        {
            WindowFrameBound.Preceding => FirstRowOfGroup(
                sorter, spec, frame, ordinal - Math.Min(ordinal, registers[spec.StartOffsetReg].I), partitionLast, registers),
            WindowFrameBound.CurrentRow => WindowRegister(registers, spec.RowBase + WindowRowRegisters.PeerStart),
            WindowFrameBound.Following => FirstRowOfGroup(
                sorter, spec, frame, GroupAfter(ordinal, registers[spec.StartOffsetReg].I), partitionLast, registers),
            _ => partitionStart,
        };
        int last = spec.End switch
        {
            WindowFrameBound.Preceding => registers[spec.EndOffsetReg].I > ordinal
                ? partitionStart - 1
                : LastRowOfGroup(sorter, spec, frame, ordinal - registers[spec.EndOffsetReg].I, partitionLast, registers),
            WindowFrameBound.CurrentRow => WindowRegister(registers, spec.RowBase + WindowRowRegisters.PeerLast),
            WindowFrameBound.Following => LastRowOfGroup(
                sorter, spec, frame, GroupAfter(ordinal, registers[spec.EndOffsetReg].I), partitionLast, registers),
            _ => partitionLast,
        };
        return (start, last);
    }

    private static long GroupAfter(long ordinal, long offset)
        => offset > long.MaxValue - ordinal ? long.MaxValue : ordinal + offset;

    private static int FirstRowOfGroup(
        SorterState sorter, WindowFrameSpec spec, int frame, long target, int partitionLast, Mem[] registers)
    {
        long ordinal = registers[frame + WindowFrameRegisters.StartOrdinal].I;
        int row = WindowRegister(registers, frame + WindowFrameRegisters.StartRow);
        while (ordinal < target && row <= partitionLast)
        {
            row = LastRowWithSameKeys(sorter, row, partitionLast, spec.PartitionKeyCount, spec.KeyCount) + 1;
            ordinal++;
        }

        registers[frame + WindowFrameRegisters.StartOrdinal].SetInt64(ordinal);
        registers[frame + WindowFrameRegisters.StartRow].SetInt64(row);
        return row;
    }

    private static int LastRowOfGroup(
        SorterState sorter, WindowFrameSpec spec, int frame, long target, int partitionLast, Mem[] registers)
    {
        long ordinal = registers[frame + WindowFrameRegisters.LastOrdinal].I;
        int row = WindowRegister(registers, frame + WindowFrameRegisters.LastRow);
        while (ordinal < target && row < partitionLast)
        {
            row = LastRowWithSameKeys(sorter, row + 1, partitionLast, spec.PartitionKeyCount, spec.KeyCount);
            ordinal++;
        }

        registers[frame + WindowFrameRegisters.LastOrdinal].SetInt64(ordinal);
        registers[frame + WindowFrameRegisters.LastRow].SetInt64(row);
        return row;
    }

    private static (int Start, int Last) RangeFrame(SorterState sorter, WindowFrameSpec spec, Mem[] registers)
    {
        int partitionStart = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionStart);
        int partitionLast = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionLast);
        int start = spec.Start switch
        {
            WindowFrameBound.Preceding or WindowFrameBound.Following => RangeBoundary(
                sorter, spec, spec.StartOffsetReg, spec.Start == WindowFrameBound.Following, afterEqualKeys: false, registers),
            WindowFrameBound.CurrentRow => WindowRegister(registers, spec.RowBase + WindowRowRegisters.PeerStart),
            _ => partitionStart,
        };
        int last = spec.End switch
        {
            WindowFrameBound.Preceding or WindowFrameBound.Following => RangeBoundary(
                sorter, spec, spec.EndOffsetReg, spec.End == WindowFrameBound.Following, afterEqualKeys: true, registers) - 1,
            WindowFrameBound.CurrentRow => WindowRegister(registers, spec.RowBase + WindowRowRegisters.PeerLast),
            _ => partitionLast,
        };
        return (start, last);
    }

    private static int RangeBoundary(
        SorterState sorter, WindowFrameSpec spec, int offsetReg, bool following, bool afterEqualKeys, Mem[] registers)
    {
        int keyColumn = spec.KeyCount - 1;
        var threshold = new Mem();
        Mem key = SortedRow(sorter, WindowRegister(registers, spec.RowBase + WindowRowRegisters.Row))[keyColumn];
        if ((key.Flags & (MemFlags.Int | MemFlags.IntReal | MemFlags.Real)) != 0)
            ArithOp(in key, in registers[offsetReg], ref threshold, following != spec.RangeDescending ? '+' : '-');
        else
            CopySortedValue(sorter, in key, ref threshold);

        int low = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionStart);
        int high = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionLast) + 1;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            int order = CompareRangeKeys(sorter, spec, in SortedRow(sorter, middle)[keyColumn], in threshold, keyColumn);
            if (order < 0 || (order == 0 && afterEqualKeys))
                low = middle + 1;
            else
                high = middle;
        }

        threshold.Release();
        return low;
    }

    private static int CompareRangeKeys(
        SorterState sorter, WindowFrameSpec spec, in Mem key, in Mem threshold, int keyColumn)
    {
        bool keyIsNull = (key.Flags & MemFlags.Null) != 0;
        bool thresholdIsNull = (threshold.Flags & MemFlags.Null) != 0;
        if (keyIsNull || thresholdIsNull)
        {
            if (keyIsNull == thresholdIsNull)
                return 0;
            return keyIsNull == spec.RangeNullsFirst ? -1 : 1;
        }

        int order = VdbeMem.Compare(in key, in threshold, sorter.CollationOf(keyColumn));
        return spec.RangeDescending ? -order : order;
    }

    private void ExecuteWindowAggregate(in VdbeOp op, WindowAggregateSpec spec, Mem[] registers)
    {
        SorterState sorter = WindowSorter(op.P1);
        int accumulator = op.P3;
        int partition = WindowRegister(registers, spec.RowBase + WindowRowRegisters.PartitionStart);
        int start = WindowRegister(registers, spec.FrameBase + WindowFrameRegisters.Start);
        int last = WindowRegister(registers, spec.FrameBase + WindowFrameRegisters.Last);
        int state = spec.StateBase;
        bool samePartition = registers[state + WindowAggregateRegisters.TrackedPartition].I == partition;
        if (samePartition && !spec.HasExclusion &&
            registers[state + WindowAggregateRegisters.FrameStart].I == start &&
            registers[state + WindowAggregateRegisters.FrameLast].I == last)
            return;

        if (!samePartition)
        {
            RemoveAgg(accumulator);
            registers[state + WindowAggregateRegisters.TrackedPartition].SetInt64(partition);
            registers[state + WindowAggregateRegisters.SteppedThrough].SetInt64(partition - 1);
            registers[state + WindowAggregateRegisters.RemovedThrough].SetInt64(partition - 1);
        }

        if (spec.HasExclusion || (spec.Function.Inverse == null && !spec.StartsAtPartition))
            RecomputeWindowAggregate(sorter, spec, accumulator, start, last, registers);
        else
            SlideWindowAggregate(sorter, spec, accumulator, start, last, registers);

        registers[state + WindowAggregateRegisters.FrameStart].SetInt64(start);
        registers[state + WindowAggregateRegisters.FrameLast].SetInt64(last);
        SetWindowAggregateResult(spec.Function, accumulator, op.P2, registers);
    }

    private void RecomputeWindowAggregate(
        SorterState sorter, WindowAggregateSpec spec, int accumulator, int start, int last, Mem[] registers)
    {
        RemoveAgg(accumulator);
        if (spec.PrefersLastOfEqualValues)
        {
            for (int row = last; row >= start; row--)
                StepWindowAggregate(sorter, spec, accumulator, row, inverse: false, registers);
            return;
        }

        for (int row = start; row <= last; row++)
        {
            if (!IsExcludedRow(registers, spec.FrameBase, row))
                StepWindowAggregate(sorter, spec, accumulator, row, inverse: false, registers);
        }
    }

    private void SlideWindowAggregate(
        SorterState sorter, WindowAggregateSpec spec, int accumulator, int start, int last, Mem[] registers)
    {
        int stepped = WindowRegister(registers, spec.StateBase + WindowAggregateRegisters.SteppedThrough);
        int removed = WindowRegister(registers, spec.StateBase + WindowAggregateRegisters.RemovedThrough);
        if (spec.StartsAfterCurrentRow)
        {
            while (stepped < last)
                StepWindowAggregate(sorter, spec, accumulator, ++stepped, inverse: false, registers);
        }

        while (removed < start - 1 && removed < stepped)
            StepWindowAggregate(sorter, spec, accumulator, ++removed, inverse: true, registers);

        if (stepped < start - 1)
        {
            stepped = start - 1;
            removed = start - 1;
        }

        while (stepped < last)
            StepWindowAggregate(sorter, spec, accumulator, ++stepped, inverse: false, registers);

        registers[spec.StateBase + WindowAggregateRegisters.SteppedThrough].SetInt64(stepped);
        registers[spec.StateBase + WindowAggregateRegisters.RemovedThrough].SetInt64(removed);
    }

    private static bool IsExcludedRow(Mem[] registers, int frameBase, int row)
        => row >= registers[frameBase + WindowFrameRegisters.ExcludedStart].I &&
           row <= registers[frameBase + WindowFrameRegisters.ExcludedLast].I &&
           row != registers[frameBase + WindowFrameRegisters.KeptRow].I;

    private void StepWindowAggregate(
        SorterState sorter, WindowAggregateSpec spec, int accumulator, int row, bool inverse, Mem[] registers)
    {
        Span<Mem> values = SortedRow(sorter, row)[sorter.NOrderBy..];
        if (spec.FilterColumn >= 0 && !IsTrueValue(in values[spec.FilterColumn]))
            return;

        if (!TryGetAgg(accumulator, out SatsaviAggContext? context))
        {
            context = AggregateContextPool.Rent();
            SetAgg(accumulator, context);
        }

        int argumentCount = spec.Arguments.Length;
        Mem[] arguments = RentArgsBuf(argumentCount);
        for (int i = 0; i < argumentCount; i++)
            arguments[i] = WindowArgument(values, spec.Arguments[i], registers);

        context!.ArgCount = argumentCount;
        if (inverse)
            spec.Function.Inverse!(context, arguments);
        else if (!TryStepAggFast(spec.Function.AggFastKind, argumentCount, arguments, 0, context))
            spec.Function.Step!(context, arguments);
    }

    private static bool IsTrueValue(in Mem value)
        => (value.Flags & MemFlags.Null) == 0 && SqlNumericText.ValueDouble(in value) != 0;

    private static Mem WindowArgument(ReadOnlySpan<Mem> values, int argument, Mem[] registers)
        => argument >= 0 ? values[argument] : registers[~argument];

    private void SetWindowAggregateResult(FuncDef function, int accumulator, int resultReg, Mem[] registers)
    {
        bool rented = !TryGetAgg(accumulator, out SatsaviAggContext? context);
        context ??= AggregateContextPool.Rent();
        if (!TryFinalAggFast(function.AggFastKind, context, ref registers[resultReg]))
        {
            _frame.FunctionContext.Reset(registers, resultReg, 0);
            function.Final!(context, _frame.FunctionContext);
        }

        if (rented)
            AggregateContextPool.Return(context);
    }

    private void ExecuteWindowValue(in VdbeOp op, WindowValueSpec spec, Mem[] registers)
    {
        SorterState sorter = WindowSorter(op.P1);
        ref Mem result = ref registers[op.P2];
        long row = registers[spec.RowBase + WindowRowRegisters.Row].I;
        long partitionStart = registers[spec.RowBase + WindowRowRegisters.PartitionStart].I;
        long partitionRows = registers[spec.RowBase + WindowRowRegisters.PartitionLast].I - partitionStart + 1;
        long rank = registers[spec.RowBase + WindowRowRegisters.PeerStart].I - partitionStart + 1;
        switch (spec.Kind)
        {
            case WindowValueKind.RowNumber:
                result.SetInt64(row - partitionStart + 1);
                break;
            case WindowValueKind.Rank:
                result.SetInt64(rank);
                break;
            case WindowValueKind.DenseRank:
                result.SetInt64(registers[spec.RowBase + WindowRowRegisters.PeerOrdinal].I + 1);
                break;
            case WindowValueKind.PercentRank:
                result.SetDouble(partitionRows > 1 ? (rank - 1) / (double)(partitionRows - 1) : 0.0);
                break;
            case WindowValueKind.CumeDist:
                long peerLast = registers[spec.RowBase + WindowRowRegisters.PeerLast].I;
                result.SetDouble((peerLast - partitionStart + 1) / (double)partitionRows);
                break;
            case WindowValueKind.Ntile:
                result.SetInt64(Ntile(sorter, spec, (int)partitionStart, row - partitionStart, partitionRows, registers));
                break;
            case WindowValueKind.Lag:
            case WindowValueKind.Lead:
                SetOffsetRowValue(sorter, spec, (int)row, registers, ref result);
                break;
            default:
                SetFrameRowValue(sorter, spec, (int)row, registers, ref result);
                break;
        }
    }

    private static long Ntile(
        SorterState sorter, WindowValueSpec spec, int partitionStart, long row, long rows, Mem[] registers)
    {
        Mem argument = WindowArgument(SortedRow(sorter, partitionStart)[sorter.NOrderBy..], spec.Arguments[0], registers);
        long buckets = IntVal(argument);
        if (buckets <= 0)
            throw new SatsaviException("argument of ntile must be a positive integer", ResultCode.Error);

        long size = rows / buckets;
        if (size == 0)
            return row + 1;
        long largeBuckets = rows - buckets * size;
        long rowsInLargeBuckets = largeBuckets * (size + 1);
        return row < rowsInLargeBuckets
            ? 1 + row / (size + 1)
            : 1 + largeBuckets + (row - rowsInLargeBuckets) / size;
    }

    private static void SetOffsetRowValue(
        SorterState sorter, WindowValueSpec spec, int row, Mem[] registers, ref Mem result)
    {
        Span<Mem> current = SortedRow(sorter, row)[sorter.NOrderBy..];
        var position = new Mem();
        position.SetInt64(row);
        var offset = new Mem();
        offset.SetInt64(1);
        if (spec.Arguments.Length > 1)
            offset = WindowArgument(current, spec.Arguments[1], registers);

        var target = new Mem();
        ArithOp(in position, in offset, ref target, spec.Kind == WindowValueKind.Lead ? '+' : '-');
        if (TryRowidKey(in target, out long targetRow) &&
            targetRow >= registers[spec.RowBase + WindowRowRegisters.PartitionStart].I &&
            targetRow <= registers[spec.RowBase + WindowRowRegisters.PartitionLast].I)
            CopySortedValue(sorter, WindowArgument(SortedRow(sorter, (int)targetRow)[sorter.NOrderBy..], spec.Arguments[0], registers), ref result);
        else if (spec.Arguments.Length > 2)
            CopySortedValue(sorter, WindowArgument(current, spec.Arguments[2], registers), ref result);
        else
            result.SetNull();
    }

    private static void SetFrameRowValue(
        SorterState sorter, WindowValueSpec spec, int row, Mem[] registers, ref Mem result)
    {
        long position = 1;
        if (spec.Kind == WindowValueKind.NthValue)
        {
            Mem argument = WindowArgument(SortedRow(sorter, row)[sorter.NOrderBy..], spec.Arguments[1], registers);
            if (!TryRowidKey(in argument, out position) || position <= 0)
                throw new SatsaviException("second argument to nth_value must be a positive integer", ResultCode.Error);
        }

        int target = spec.Kind == WindowValueKind.LastValue
            ? LastFrameRow(registers, spec.FrameBase)
            : FrameRowAt(registers, spec.FrameBase, position);
        if (target < 0)
            result.SetNull();
        else
            CopySortedValue(sorter, WindowArgument(SortedRow(sorter, target)[sorter.NOrderBy..], spec.Arguments[0], registers), ref result);
    }

    private static int FrameRowAt(Mem[] registers, int frameBase, long position)
    {
        int start = WindowRegister(registers, frameBase + WindowFrameRegisters.Start);
        int last = WindowRegister(registers, frameBase + WindowFrameRegisters.Last);
        if (registers[frameBase + WindowFrameRegisters.ExcludedLast].I < 0)
            return position <= (long)last - start + 1 ? (int)(start + position - 1) : -1;

        for (int row = start; row <= last; row++)
        {
            if (!IsExcludedRow(registers, frameBase, row) && --position == 0)
                return row;
        }

        return -1;
    }

    private static int LastFrameRow(Mem[] registers, int frameBase)
    {
        int start = WindowRegister(registers, frameBase + WindowFrameRegisters.Start);
        int row = WindowRegister(registers, frameBase + WindowFrameRegisters.Last);
        while (row >= start && IsExcludedRow(registers, frameBase, row))
            row--;
        return row >= start ? row : -1;
    }
}
