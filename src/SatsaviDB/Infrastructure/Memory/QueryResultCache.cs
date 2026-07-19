using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace SatsaviDB.Infrastructure.Memory;

internal static class QueryResultCache
{
    private class CachedResult
    {
        public string QueryText { get; set; }
        public List<object[]> Rows { get; set; }
        public long LastUsed { get; set; }
        public int ColumnCount { get; set; }
        public long Generation { get; set; }

        public CachedResult(string queryText, List<object[]> rows, int columnCount,
            long generation)
        {
            QueryText = queryText;
            Rows = rows;
            ColumnCount = columnCount;
            Generation = generation;
            LastUsed = Interlocked.Increment(ref _accessCounter);
        }
    }

    private const int MaxCacheSize = 64;
    private const int MaxRowsPerQuery = 10000;
    private static readonly object _lock = new object();

    private static long _accessCounter = 0;
    private static readonly Dictionary<string, CachedResult> _cache = new();
    private static int _hits = 0;
    private static int _misses = 0;
    private static int _invalidations = 0;
    private static int _cacheCount;
    private static long _generation;

    private static readonly string[] s_volatileFunctions = new[]
    {
        "current_timestamp", "current_date", "current_time",
        "now()", "date(", "datetime(", "time(",
        "random()", "randomblob(",
        "last_insert_rowid",
        "uuid", "guid"
    };

    public static bool TryGetResult(string queryText, out List<object[]> rows, out int columnCount)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(queryText, out var cached))
            {
                if (cached.Generation != Volatile.Read(ref _generation))
                {
                    _cache.Remove(queryText);
                    Volatile.Write(ref _cacheCount, _cache.Count);
                    rows = null!;
                    columnCount = 0;
                    return false;
                }
                cached.LastUsed = Interlocked.Increment(ref _accessCounter);
                _hits++;
                rows = cached.Rows;
                columnCount = cached.ColumnCount;
                return true;
            }
        }
        rows = null!;
        columnCount = 0;
        return false;
    }

    public static void CacheResult(string queryText, List<object[]> rows, int columnCount)
    {
        if (rows == null || rows.Count > MaxRowsPerQuery)
            return;

        lock (_lock)
        {
            if (_cache.Count >= MaxCacheSize)
            {
                // Manual O(n) LRU eviction — avoids LINQ allocation in hot path
                string? lruKey = null;
                long lruTime = long.MaxValue;
                foreach (var kv in _cache)
                {
                    if (kv.Value.LastUsed < lruTime)
                    {
                        lruTime = kv.Value.LastUsed;
                        lruKey = kv.Key;
                    }
                }
                if (lruKey != null) _cache.Remove(lruKey);
            }

            _cache[queryText] = new CachedResult(
                queryText, rows, columnCount, Volatile.Read(ref _generation));
            Volatile.Write(ref _cacheCount, _cache.Count);
            _misses++;
        }
    }




    public static void Invalidate()
    {
        Interlocked.Increment(ref _generation);
        Interlocked.Increment(ref _invalidations);
        if (Volatile.Read(ref _cacheCount) == 0)
            return;

        lock (_lock)
        {
            if (_cache.Count > 0)
            {
                _cache.Clear();
            }
            Volatile.Write(ref _cacheCount, 0);
        }
    }

    public static (int Hits, int Misses, int Invalidations, int Size) GetStats()
    {
        lock (_lock)
        {
            return (_hits, _misses, _invalidations, _cache.Count);
        }
    }

    public static void Clear()
    {
        lock (_lock)
        {
            _cache.Clear();
            Volatile.Write(ref _cacheCount, 0);
            _hits = 0;
            _misses = 0;
            _invalidations = 0;
            _accessCounter = 0;
            _generation = 0;
        }
    }

    public static bool IsLikelyDeterministic(string queryText)
    {
        if (string.IsNullOrEmpty(queryText))
            return false;

        foreach (var func in s_volatileFunctions)
        {
            if (queryText.Contains(func, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        var trimmed = queryText.AsSpan().TrimStart();
        if (trimmed.StartsWith("insert ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("update ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("delete ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("create ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("drop ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("alter ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("pragma ", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("vacuum", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("analyze", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("reindex", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return trimmed.StartsWith("select ", StringComparison.OrdinalIgnoreCase);
    }
}
