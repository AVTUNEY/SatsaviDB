using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Caching;

namespace SatsaviDB.Utils.Common
{
    public sealed class SorterComparer : IComparer<int>
    {
        private Mem[] _buf;
        private int _stride;
        private int _nOrderBy;
        private bool[] _desc;
        private string?[]? _collations;

        public SorterComparer(Mem[] buf, int stride, int nOrderBy, bool[] desc, string?[]? collations)
        {
            _buf = buf;
            _stride = stride;
            _nOrderBy = nOrderBy;
            _desc = desc;
            _collations = collations;
            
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
            int aBase = a * _stride;
            int bBase = b * _stride;
            
            if (aBase >= _buf.Length || bBase >= _buf.Length)
                return a.CompareTo(b);
            
            for (int k = 0; k < _nOrderBy && k < _stride; k++)
            {
                if (aBase + k >= _buf.Length || bBase + k >= _buf.Length)
                    break;
                    
                string? coll = _collations != null && k < _collations.Length ? _collations[k] : null;

                int cmp = VdbeMem.Compare(_buf[aBase + k], _buf[bBase + k], coll);
                if (cmp != 0)
                    return (_desc.Length > k && _desc[k]) ? -cmp : cmp;
            }
            return 0;
        }
    }
}

