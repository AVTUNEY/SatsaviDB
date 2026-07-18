using System.Buffers;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Execution;

internal sealed class TopKHeap : IComparer<int>
{
    private int[] _heap;
    private bool _ownsHeap;
    private int _heapCount;
    private readonly SorterState? _sorterState;
    private readonly Func<Mem[]>? _bufGetter;
    private readonly Func<int>? _strideGetter;
    private readonly int _k;
    private readonly int _nOrderBy;
    private readonly bool[] _desc;
    private readonly string?[]? _collations;
    private readonly bool _singleKeyNoCollation;
    private SorterComparer? _comparer;
    private Mem[]? _comparerBuf;
    private int _comparerStride;

    public TopKHeap(int k, SorterState sorterState, int nOrderBy, bool[] desc, string?[]? collations)
    {
        _k = k;
        _sorterState = sorterState;
        _nOrderBy = nOrderBy;
        _desc = desc;
        _collations = collations;
        _singleKeyNoCollation = nOrderBy == 1 && (collations == null || collations.Length == 0 || collations[0] == null);
        _heap = ArrayPool<int>.Shared.Rent(checked(k + 1));
        _ownsHeap = true;
    }

    public TopKHeap(int k, Func<Mem[]> bufGetter, Func<int> strideGetter, int nOrderBy, bool[] desc,
        string?[]? collations)
    {
        _k = k;
        _bufGetter = bufGetter;
        _strideGetter = strideGetter;
        _nOrderBy = nOrderBy;
        _desc = desc;
        _collations = collations;
        _singleKeyNoCollation = nOrderBy == 1 && (collations == null || collations.Length == 0 || collations[0] == null);
        _heap = ArrayPool<int>.Shared.Rent(checked(k + 1));
        _ownsHeap = true;
    }

    private SorterComparer GetComparer()
    {
        Mem[] buf = _sorterState != null ? _sorterState.Buf : _bufGetter!();
        int stride = _sorterState != null ? _sorterState.Stride : _strideGetter!();
        if (_comparer == null || !ReferenceEquals(_comparerBuf, buf) || _comparerStride != stride)
        {
            _comparer = new SorterComparer(buf, stride, _nOrderBy, _desc, _collations);
            _comparerBuf = buf;
            _comparerStride = stride;
        }

        return _comparer;
    }

    public bool ShouldKeepCandidate(Mem[] aMem, int srcBase)
    {
        if (_k <= 0)
            return false;
        if (_heapCount < _k)
            return true;

        int worstIdx = _heap[0];
        if (_singleKeyNoCollation)
            return CompareCandidateToRow(aMem, srcBase, worstIdx) < 0;

        Mem[] buf = _sorterState != null ? _sorterState.Buf : _bufGetter!();
        int stride = _sorterState != null ? _sorterState.Stride : _strideGetter!();
        int worstBase = worstIdx * stride;
        for (int k = 0; k < _nOrderBy && k < stride; k++)
        {
            string? coll = _collations != null && k < _collations.Length ? _collations[k] : null;
            int cmp = VdbeMem.Compare(aMem[srcBase + k], buf[worstBase + k], coll);
            if (cmp != 0)
            {
                if (_desc.Length > k && _desc[k])
                    cmp = -cmp;
                return cmp < 0;
            }
        }

        return false;
    }

    private int CompareCandidateToRow(Mem[] aMem, int srcBase, int rowIndex)
    {
        Mem[] buf = _sorterState != null ? _sorterState.Buf : _bufGetter!();
        int stride = _sorterState != null ? _sorterState.Stride : _strideGetter!();
        int rowBase = rowIndex * stride;
        int cmp = CompareMemFast(in aMem[srcBase], in buf[rowBase]);
        return _desc.Length > 0 && _desc[0] ? -cmp : cmp;
    }

    private int CompareRows(int leftRow, int rightRow)
    {
        if (!_singleKeyNoCollation)
            return GetComparer().Compare(leftRow, rightRow);

        Mem[] buf = _sorterState != null ? _sorterState.Buf : _bufGetter!();
        int stride = _sorterState != null ? _sorterState.Stride : _strideGetter!();
        int cmp = CompareMemFast(in buf[leftRow * stride], in buf[rightRow * stride]);
        return _desc.Length > 0 && _desc[0] ? -cmp : cmp;
    }

    private static int CompareMemFast(in Mem lhs, in Mem rhs)
    {
        bool lNull = (lhs.Flags & MemFlags.Null) != 0;
        bool rNull = (rhs.Flags & MemFlags.Null) != 0;
        if (lNull || rNull)
        {
            if (lNull && rNull) return 0;
            return lNull ? -1 : 1;
        }

        bool lNum = (lhs.Flags & (MemFlags.Int | MemFlags.Real | MemFlags.IntReal)) != 0;
        bool rNum = (rhs.Flags & (MemFlags.Int | MemFlags.Real | MemFlags.IntReal)) != 0;
        if (lNum && rNum)
        {
            bool lInt = (lhs.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
            bool rInt = (rhs.Flags & (MemFlags.Int | MemFlags.IntReal)) != 0;
            if (lInt && rInt) return lhs.I.CompareTo(rhs.I);

            double ld = lInt ? lhs.I : lhs.R;
            double rd = rInt ? rhs.I : rhs.R;
            return ld.CompareTo(rd);
        }

        if ((lhs.Flags & MemFlags.Str) != 0 &&
            (rhs.Flags & MemFlags.Str) != 0 &&
            lhs.Z != null && rhs.Z != null)
        {
            return lhs.Z.AsSpan(0, lhs.N).SequenceCompareTo(rhs.Z.AsSpan(0, rhs.N));
        }

        return VdbeMem.Compare(in lhs, in rhs, null);
    }

    public bool TryAddRow(int rowIndex)
    {
        if (_k <= 0)
            return false;

        if (_heapCount < _k)
        {
            _heap[_heapCount++] = rowIndex;
            if (_heapCount == _k)
                BuildHeap();
            return true;
        }

        int worstIdx = _heap[0];
        int cmp = CompareRows(rowIndex, worstIdx);

        if (cmp < 0)
        {
            _heap[0] = rowIndex;
            SiftDown(0);
            return true;
        }

        return false;
    }

    public bool TryAddOrReplaceRow(Mem[] aMem, int srcBase, int nCols)
    {
        if (_sorterState == null)
            throw new InvalidOperationException("TopK row replacement requires a sorter state.");
        if (_k <= 0)
            return false;

        if (_heapCount < _k)
        {
            _sorterState.AddRow(aMem, srcBase, nCols);
            _heap[_heapCount++] = _sorterState.RowCount - 1;
            if (_heapCount == _k)
                BuildHeap();
            return true;
        }

        int worstIdx = _heap[0];
        if (_singleKeyNoCollation
                ? CompareCandidateToRow(aMem, srcBase, worstIdx) >= 0
                : !ShouldKeepCandidate(aMem, srcBase))
            return false;

        _sorterState.CopyRowInto(worstIdx, aMem, srcBase, nCols);
        SiftDown(0);
        return true;
    }

    public void AddOrReplacePrecheckedRow(Mem[] aMem, int srcBase, int nCols)
    {
        if (_sorterState == null)
            throw new InvalidOperationException("TopK row replacement requires a sorter state.");
        if (_heapCount < _k)
        {
            _sorterState.AddRow(aMem, srcBase, nCols);
            _heap[_heapCount++] = _sorterState.RowCount - 1;
            if (_heapCount == _k)
                BuildHeap();
            return;
        }

        int worstIdx = _heap[0];
        _sorterState.CopyRowInto(worstIdx, aMem, srcBase, nCols);
        SiftDown(0);
    }

    public int[] ExtractSorted()
    {
        if (_heapCount == 0)
            return Array.Empty<int>();

        int[] result = new int[_heapCount];
        ExtractSortedInto(result);
        return result;
    }

    public int ExtractSortedInto(Span<int> destination)
    {
        if (_heapCount == 0)
            return 0;

        int count = Math.Min(_heapCount, destination.Length);
        int[] temp = ArrayPool<int>.Shared.Rent(_heapCount);
        _heap.AsSpan(0, _heapCount).CopyTo(temp);
        Array.Sort(temp, 0, _heapCount, this);
        temp.AsSpan(0, count).CopyTo(destination);
        ArrayPool<int>.Shared.Return(temp);
        return count;
    }

    private void BuildHeap()
    {
        for (int i = _heapCount / 2 - 1; i >= 0; i--)
            SiftDown(i);
    }

    private void SiftDown(int idx)
    {
        int size = _heapCount;
        while (true)
        {
            int smallest = idx;
            int left = 2 * idx + 1;
            int right = 2 * idx + 2;

            if (left < size && -CompareRows(_heap[left], _heap[smallest]) < 0)
                smallest = left;

            if (right < size && -CompareRows(_heap[right], _heap[smallest]) < 0)
                smallest = right;

            if (smallest == idx) break;

            (_heap[idx], _heap[smallest]) = (_heap[smallest], _heap[idx]);
            idx = smallest;
        }
    }

    public int Count => _heapCount;

    public void Release()
    {
        if (!_ownsHeap)
            return;

        ArrayPool<int>.Shared.Return(_heap, clearArray: false);
        _heap = Array.Empty<int>();
        _heapCount = 0;
        _ownsHeap = false;
    }

    int IComparer<int>.Compare(int left, int right) => CompareRows(left, right);
}
