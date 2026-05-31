using System.Buffers;
using SatsaviDB.Utils.Common;

namespace SatsaviDB.Vdbe;

public sealed class TopKHeap
{
    private readonly int[] _heap;
    private int _heapCount;
    private readonly SorterState? _sorterState;
    private readonly Func<Mem[]>? _bufGetter;
    private readonly Func<int>? _strideGetter;
    private readonly int _k;
    private readonly int _nOrderBy;
    private readonly bool[] _desc;
    private readonly string?[]? _collations;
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
        _heap = new int[k + 1];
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
        _heap = new int[k + 1];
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
        int cmp = GetComparer().Compare(rowIndex, worstIdx);

        if (cmp < 0)
        {
            _heap[0] = rowIndex;
            SiftDown(0);
            return true;
        }

        return false;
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
        int size = _heapCount;

        for (int i = 0; i < count; i++)
        {
            destination[i] = temp[0];
            temp[0] = temp[--size];
            if (size > 0)
                SiftDownArray(temp, 0, size);
        }

        ArrayPool<int>.Shared.Return(temp);
        destination[..count].Reverse();
        return count;
    }

    private void SiftDownArray(int[] heap, int idx, int size)
    {
        var cmp = GetComparer();
        while (true)
        {
            int smallest = idx;
            int left = 2 * idx + 1;
            int right = 2 * idx + 2;

            if (left < size && -cmp.Compare(heap[left], heap[smallest]) < 0)
                smallest = left;

            if (right < size && -cmp.Compare(heap[right], heap[smallest]) < 0)
                smallest = right;

            if (smallest == idx) break;

            (heap[idx], heap[smallest]) = (heap[smallest], heap[idx]);
            idx = smallest;
        }
    }

    private void BuildHeap()
    {
        for (int i = _heapCount / 2 - 1; i >= 0; i--)
            SiftDown(i);
    }

    private void SiftDown(int idx)
    {
        var cmp = GetComparer();
        int size = _heapCount;
        while (true)
        {
            int smallest = idx;
            int left = 2 * idx + 1;
            int right = 2 * idx + 2;

            if (left < size && -cmp.Compare(_heap[left], _heap[smallest]) < 0)
                smallest = left;

            if (right < size && -cmp.Compare(_heap[right], _heap[smallest]) < 0)
                smallest = right;

            if (smallest == idx) break;

            (_heap[idx], _heap[smallest]) = (_heap[smallest], _heap[idx]);
            idx = smallest;
        }
    }

    public int Count => _heapCount;
}
