using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace SatsaviDB.Utils.Memory;

public static class QueryResultCache
{
    private class CachedResult
    {
        public string QueryText { get; set; }
        public List<object[]> Rows { get; set; }
        public long LastUsed { get; set; }
        public int ColumnCount { get; set; }

        public CachedResult(string queryText, List<object[]> rows, int columnCount)
        {
            QueryText = queryText;
            Rows = rows;
            ColumnCount = columnCount;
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

    public static bool TryGetResult(string queryText, out List<object[]> rows, out int columnCount)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(queryText, out var cached))
            {
                cached.LastUsed = Interlocked.Increment(ref _accessCounter);
                _hits++;
                rows = cached.Rows;
                columnCount = cached.ColumnCount;
                return true;
            }
        }
        rows = null;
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
                // Evict least recently used entry
                var lru = _cache.Values.OrderBy(v => v.LastUsed).First();
                _cache.Remove(lru.QueryText);
            }
            
            _cache[queryText] = new CachedResult(queryText, rows, columnCount);
            _misses++;
        }
    }

    /// <summary>
    /// Invalidates all cached results (called on any write: INSERT, UPDATE, DELETE)
    /// </summary>
    public static void Invalidate()
    {
        lock (_lock)
        {
            if (_cache.Count > 0)
            {
                _cache.Clear();
            }
            _invalidations++;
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
            _hits = 0;
            _misses = 0;
            _invalidations = 0;
            _accessCounter = 0;
        }
    }
    
    public static bool IsLikelyDeterministic(string queryText)
    {
        if (string.IsNullOrEmpty(queryText))
            return false;

        var lower = queryText.ToLowerInvariant();
        
        var volatileFunctions = new[] {
            "current_timestamp", "current_date", "current_time",
            "now()", "date(", "datetime(", "time(",
            "random()", "randomblob(",
            "last_insert_rowid",
            "uuid", "guid"
        };

        foreach (var func in volatileFunctions)
        {
            if (lower.Contains(func))
                return false;
        }

        if (lower.TrimStart().StartsWith("insert ") ||
            lower.TrimStart().StartsWith("update ") ||
            lower.TrimStart().StartsWith("delete ") ||
            lower.TrimStart().StartsWith("create ") ||
            lower.TrimStart().StartsWith("drop ") ||
            lower.TrimStart().StartsWith("alter ") ||
            lower.TrimStart().StartsWith("pragma ") ||
            lower.TrimStart().StartsWith("vacuum") ||
            lower.TrimStart().StartsWith("analyze") ||
            lower.TrimStart().StartsWith("reindex"))
        {
            return false;
        }

        return lower.TrimStart().StartsWith("select ");
    }
}
