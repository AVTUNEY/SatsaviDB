namespace SatsaviDB.Infrastructure.Simd;

internal static class SimdComparisons
{
    public static int CompareInt32Arrays(ReadOnlySpan<int> array1, ReadOnlySpan<int> array2)
    {
        int minLen = Math.Min(array1.Length, array2.Length);

        for (int i = 0; i < minLen; i++)
        {
            if (array1[i] != array2[i])
            {
                return array1[i] < array2[i] ? -1 : 1;
            }
        }

        return array1.Length.CompareTo(array2.Length);
    }

    public static int CompareLongArrays(ReadOnlySpan<long> array1, ReadOnlySpan<long> array2)
    {
        int minLen = Math.Min(array1.Length, array2.Length);

        for (int i = 0; i < minLen; i++)
        {
            if (array1[i] != array2[i])
            {
                return array1[i] < array2[i] ? -1 : 1;
            }
        }

        return array1.Length.CompareTo(array2.Length);
    }

    public static int CompareDoubleArrays(ReadOnlySpan<double> array1, ReadOnlySpan<double> array2)
    {
        int minLen = Math.Min(array1.Length, array2.Length);

        for (int i = 0; i < minLen; i++)
        {
            if (array1[i] != array2[i])
            {
                return array1[i] < array2[i] ? -1 : 1;
            }
        }

        return array1.Length.CompareTo(array2.Length);
    }

    public static int[] CompareArraysPairwise(ReadOnlySpan<int> array1, ReadOnlySpan<int> array2, int pairCount)
    {
        var results = new int[pairCount];
        int elementCount = Math.Min(pairCount, Math.Min(array1.Length, array2.Length));

        for (int i = 0; i < elementCount; i++)
        {
            if (array1[i] < array2[i]) results[i] = -1;
            else if (array1[i] > array2[i]) results[i] = 1;
            else results[i] = 0;
        }

        return results;
    }

    public static ulong CompareInt32Batch(ReadOnlySpan<int> values, int threshold, ComparisonOp op)
    {
        if (values.Length > 64) values = values.Slice(0, 64);

        ulong mask = 0;

        for (int i = 0; i < values.Length; i++)
        {
            bool matches = op switch
            {
                ComparisonOp.LessThan => values[i] < threshold,
                ComparisonOp.LessThanOrEqual => values[i] <= threshold,
                ComparisonOp.Equal => values[i] == threshold,
                ComparisonOp.GreaterThanOrEqual => values[i] >= threshold,
                ComparisonOp.GreaterThan => values[i] > threshold,
                ComparisonOp.NotEqual => values[i] != threshold,
                _ => false
            };

            if (matches) mask |= 1UL << i;
        }

        return mask;
    }

    public static int[] FilterIndicesInt32(ReadOnlySpan<int> values, int threshold, ComparisonOp op)
    {
        var matches = new int[values.Length];
        int count = 0;

        for (int i = 0; i < values.Length; i++)
        {
            bool match = op switch
            {
                ComparisonOp.LessThan => values[i] < threshold,
                ComparisonOp.LessThanOrEqual => values[i] <= threshold,
                ComparisonOp.Equal => values[i] == threshold,
                ComparisonOp.GreaterThanOrEqual => values[i] >= threshold,
                ComparisonOp.GreaterThan => values[i] > threshold,
                ComparisonOp.NotEqual => values[i] != threshold,
                _ => false
            };

            if (match) matches[count++] = i;
        }

        Array.Resize(ref matches, count);
        return matches;
    }

    public static long SumInt64Batch(ReadOnlySpan<long> values)
    {
        long sum = 0;

        for (int i = 0; i < values.Length; i++)
        {
            sum += values[i];
        }

        return sum;
    }

    public static int CountBatch(ReadOnlySpan<bool> flags)
    {
        int count = 0;
        for (int i = 0; i < flags.Length; i++)
        {
            if (flags[i]) count++;
        }

        return count;
    }

    public static uint BatchHashKey(byte[] key, uint seed = 2166136261u)
    {
        const uint fnvPrime = 16777619u;
        uint hash = seed;

        for (int i = 0; i < key.Length; i++)
        {
            hash ^= key[i];
            hash *= fnvPrime;
        }

        return hash;
    }

    public static int CompareMemory(ReadOnlySpan<byte> mem1, ReadOnlySpan<byte> mem2)
    {
        int minLen = Math.Min(mem1.Length, mem2.Length);

        for (int i = 0; i < minLen; i++)
        {
            if (mem1[i] != mem2[i])
            {
                return mem1[i] < mem2[i] ? -1 : 1;
            }
        }

        return mem1.Length.CompareTo(mem2.Length);
    }

    public static bool EqualsMemory(ReadOnlySpan<byte> mem1, ReadOnlySpan<byte> mem2)
    {
        if (mem1.Length != mem2.Length) return false;
        return mem1.SequenceEqual(mem2);
    }

    public enum ComparisonOp
    {
        LessThan,
        LessThanOrEqual,
        Equal,
        GreaterThanOrEqual,
        GreaterThan,
        NotEqual
    }
}