using System;
using System.Buffers;

namespace SatsaviDB.Infrastructure.Memory;

internal static class SortComparisonBufferPool
{
    private static readonly ArrayPool<bool> BoolPool = ArrayPool<bool>.Shared;
    private static readonly ArrayPool<int> IntPool = ArrayPool<int>.Shared;

    public static bool[] RentBoolArray(int minimumLength)
    {
        if (minimumLength <= 0) return Array.Empty<bool>();
        return BoolPool.Rent(minimumLength);
    }

    public static void ReturnBoolArray(bool[] array, bool clearBuffer = false)
    {
        if (array.Length == 0) return;
        if (clearBuffer) Array.Clear(array, 0, array.Length);
        BoolPool.Return(array, clearBuffer);
    }

    public static int[] RentIntArray(int minimumLength)
    {
        if (minimumLength <= 0) return Array.Empty<int>();
        return IntPool.Rent(minimumLength);
    }

    public static void ReturnIntArray(int[] array, bool clearBuffer = false)
    {
        if (array.Length == 0) return;
        if (clearBuffer) Array.Clear(array, 0, array.Length);
        IntPool.Return(array, clearBuffer);
    }
}
