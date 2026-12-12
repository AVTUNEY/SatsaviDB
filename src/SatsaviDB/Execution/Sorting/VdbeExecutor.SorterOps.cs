using SatsaviDB.Infrastructure.Caching;
using SatsaviDB.Infrastructure.Common;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Execution;

internal sealed partial class VdbeExecutor
{
    private void ExecuteSorterOpen(in VdbeOp op)
    {
        int cursorIndex = op.P1;
        int orderByCount = op.P2;
        EnsureCursor(cursorIndex);
        var cursor = _frame.Cursors[cursorIndex];
        cursor.ECurType = CursorType.Sorter;
        cursor.NullRow = true;

        bool[] descending;
        if (op.P4.Ai != null)
        {
            descending = SortComparisonBufferPool.RentBoolArray(op.P4.Ai.Length);
            for (int i = 0; i < op.P4.Ai.Length; i++)
                descending[i] = op.P4.Ai[i] != 0;
        }
        else
        {
            descending = SortComparisonBufferPool.RentBoolArray(Math.Max(orderByCount, 0));
        }

        cursor.PSorter?.ReleaseBuffers();
        bool requiresRandomAccess = false;
        for (int i = 0; i < _v.NOp; i++)
        {
            VdbeOp candidate = _v.AOp[i];
            if (candidate.Opcode is Opcode.SorterRow or Opcode.WindowRow && candidate.P1 == cursorIndex)
            {
                requiresRandomAccess = true;
                break;
            }
        }

        var sorter = new SorterState
        {
            NOrderBy = orderByCount,
            Collations = op.P4.P as string?[],
            MaterializeMergedOutput = requiresRandomAccess,
        };
        sorter.AttachMemoryBudget(ExecutionMemory);
        sorter.SetPooledDesc(descending);

        if (_v.SortMetadata != null && _v.SortMetadata.TryGetValue(cursorIndex, out var metadata))
        {
            sorter.UseExternalSort = metadata.UseExternalSort;
            sorter.ExternalSortLimit = metadata.Limit;
        }
        cursor.PSorter = sorter;
    }

    private void ExecuteSorterInsert(in VdbeOp op, Mem[] registers)
    {
        var sorter = _v.Cursor(op.P1)?.PSorter;
        if (sorter == null) return;

        if (sorter.UseExternalSort && sorter.ExternalSortLimit.HasValue)
        {
            sorter.TopKHeapInstance ??= new TopKHeap(
                sorter.ExternalSortLimit.Value,
                sorter,
                sorter.NOrderBy,
                sorter.Desc,
                sorter.Collations);
            if (op.P5 != 0)
                sorter.TopKHeapInstance.AddOrReplacePrecheckedRow(registers, op.P2, op.P3);
            else
                sorter.TopKHeapInstance.TryAddOrReplaceRow(registers, op.P2, op.P3);
            return;
        }
        sorter.AddRow(registers, op.P2, op.P3);
    }

    private bool ShouldJumpSorterCheck(in VdbeOp op, Mem[] registers)
    {
        var sorter = _v.Cursor(op.P1)?.PSorter;
        if (sorter == null || !sorter.UseExternalSort || !sorter.ExternalSortLimit.HasValue)
            return false;

        sorter.TopKHeapInstance ??= new TopKHeap(
            sorter.ExternalSortLimit.Value,
            sorter,
            sorter.NOrderBy,
            sorter.Desc,
            sorter.Collations);
        return !sorter.TopKHeapInstance.ShouldKeepCandidate(registers, op.P3);
    }

    private bool ShouldJumpSorterColumnProduct(in VdbeOp op, Mem[] registers)
    {
        var sorter = _v.Cursor(op.P1)?.PSorter;
        var spec = op.P4.Ai;
        if (sorter == null || spec is not { Length: >= 3 }) return false;

        var tableCursor = _v.Cursor(op.P3);
        int targetRegister = spec[2];
        if (tableCursor == null || tableCursor.NullRow)
        {
            registers[targetRegister].SetNull();
        }
        else
        {
            var left = new Mem();
            var right = new Mem();
            try
            {
                if (TryReadColumnFast(tableCursor, spec[0], ref left, _v.CacheCtr) &&
                    TryReadColumnFast(tableCursor, spec[1], ref right, _v.CacheCtr))
                    ArithOp(left, right, ref registers[targetRegister], '*');
                else
                    registers[targetRegister].SetNull();
            }
            finally
            {
                left.Release();
                right.Release();
            }
        }

        if (!sorter.UseExternalSort || !sorter.ExternalSortLimit.HasValue) return false;
        sorter.TopKHeapInstance ??= new TopKHeap(
            sorter.ExternalSortLimit.Value,
            sorter,
            sorter.NOrderBy,
            sorter.Desc,
            sorter.Collations);
        return !sorter.TopKHeapInstance.ShouldKeepCandidate(registers, targetRegister);
    }

    private void ExecuteSorterSort(in VdbeOp op)
    {
        var sorter = _v.Cursor(op.P1)?.PSorter;
        if (sorter == null) return;

        if (sorter.UseExternalSort && sorter.TopKHeapInstance != null)
        {
            sorter.EnsureSortedIdx();
            sorter.TopKHeapInstance.ExtractSortedInto(sorter.SortedIdx);
        }
        else
        {
            sorter.CompleteSort();
        }
        sorter.ReadIdx = -1;
    }

    private bool ExecuteSorterData(
        in VdbeOp op,
        int nextPc,
        int opcodeCount,
        VdbeOp[] opcodes,
        Mem[] registers)
    {
        var sorter = _v.Cursor(op.P1)?.PSorter;
        if (sorter == null || sorter.ReadIdx < 0 || sorter.ReadIdx >= sorter.RowCount)
            return false;

        int physicalIndex = sorter.SortedIdx.Length >= sorter.RowCount
            ? sorter.SortedIdx[sorter.ReadIdx]
            : sorter.ReadIdx;
        var row = sorter.Row(physicalIndex);
        int dataStart = sorter.NOrderBy;
        int dataCount = op.P3;

        if (nextPc < opcodeCount &&
            opcodes[nextPc].Opcode == Opcode.ResultRow &&
            opcodes[nextPc].P1 == op.P2 &&
            opcodes[nextPc].P2 == dataCount)
        {
            var resultRow = _frame.EnsureResultRow(dataCount);
            CopySorterData(sorter, row, dataStart, resultRow, 0, dataCount, shallow: true);
            _v.Pc = nextPc + 1;
            return true;
        }

        CopySorterData(sorter, row, dataStart, registers, op.P2, dataCount, shallow: false);
        return false;
    }

    private static void CopySorterData(
        SorterState sorter,
        Span<Mem> row,
        int dataStart,
        Mem[] destination,
        int destinationStart,
        int count,
        bool shallow)
    {
        if (sorter.ProjectFirstKeyAsData && count > 0 && row.Length > 0)
        {
            CopySorterValue(sorter, row[0], ref destination[destinationStart], shallow);
            for (int i = 1; i < count && dataStart + i - 1 < row.Length; i++)
                CopySorterValue(sorter, row[dataStart + i - 1], ref destination[destinationStart + i], shallow);
            return;
        }

        for (int i = 0; i < count && dataStart + i < row.Length; i++)
            CopySorterValue(sorter, row[dataStart + i], ref destination[destinationStart + i], shallow);
    }

    private static void CopySorterValue(SorterState sorter, in Mem source, ref Mem destination, bool shallow)
    {
        if (shallow)
            ShallowCopy(source, ref destination);
        else
            CopyFromSortedRow(sorter, source, ref destination);
    }

    private static void CopyFromSortedRow(SorterState sorter, in Mem source, ref Mem destination)
    {
        Copy(source, ref destination);
        if (sorter.ReusesRowBuffer && source.Z != null && source.N > 0)
            destination.Z = source.Z.AsSpan(0, source.N).ToArray();
    }

    private bool ExecuteSorterNext(in VdbeOp op)
    {
        var cursor = _v.Cursor(op.P1);
        if (cursor?.PSorter == null) return false;
        cursor.PSorter.ReadIdx++;
        if (cursor.PSorter.ReadIdx < cursor.PSorter.RowCount)
        {
            cursor.NullRow = false;
            return true;
        }
        cursor.NullRow = true;
        return false;
    }

    private void ExecuteSorterKeys(in VdbeOp op, Mem[] registers)
    {
        var sorter = _v.Cursor(op.P1)?.PSorter;
        if (sorter == null || sorter.ReadIdx < 0 || sorter.ReadIdx >= sorter.RowCount) return;
        int physicalIndex = sorter.SortedIdx.Length >= sorter.RowCount
            ? sorter.SortedIdx[sorter.ReadIdx]
            : sorter.ReadIdx;
        var row = sorter.Row(physicalIndex);
        for (int i = 0; i < op.P3 && i < row.Length; i++)
            CopyFromSortedRow(sorter, row[i], ref registers[op.P2 + i]);
    }

    private void ExecuteSorterRow(in VdbeOp op, Mem[] registers)
    {
        var sorter = _v.Cursor(op.P1)?.PSorter;
        if (sorter == null) return;
        int requestedIndex = (int)IntVal(registers[op.P2]);
        if (requestedIndex < 0 || requestedIndex >= sorter.RowCount)
        {
            registers[op.P3].SetNull();
            return;
        }

        int physicalIndex = sorter.SortedIdx.Length >= sorter.RowCount
            ? sorter.SortedIdx[requestedIndex]
            : requestedIndex;
        var row = sorter.Row(physicalIndex);
        int position = op.P4.I >= 0 ? sorter.NOrderBy + op.P4.I : -(op.P4.I + 1);
        if (position >= 0 && position < row.Length)
            CopyFromSortedRow(sorter, row[position], ref registers[op.P3]);
        else
            registers[op.P3].SetNull();
    }

    private bool ShouldJumpSorterCompare(in VdbeOp op, Mem[] registers)
    {
        var sorter = _v.Cursor(op.P1)?.PSorter;
        if (sorter == null || sorter.ReadIdx < 0 || sorter.ReadIdx >= sorter.RowCount)
            return false;

        int physicalIndex = sorter.SortedIdx.Length >= sorter.RowCount
            ? sorter.SortedIdx[sorter.ReadIdx]
            : sorter.ReadIdx;
        var row = sorter.Row(physicalIndex);
        int keyColumnCount = op.P4.I;
        ref var key = ref registers[op.P3];
        if ((key.Flags & MemFlags.Blob) != 0 && key.Z != null)
        {
            int position = 0;
            int headerSize = (int)ReadVarint(key.Z, ref position);
            Span<uint> serialTypes = stackalloc uint[32];
            int serialTypeCount = 0;
            while (position < headerSize && serialTypeCount < serialTypes.Length)
                serialTypes[serialTypeCount++] = (uint)ReadVarint(key.Z, ref position);

            int dataPosition = headerSize;
            for (int i = 0; i < keyColumnCount && i < row.Length && i < serialTypeCount; i++)
            {
                var decoded = new Mem();
                int comparison;
                try
                {
                    dataPosition += VdbeMem.SerialGet(
                        key.Z.AsSpan(dataPosition), serialTypes[i], ref decoded);
                    comparison = VdbeMem.Compare(row[i], decoded, null);
                }
                finally
                {
                    decoded.Release();
                }
                if (comparison != 0) return true;
            }
            return false;
        }

        for (int i = 0; i < keyColumnCount && i < row.Length; i++)
        {
            if (VdbeMem.Compare(row[i], registers[op.P3 + i], null) != 0)
                return true;
        }
        return false;
    }
}
