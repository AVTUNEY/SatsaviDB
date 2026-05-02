using System;
using System.Collections.Generic;
using System.Linq;

namespace SatsaviDB.Compiler;

public static class ExternalSorter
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

        return limit; // No optimization for very large limits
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

            if (aVal is IComparable comparable)
                return comparable.CompareTo(bVal);

            return aVal.ToString().CompareTo(bVal.ToString());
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

            if (aVal is IComparable comparable)
                return comparable.CompareTo(bVal) * -1; // Negate for descending

            return aVal.ToString().CompareTo(bVal.ToString()) * -1;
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