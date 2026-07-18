using System.Text;
using BenchmarkDotNet.Attributes;
using SatsaviDB.Infrastructure.Caching;

namespace SatsaviDB.Benchmarks;

public enum Utf8CacheWorkload
{
    Unique,
    Repeated,
}

[MemoryDiagnoser]
[ThreadingDiagnoser]
public class Utf8ConversionCacheBenchmarks
{
    private const int OperationCount = 1_024;
    private byte[][] _values = null!;

    [Params(Utf8CacheWorkload.Unique, Utf8CacheWorkload.Repeated)]
    public Utf8CacheWorkload Workload { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _values = new byte[OperationCount][];
        for (int i = 0; i < _values.Length; i++)
        {
            string value = Workload == Utf8CacheWorkload.Unique
                ? $"row-value-{i:D4}"
                : $"category-{i & 7}";
            _values[i] = Encoding.UTF8.GetBytes(value);
        }
    }

    [Benchmark(Baseline = true, OperationsPerInvoke = OperationCount)]
    public int Original()
    {
        var cache = new OriginalUtf8ConversionCache(128);
        int totalLength = 0;
        foreach (byte[] value in _values)
            totalLength += cache.GetOrCreate(value, 0, value.Length).Length;
        return totalLength;
    }

    [Benchmark(OperationsPerInvoke = OperationCount)]
    public int Optimized()
    {
        var cache = new Utf8ConversionCache(128);
        int totalLength = 0;
        foreach (byte[] value in _values)
            totalLength += cache.GetOrCreate(value, 0, value.Length).Length;
        return totalLength;
    }

    // Kept in the benchmark project so the baseline remains available after
    // the production implementation changes.
    private sealed class OriginalUtf8ConversionCache
    {
        private readonly record struct Entry(byte[] KeyBytes, string Value);

        private readonly LinkedList<Entry> _lru = new();
        private readonly Dictionary<int, LinkedListNode<Entry>> _cache;
        private readonly int _capacity;

        internal OriginalUtf8ConversionCache(int capacity)
        {
            _capacity = capacity;
            _cache = new Dictionary<int, LinkedListNode<Entry>>(capacity);
        }

        internal string GetOrCreate(byte[] bytes, int offset, int length)
        {
            int key = GetKey(bytes, offset, length);
            if (_cache.TryGetValue(key, out var node) &&
                node.Value.KeyBytes.Length == length &&
                bytes.AsSpan(offset, length).SequenceEqual(node.Value.KeyBytes))
            {
                _lru.Remove(node);
                _lru.AddFirst(node);
                return node.Value.Value;
            }

            string value = Encoding.UTF8.GetString(bytes, offset, length);
            byte[] keyBytes = bytes.AsSpan(offset, length).ToArray();
            var newNode = _lru.AddFirst(new Entry(keyBytes, value));
            _cache[key] = newNode;
            if (_cache.Count > _capacity)
            {
                var last = _lru.Last!;
                _lru.RemoveLast();
                _cache.Remove(GetKey(last.Value.KeyBytes, 0,
                    last.Value.KeyBytes.Length));
            }
            return value;
        }

        private static int GetKey(byte[] bytes, int offset, int length)
        {
            unchecked
            {
                int hash = 17;
                for (int i = offset, end = offset + length; i < end; i++)
                    hash = hash * 31 + bytes[i];
                return hash;
            }
        }
    }
}
