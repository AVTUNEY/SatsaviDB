using SatsaviDB.Utils.Common;

namespace SatsaviDB.Vdbe;

public sealed class TopKHeap
{
    private List<int> _heap;
    private Func<Mem[]> _bufGetter;
    private Func<int> _strideGetter;
    private int _k;
    private int _nOrderBy;
    private bool[] _desc;
    private string?[]? _collations;
    private SorterComparer? _comparer;
    private Mem[]? _comparerBuf;
    private int _comparerStride;

    public TopKHeap(int k, Func<Mem[]> bufGetter, Func<int> strideGetter, int nOrderBy, bool[] desc,
        string?[]? collations)
    {
        _k = k;
        _bufGetter = bufGetter;
        _strideGetter = strideGetter;
        _nOrderBy = nOrderBy;
        _desc = desc;
        _collations = collations;
        _heap = new List<int>(k + 1);
        _comparer = null;
    }

    private SorterComparer GetComparer()
    {
        var buf = _bufGetter();
        var stride = _strideGetter();
        if (_comparer == null || !ReferenceEquals(_comparerBuf, buf) || _comparerStride != stride)
        {
            _comparer = new SorterComparer(buf, stride, _nOrderBy, _desc, _collations);
            _comparerBuf = buf;
            _comparerStride = stride;
        }

        return _comparer;
    }

    public bool TryAddRow(int rowIndex)
    {
        if (_heap.Count < _k)
        {
            _heap.Add(rowIndex);
            if (_heap.Count == _k)
            {
                BuildHeap();
            }

            return true;
        }

        int worstIdx = _heap[0];
        int cmp = GetComparer().Compare(rowIndex, worstIdx);

        bool isBetter = (cmp < 0);

        if (isBetter)
        {
            _heap[0] = rowIndex;
            SiftDown(0);
            return true;
        }

        return false;
    }

    public int[] ExtractSorted()
    {
        if (_heap.Count == 0)
            return Array.Empty<int>();

        int[] result = new int[_heap.Count];

        var tempHeap = new List<int>(_heap);

        for (int i = tempHeap.Count - 1; i >= 0; i--)
        {
            result[i] = tempHeap[0];
            tempHeap[0] = tempHeap[i];
            tempHeap.RemoveAt(i);
            if (tempHeap.Count > 0)
                SiftDownTemp(tempHeap, 0);
        }

        return result;
    }

    private void SiftDownTemp(List<int> heap, int idx)
    {
        int size = heap.Count;
        while (true)
        {
            int smallest = idx;
            int left = 2 * idx + 1;
            int right = 2 * idx + 2;

            if (left < size)
            {
                int cmp = GetComparer().Compare(heap[left], heap[smallest]);
                // Always flip to get consistent min-heap behavior regardless of DESC/ASC
                cmp = -cmp;
                if (cmp < 0)
                    smallest = left;
            }

            if (right < size)
            {
                int cmp = GetComparer().Compare(heap[right], heap[smallest]);
                cmp = -cmp;
                if (cmp < 0)
                    smallest = right;
            }

            if (smallest != idx)
            {
                (heap[idx], heap[smallest]) = (heap[smallest], heap[idx]);
                idx = smallest;
            }
            else
                break;
        }
    }

    private void BuildHeap()
    {
        for (int i = _heap.Count / 2 - 1; i >= 0; i--)
            SiftDown(i);
    }

    private void SiftDown(int idx)
    {
        int size = _heap.Count;
        while (true)
        {
            int smallest = idx;
            int left = 2 * idx + 1;
            int right = 2 * idx + 2;

            if (left < size)
            {
                int cmp = GetComparer().Compare(_heap[left], _heap[smallest]);
                cmp = -cmp;

                if (cmp < 0) smallest = left;
            }

            if (right < size)
            {
                int cmp = GetComparer().Compare(_heap[right], _heap[smallest]);
                cmp = -cmp;

                if (cmp < 0) smallest = right;
            }

            if (smallest == idx) break;

            (_heap[idx], _heap[smallest]) = (_heap[smallest], _heap[idx]);
            idx = smallest;
        }
    }

    public int Count => _heap.Count;
}
