using System;
using System.Collections.Generic;

namespace SatsaviDB.Storage;


internal sealed class RowSet
{


    private readonly List<long> _entries = new(64);
    private bool _sorted;
    private int _batch;
    private int _readPos;
    private bool _extracting;


    public void Insert(long rowid)
    {

        System.Diagnostics.Debug.Assert(!_extracting);
        _entries.Add(rowid);
        _sorted = false;
    }


    public bool Test(long rowid, int batch)
    {
        if (batch != _batch)
        {
            SortAndDedup();
            _batch = batch;
        }
        if (!_sorted) SortAndDedup();

        int lo = 0, hi = _entries.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            long v = _entries[mid];
            if (v == rowid) return true;
            if (v < rowid) lo = mid + 1;
            else hi = mid - 1;
        }
        return false;
    }


    public bool Smallest(out long rowid)
    {
        if (!_sorted) SortAndDedup();
        _extracting = true;

        while (_readPos < _entries.Count)
        {
            rowid = _entries[_readPos++];
            return true;
        }
        rowid = 0;
        return false;
    }


    private void SortAndDedup()
    {
        _entries.Sort();

        int w = 0;
        for (int r = 0; r < _entries.Count; r++)
        {
            if (w == 0 || _entries[r] != _entries[w - 1])
                _entries[w++] = _entries[r];
        }
        if (w < _entries.Count) _entries.RemoveRange(w, _entries.Count - w);
        _sorted = true;
    }
}
