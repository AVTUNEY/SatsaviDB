using System;
using System.Collections.Generic;
using SatsaviDB.Vdbe;
using SatsaviDB.Utils;

namespace SatsaviDB.Utils
{
    public sealed class SorterComparer : IComparer<int>
    {
        private Mem[] _buf = Array.Empty<Mem>();
        private int _stride;
        private int _nOrderBy;
        private bool[] _desc = Array.Empty<bool>();
        private string?[]? _collations;

        public int Compare(int a, int b)
        {
            int aBase = a * _stride;
            int bBase = b * _stride;
            for (int k = 0; k < _nOrderBy && k < _stride; k++)
            {
                string? coll = _collations != null && k < _collations.Length ? _collations[k] : null;
                
                if (coll != null)
                {
                    coll = CollationCache.Intern(coll);
                    _collations![k] = coll;
                }
                
                int cmp = VdbeMem.Compare(_buf[aBase + k], _buf[bBase + k], coll);
                if (cmp != 0)
                    return (_desc.Length > k && _desc[k]) ? -cmp : cmp;
            }
            return 0;
        }

        /// <summary>
        /// Configure comparer for a sort operation.
        /// </summary>
        public void Configure(Mem[] buf, int stride, int nOrderBy, bool[] desc, string?[]? collations)
        {
            _buf = buf;
            _stride = stride;
            _nOrderBy = nOrderBy;
            _desc = desc;
            _collations = collations;
        }
        
        public void Reset()
        {
            _buf = Array.Empty<Mem>();
            _stride = 0;
            _nOrderBy = 0;
            _desc = Array.Empty<bool>();
            _collations = null;
        }

        private static readonly SorterComparer s_instance = new();

        public static SorterComparer Shared => s_instance;
    }
}
