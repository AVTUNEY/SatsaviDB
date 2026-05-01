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
    private bool _useDescComparison;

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
        _useDescComparison = desc.Length > 0 && desc[0];
    }
    
    private SorterComparer GetComparer()
    {
        if (_comparer == null)
        {
            var buf = _bufGetter();
            var stride = _strideGetter();
            _comparer = new SorterComparer(buf, stride, _nOrderBy, _desc, _collations);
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
            // Replace worst item with new row
            _heap[0] = rowIndex;
            SiftDown(0);
            return true;
        }

        return false; // Row not in top-K, discard
    }

    public int[] ExtractSorted()
    {
        if (_heap.Count == 0)
            return Array.Empty<int>();

        int[] result = new int[_heap.Count];

        var tempHeap = new List<int>(_heap);

        for (int i = tempHeap.Count - 1; i >= 0; i--)
        {
            // For DESC queries with min-heap, extraction order is already DESC
            // We fill from index 0 onward to maintain DESC order in result
            int resultIdx = _useDescComparison ? (tempHeap.Count - 1 - i) : i;
            result[resultIdx] = tempHeap[0];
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
                if (!_useDescComparison)
                    cmp = -cmp;
                if (cmp < 0)
                    smallest = left;
            }

            if (right < size)
            {
                int cmp = GetComparer().Compare(heap[right], heap[smallest]);
                if (!_useDescComparison)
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
                if (!_useDescComparison)
                    cmp = -cmp; // Flip for max-heap (ASC keeps K smallest)

                if (cmp < 0) smallest = left;
            }

            if (right < size)
            {
                int cmp = GetComparer().Compare(_heap[right], _heap[smallest]);
                if (!_useDescComparison)
                    cmp = -cmp; // Flip for max-heap (ASC keeps K smallest)

                if (cmp < 0) smallest = right;
            }

            if (smallest == idx) break;

            (_heap[idx], _heap[smallest]) = (_heap[smallest], _heap[idx]);
            idx = smallest;
        }
    }

    public int Count => _heap.Count;
}