using System.Runtime.CompilerServices;

namespace SatsaviDB.Compiler;

public class IndexInfo
{
    public string Name = "";
    public string TableName = "";
    public int TableRootPage;
    public bool Unique;
    public List<string> Columns = new();
    public List<int> ColumnIndexes = new();
    public List<bool> Descending = new();
    public List<Expr?> ColumnExprs = new();
    public List<IndexEntry> Entries = new();
    public Expr? WhereExpr;
    public IndexStatistics? Statistics;
    private Dictionary<ExactIntKey, int>? _exactIntKeyPositions;
    private int _exactIntKeyColumns;
    private int _exactIntKeyEntryCount;

    public int FindFirstGE(SatsaviDB.Vdbe.Mem[] searchKeys, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, nSearch) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public bool TryFindExactIntKeyPosition(SatsaviDB.Vdbe.Mem[] searchKeys, int keyBase, int nSearch, out int position)
    {
        position = -1;
        if ((uint)(nSearch - 1) > 1u || searchKeys.Length - keyBase < nSearch)
            return false;

        if (!TryCreateExactIntKey(searchKeys, keyBase, nSearch, out var key))
            return false;

        EnsureExactIntKeyPositions(nSearch);
        return _exactIntKeyPositions != null && _exactIntKeyPositions.TryGetValue(key, out position);
    }

    public bool TryFindExactIntKeyPosition(in SatsaviDB.Vdbe.Mem searchKey, out int position)
    {
        position = -1;
        if ((searchKey.Flags & SatsaviDB.Vdbe.MemFlags.Int) == 0)
            return false;

        EnsureExactIntKeyPositions(1);
        return _exactIntKeyPositions != null &&
               _exactIntKeyPositions.TryGetValue(new ExactIntKey(searchKey.I, 0, 1), out position);
    }

    public void InvalidateExactKeyCache()
    {
        _exactIntKeyPositions = null;
        _exactIntKeyColumns = 0;
        _exactIntKeyEntryCount = -1;
    }

    public int FindFirstGE(SatsaviDB.Vdbe.Mem[] searchKeys, int keyBase, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, keyBase, nSearch) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGE(in SatsaviDB.Vdbe.Mem searchKey)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareFirstKey(Entries[mid].Keys, in searchKey) < 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGT(SatsaviDB.Vdbe.Mem[] searchKeys, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, nSearch) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGT(SatsaviDB.Vdbe.Mem[] searchKeys, int keyBase, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareKeys(Entries[mid].Keys, searchKeys, keyBase, nSearch) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindFirstGT(in SatsaviDB.Vdbe.Mem searchKey)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (CompareFirstKey(Entries[mid].Keys, in searchKey) <= 0)
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindInsertPos(SatsaviDB.Vdbe.Mem[] keys, long rowid, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        if (hi == 0) return 0;

        var last = Entries[hi - 1];
        int lastCmp = CompareKeys(last.Keys, keys, nSearch);
        if (lastCmp < 0 || (lastCmp == 0 && last.Rowid < rowid))
            return hi;

        var first = Entries[0];
        int firstCmp = CompareKeys(first.Keys, keys, nSearch);
        if (firstCmp > 0 || (firstCmp == 0 && first.Rowid >= rowid))
            return 0;

        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            int cmp = CompareKeys(Entries[mid].Keys, keys, nSearch);
            if (cmp < 0 || (cmp == 0 && Entries[mid].Rowid < rowid))
                lo = mid + 1;
            else
                hi = mid;
        }
        return lo;
    }

    public int FindExact(SatsaviDB.Vdbe.Mem[] keys, long rowid, int nSearch)
    {
        int lo = 0, hi = Entries.Count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            var entry = Entries[mid];
            int cmp = CompareKeys(entry.Keys, keys, nSearch);
            if (cmp == 0)
                cmp = entry.Rowid < rowid ? -1 : (entry.Rowid > rowid ? 1 : 0);

            if (cmp < 0)
                lo = mid + 1;
            else
                hi = mid;
        }

        if (lo < Entries.Count)
        {
            var entry = Entries[lo];
            if (entry.Rowid == rowid && CompareKeys(entry.Keys, keys, nSearch) == 0)
                return lo;
        }

        return -1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareKeys(SatsaviDB.Vdbe.Mem[] a, SatsaviDB.Vdbe.Mem[] b, int nCols)
    {
        if (nCols == 2 && a.Length >= 2 && b.Length >= 2)
            return CompareTwoKeys(a, b);

        int an = a.Length, bn = b.Length;
        int n = nCols < an ? nCols : an;
        if (bn < n) n = bn;
        for (int i = 0; i < n; i++)
        {
            int cmp = CompareMemVal(in a[i], in b[i]);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareKeys(SatsaviDB.Vdbe.Mem[] a, SatsaviDB.Vdbe.Mem[] b, int bBase, int nCols)
    {
        if (nCols == 2 && a.Length >= 2 && b.Length - bBase >= 2)
            return CompareTwoKeys(a, b, bBase);

        int an = a.Length;
        int availableB = b.Length - bBase;
        int n = nCols < an ? nCols : an;
        if (availableB < n) n = availableB;
        for (int i = 0; i < n; i++)
        {
            int cmp = CompareMemVal(in a[i], in b[bBase + i]);
            if (cmp != 0) return cmp;
        }
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareFirstKey(SatsaviDB.Vdbe.Mem[] a, in SatsaviDB.Vdbe.Mem b)
        => a.Length == 0 ? 0 : CompareMemVal(in a[0], in b);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareTwoKeys(SatsaviDB.Vdbe.Mem[] a, SatsaviDB.Vdbe.Mem[] b)
    {
        int cmp = CompareMemValFast(in a[0], in b[0]);
        return cmp != 0 ? cmp : CompareMemValFast(in a[1], in b[1]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareTwoKeys(SatsaviDB.Vdbe.Mem[] a, SatsaviDB.Vdbe.Mem[] b, int bBase)
    {
        int cmp = CompareMemValFast(in a[0], in b[bBase]);
        return cmp != 0 ? cmp : CompareMemValFast(in a[1], in b[bBase + 1]);
    }

    private void EnsureExactIntKeyPositions(int nSearch)
    {
        if (_exactIntKeyPositions != null &&
            _exactIntKeyColumns == nSearch &&
            _exactIntKeyEntryCount == Entries.Count)
            return;

        var positions = new Dictionary<ExactIntKey, int>(Entries.Count);
        for (int i = 0; i < Entries.Count; i++)
        {
            if (TryCreateExactIntKey(Entries[i].Keys, 0, nSearch, out var key) &&
                !positions.ContainsKey(key))
            {
                positions.Add(key, i);
            }
        }

        _exactIntKeyPositions = positions;
        _exactIntKeyColumns = nSearch;
        _exactIntKeyEntryCount = Entries.Count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryCreateExactIntKey(
        SatsaviDB.Vdbe.Mem[] keys,
        int keyBase,
        int nSearch,
        out ExactIntKey key)
    {
        key = default;
        if ((uint)(nSearch - 1) > 1u || keys.Length - keyBase < nSearch)
            return false;

        ref readonly var first = ref keys[keyBase];
        if ((first.Flags & SatsaviDB.Vdbe.MemFlags.Int) == 0)
            return false;

        long second = 0;
        if (nSearch == 2)
        {
            ref readonly var secondMem = ref keys[keyBase + 1];
            if ((secondMem.Flags & SatsaviDB.Vdbe.MemFlags.Int) == 0)
                return false;
            second = secondMem.I;
        }

        key = new ExactIntKey(first.I, second, nSearch);
        return true;
    }

    private readonly struct ExactIntKey : IEquatable<ExactIntKey>
    {
        private readonly long _a;
        private readonly long _b;
        private readonly int _count;

        public ExactIntKey(long a, long b, int count)
        {
            _a = a;
            _b = b;
            _count = count;
        }

        public bool Equals(ExactIntKey other)
            => _a == other._a && _b == other._b && _count == other._count;

        public override bool Equals(object? obj)
            => obj is ExactIntKey other && Equals(other);

        public override int GetHashCode()
            => HashCode.Combine(_a, _b, _count);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareMemValFast(in SatsaviDB.Vdbe.Mem a, in SatsaviDB.Vdbe.Mem b)
    {
        if ((a.Flags | b.Flags) == SatsaviDB.Vdbe.MemFlags.Int)
            return a.I < b.I ? -1 : (a.I > b.I ? 1 : 0);
        return CompareMemVal(in a, in b);
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int[] CompareKeysBatch(SatsaviDB.Vdbe.Mem[] a, SatsaviDB.Vdbe.Mem[] b, int nCols)
    {
        int minLen = Math.Min(a.Length, b.Length);
        if (minLen > nCols) minLen = nCols;
        var results = new int[minLen];
        for (int i = 0; i < minLen; i++) results[i] = CompareMemVal(in a[i], in b[i]);
        return results;
    }
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CompareMemVal(in SatsaviDB.Vdbe.Mem a, in SatsaviDB.Vdbe.Mem b)
    {
        var fa = a.Flags;
        var fb = b.Flags;

        bool aNull = (fa & SatsaviDB.Vdbe.MemFlags.Null) != 0;
        bool bNull = (fb & SatsaviDB.Vdbe.MemFlags.Null) != 0;
        if (aNull | bNull)
        {
            if (aNull && bNull) return 0;
            return aNull ? -1 : 1;
        }

        const SatsaviDB.Vdbe.MemFlags numMask = SatsaviDB.Vdbe.MemFlags.Int | SatsaviDB.Vdbe.MemFlags.Real;
        bool aNum = (fa & numMask) != 0;
        bool bNum = (fb & numMask) != 0;

        if (aNum & bNum)
        {
            if ((fa & SatsaviDB.Vdbe.MemFlags.Int) != 0 && (fb & SatsaviDB.Vdbe.MemFlags.Int) != 0)
                return a.I < b.I ? -1 : (a.I > b.I ? 1 : 0);
            return CompareNumeric(in a, in b);
        }
        if (aNum) return -1;
        if (bNum) return 1;

        bool aStr = (fa & SatsaviDB.Vdbe.MemFlags.Str) != 0;
        bool bStr = (fb & SatsaviDB.Vdbe.MemFlags.Str) != 0;
        if (aStr & bStr) return CompareText(in a, in b);
        if (aStr) return -1;
        if (bStr) return 1;

        bool aBlob = (fa & SatsaviDB.Vdbe.MemFlags.Blob) != 0;
        bool bBlob = (fb & SatsaviDB.Vdbe.MemFlags.Blob) != 0;
        if (aBlob & bBlob) return CompareBlob(in a, in b);
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int MemTypeOrder(in SatsaviDB.Vdbe.Mem m)
    {
        var f = m.Flags;
        if ((f & SatsaviDB.Vdbe.MemFlags.Null) != 0) return 0;
        if ((f & SatsaviDB.Vdbe.MemFlags.Int) != 0) return 1;
        if ((f & SatsaviDB.Vdbe.MemFlags.Real) != 0) return 1;
        if ((f & SatsaviDB.Vdbe.MemFlags.Str) != 0) return 2;
        if ((f & SatsaviDB.Vdbe.MemFlags.Blob) != 0) return 3;
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareNumeric(in SatsaviDB.Vdbe.Mem a, in SatsaviDB.Vdbe.Mem b)
    {
        double da = (a.Flags & SatsaviDB.Vdbe.MemFlags.Int) != 0 ? (double)a.I : a.R;
        double db = (b.Flags & SatsaviDB.Vdbe.MemFlags.Int) != 0 ? (double)b.I : b.R;
        return da.CompareTo(db);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareText(in SatsaviDB.Vdbe.Mem a, in SatsaviDB.Vdbe.Mem b)
    {
        int an = a.Z != null ? a.N : 0;
        int bn = b.Z != null ? b.N : 0;
        if (an == 0) return bn == 0 ? 0 : -1;
        if (bn == 0) return 1;
        return a.Z!.AsSpan(0, an).SequenceCompareTo(b.Z!.AsSpan(0, bn));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int CompareBlob(in SatsaviDB.Vdbe.Mem a, in SatsaviDB.Vdbe.Mem b)
    {
        int na = a.Z != null ? a.N : 0;
        int nb = b.Z != null ? b.N : 0;
        if (na == 0) return nb == 0 ? 0 : -1;
        if (nb == 0) return 1;
        return a.Z!.AsSpan(0, na).SequenceCompareTo(b.Z!.AsSpan(0, nb));
    }
}

public sealed class IndexStatistics
{
    public long RowCount;
    public long[] DistinctPrefixCounts = Array.Empty<long>();

    public long AverageRowsPerPrefix(int prefixColumns)
    {
        if (prefixColumns <= 0 || RowCount <= 0)
            return Math.Max(1, RowCount);
        if (DistinctPrefixCounts.Length < prefixColumns)
            return Math.Max(1, RowCount);

        long distinct = DistinctPrefixCounts[prefixColumns - 1];
        if (distinct <= 0)
            return Math.Max(1, RowCount);
        return Math.Max(1, (RowCount + distinct - 1) / distinct);
    }
}
