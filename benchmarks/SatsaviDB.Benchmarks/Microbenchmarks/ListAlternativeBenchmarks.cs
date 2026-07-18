using System.Buffers;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;

namespace SatsaviDB.Benchmarks;

[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
public class ListAlternativeBenchmarks
{
    private const int OperationCount = 256;
    private List<int>? _optional;
    private object?[] _items = null!;
    private List<int> _path = null!;
    private uint[] _types = null!;
    private object? _sink;

    [Params(8, 64)]
    public int ItemCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _optional = null;
        _items = Enumerable.Range(0, ItemCount).Cast<object?>().ToArray();
        _path = Enumerable.Range(0, ItemCount).ToList();
        _types = Enumerable.Range(1, ItemCount).Select(static value => (uint)value).ToArray();
    }

    [BenchmarkCategory("EmptyFallback")]
    [Benchmark(Baseline = true, OperationsPerInvoke = OperationCount)]
    public int EmptyFallbackOriginal()
    {
        int total = 0;
        for (int i = 0; i < OperationCount; i++)
        {
            var values = _optional ?? new List<int>();
            _sink = values;
            total += values.Count;
        }
        return total;
    }

    [BenchmarkCategory("EmptyFallback")]
    [Benchmark(OperationsPerInvoke = OperationCount)]
    public int EmptyFallbackProposed()
    {
        int total = 0;
        for (int i = 0; i < OperationCount; i++)
        {
            IReadOnlyList<int> values = _optional is null ? Array.Empty<int>() : _optional;
            _sink = values;
            total += values.Count;
        }
        return total;
    }

    [BenchmarkCategory("ExactAppend")]
    [Benchmark(Baseline = true, OperationsPerInvoke = OperationCount)]
    public int ExactAppendOriginal()
    {
        int total = 0;
        for (int iteration = 0; iteration < OperationCount; iteration++)
        {
            var values = new List<object?>();
            for (int i = 0; i < _items.Length; i++)
                values.Add(_items[i]);
            _sink = values;
            total += values.Count;
        }
        return total;
    }

    [BenchmarkCategory("ExactAppend")]
    [Benchmark(OperationsPerInvoke = OperationCount)]
    public int ExactAppendProposed()
    {
        int total = 0;
        for (int iteration = 0; iteration < OperationCount; iteration++)
        {
            var values = new List<object?>(_items.Length);
            for (int i = 0; i < _items.Length; i++)
                values.Add(_items[i]);
            _sink = values;
            total += values.Count;
        }
        return total;
    }

    [BenchmarkCategory("RecursiveSlice")]
    [Benchmark(Baseline = true, OperationsPerInvoke = OperationCount)]
    public int RecursiveSliceOriginal()
    {
        int total = 0;
        for (int i = 0; i < OperationCount; i++)
            total += SumWithCopies(_path);
        return total;
    }

    [BenchmarkCategory("RecursiveSlice")]
    [Benchmark(OperationsPerInvoke = OperationCount)]
    public int RecursiveSliceProposed()
    {
        int total = 0;
        for (int i = 0; i < OperationCount; i++)
            total += SumWithOffset(_path, 0);
        return total;
    }

    [BenchmarkCategory("SplitRanges")]
    [Benchmark(Baseline = true, OperationsPerInvoke = OperationCount)]
    public int SplitRangesOriginal()
    {
        int total = 0;
        int splitAt = _path.Count / 2;
        for (int iteration = 0; iteration < OperationCount; iteration++)
        {
            List<int> left = _path.GetRange(0, splitAt);
            List<int> right = _path.GetRange(splitAt, _path.Count - splitAt);
            total += SumSegment(left, 0, left.Count) + SumSegment(right, 0, right.Count);
        }
        return total;
    }

    [BenchmarkCategory("SplitRanges")]
    [Benchmark(OperationsPerInvoke = OperationCount)]
    public int SplitRangesProposed()
    {
        int total = 0;
        int splitAt = _path.Count / 2;
        for (int iteration = 0; iteration < OperationCount; iteration++)
        {
            total += SumSegment(_path, 0, splitAt) +
                     SumSegment(_path, splitAt, _path.Count - splitAt);
        }
        return total;
    }

    [BenchmarkCategory("TemporaryTypes")]
    [Benchmark(Baseline = true, OperationsPerInvoke = OperationCount)]
    public uint TemporaryTypesOriginal()
    {
        uint total = 0;
        for (int iteration = 0; iteration < OperationCount; iteration++)
            total += BufferTypesOriginal(_types);
        return total;
    }

    [BenchmarkCategory("TemporaryTypes")]
    [Benchmark(OperationsPerInvoke = OperationCount)]
    public uint TemporaryTypesProposed()
    {
        uint total = 0;
        for (int iteration = 0; iteration < OperationCount; iteration++)
            total += BufferTypesProposed(_types);
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint BufferTypesOriginal(uint[] source)
    {
        var types = new List<uint>();
        for (int i = 0; i < source.Length; i++)
            types.Add(source[i]);
        uint total = 0;
        for (int i = 0; i < types.Count; i++)
            total += types[i];
        return total;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static uint BufferTypesProposed(uint[] source)
    {
        uint[]? rented = null;
        Span<uint> types = source.Length <= 32
            ? stackalloc uint[source.Length]
            : (rented = ArrayPool<uint>.Shared.Rent(source.Length));
        try
        {
            source.CopyTo(types);
            uint total = 0;
            for (int i = 0; i < source.Length; i++)
                total += types[i];
            return total;
        }
        finally
        {
            if (rented != null)
                ArrayPool<uint>.Shared.Return(rented, clearArray: false);
        }
    }

    private static int SumWithCopies(List<int> path)
    {
        if (path.Count == 0)
            return 0;
        return path[0] + SumWithCopies(path.GetRange(1, path.Count - 1));
    }

    private static int SumWithOffset(List<int> path, int offset)
    {
        if (offset == path.Count)
            return 0;
        return path[offset] + SumWithOffset(path, offset + 1);
    }

    private static int SumSegment(List<int> values, int start, int count)
    {
        int total = 0;
        for (int i = 0; i < count; i++)
            total += values[start + i];
        return total;
    }
}
