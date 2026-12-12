using System;
using System.Collections.Generic;
using SatsaviDB.Execution;
using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Caching;

namespace SatsaviDB.Infrastructure.Common
{
    internal sealed class SorterComparer : IComparer<int>
    {
        private Mem[] _buf;
        private int _stride;
        private int _nOrderBy;
        private bool[] _desc;
        private string?[]? _collations;
        private int _maxIndex;

        public SorterComparer(Mem[] buf, int stride, int nOrderBy, bool[] desc, string?[]? collations)
        {
            _buf = buf;
            _stride = stride;
            _nOrderBy = nOrderBy;
            _desc = desc;
            _collations = collations;
            _maxIndex = _stride > 0 ? (_buf.Length / _stride) - 1 : 0;

            if (_collations != null)
            {
                for (int i = 0; i < _collations.Length; i++)
                {
                    if (_collations[i] != null)
                    {
                        _collations[i] = CollationCache.Intern(_collations[i]);
                    }
                }
            }
        }

        public int Compare(int a, int b)
        {
            if (a > _maxIndex || b > _maxIndex)
                return a.CompareTo(b);

            int aBase = a * _stride;
            int bBase = b * _stride;

            for (int k = 0; k < _nOrderBy && k < _stride; k++)
            {
                string? coll = _collations != null && k < _collations.Length ? _collations[k] : null;

                int cmp = VdbeMem.Compare(_buf[aBase + k], _buf[bBase + k], coll);
                if (cmp != 0)
                    return (_desc.Length > k && _desc[k]) ? -cmp : cmp;
            }
            return a.CompareTo(b);
        }
    }
}

