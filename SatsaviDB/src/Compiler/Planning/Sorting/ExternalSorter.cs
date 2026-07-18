using System;
using System.Collections.Generic;

namespace SatsaviDB.Compiler;

internal static class ExternalSorter
{
    public static bool ShouldUseExternalSort(int estimatedRows, int? limit, int avgRowSize = 240)
    {
        if (!limit.HasValue)
            return false;

        if (limit.Value > 100_000)
            return false;

        long estimatedMemory = (long)estimatedRows * avgRowSize;
        long threshold = GlobalConfig.Instance.ExternalSortThreshold;

        return estimatedMemory > threshold;
    }

    public static int GetOptimalHeapSize(int limit)
    {
        int maxHeapSize = GlobalConfig.Instance.TopKHeapMaxSize;

        if (limit < 1_000)
            return limit;

        if (limit < 10_000)
            return Math.Min(limit * 2, maxHeapSize);

        return limit;
    }

    public static Comparison<object[]> CreateAscendingComparator(int sortColumnIndex)
    {
        return (a, b) =>
        {
            if (a == null || a[sortColumnIndex] == null)
                return b == null || b[sortColumnIndex] == null ? 0 : -1;
            if (b == null || b[sortColumnIndex] == null)
                return 1;

            object aVal = a[sortColumnIndex];
            object bVal = b[sortColumnIndex];

            if (aVal is long la && bVal is long lb) return la.CompareTo(lb);
            if (aVal is double da && bVal is double db) return da.CompareTo(db);
            if (aVal is string sa && bVal is string sb) return string.CompareOrdinal(sa, sb);
            if (aVal is int ia && bVal is int ib) return ia.CompareTo(ib);

            if (aVal is IComparable comparable)
            {
                try { return comparable.CompareTo(bVal); }
                catch { /* type mismatch: fall through to string comparison */ }
            }

            return string.Compare(aVal.ToString(), bVal.ToString(), StringComparison.Ordinal);
        };
    }

    public static Comparison<object[]> CreateDescendingComparator(int sortColumnIndex)
    {
        return (a, b) =>
        {
            if (a == null || a[sortColumnIndex] == null)
                return b == null || b[sortColumnIndex] == null ? 0 : 1;
            if (b == null || b[sortColumnIndex] == null)
                return -1;

            object aVal = a[sortColumnIndex];
            object bVal = b[sortColumnIndex];

            if (aVal is long la && bVal is long lb) return lb.CompareTo(la);
            if (aVal is double da && bVal is double db) return db.CompareTo(da);
            if (aVal is string sa && bVal is string sb) return string.CompareOrdinal(sb, sa);
            if (aVal is int ia && bVal is int ib) return ib.CompareTo(ia);

            if (aVal is IComparable comparable)
            {
                try { return comparable.CompareTo(bVal) * -1; }
                catch { /* type mismatch: fall through to string comparison */ }
            }

            return string.Compare(bVal.ToString(), aVal.ToString(), StringComparison.Ordinal);
        };
    }

    public static bool IsCostBeneficial(int estimatedRows, int? limit, long baselineMs)
    {
        if (baselineMs < 50)
            return false;

        if (!limit.HasValue || limit.Value > 10_000)
            return false;

        long estimatedMemory = (long)estimatedRows * 240;
        long threshold = GlobalConfig.Instance.ExternalSortThreshold;
        return estimatedMemory > threshold;
    }
}