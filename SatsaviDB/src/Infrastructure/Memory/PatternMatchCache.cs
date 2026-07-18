using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;

namespace SatsaviDB.Infrastructure.Memory;

internal static class PatternMatchCache
{
    private const int MaxCacheSize = 256;
    private static readonly object _lock = new object();

    private readonly struct CacheKey : IEquatable<CacheKey>
    {
        public readonly string Pattern;
        public readonly string Text;
        public readonly byte Type; // 0 = Like, 1 = Glob

        public CacheKey(string pattern, string text, byte type)
        {
            Pattern = pattern;
            Text = text;
            Type = type;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool Equals(CacheKey other) =>
            Type == other.Type &&
            string.Equals(Pattern, other.Pattern, StringComparison.Ordinal) &&
            string.Equals(Text, other.Text, StringComparison.Ordinal);

        public override bool Equals(object? obj) => obj is CacheKey k && Equals(k);
        public override int GetHashCode() => HashCode.Combine(Pattern, Text, Type);
    }

    private struct CacheValue
    {
        public bool Result;
        public long InsertOrder;
    }

    private static readonly Dictionary<CacheKey, CacheValue> _cache = new(MaxCacheSize + 1);
    private static long _insertCounter;
    private static int _hits;
    private static int _misses;

    public static bool TryGetLike(string pattern, string text, out bool result)
    {
        lock (_lock)
        {
            var key = new CacheKey(pattern, text, 0);
            if (_cache.TryGetValue(key, out var entry))
            {
                _hits++;
                entry.InsertOrder = ++_insertCounter;
                _cache[key] = entry;
                result = entry.Result;
                return true;
            }
        }
        result = false;
        return false;
    }

    public static void CacheLike(string pattern, string text, bool result)
    {
        lock (_lock)
        {
            if (_cache.Count >= MaxCacheSize) EvictOldest();
            _cache[new CacheKey(pattern, text, 0)] = new CacheValue { Result = result, InsertOrder = ++_insertCounter };
            _misses++;
        }
    }

    public static bool TryGetGlob(string pattern, string text, out bool result)
    {
        lock (_lock)
        {
            var key = new CacheKey(pattern, text, 1);
            if (_cache.TryGetValue(key, out var entry))
            {
                _hits++;
                entry.InsertOrder = ++_insertCounter;
                _cache[key] = entry;
                result = entry.Result;
                return true;
            }
        }
        result = false;
        return false;
    }

    public static void CacheGlob(string pattern, string text, bool result)
    {
        lock (_lock)
        {
            if (_cache.Count >= MaxCacheSize) EvictOldest();
            _cache[new CacheKey(pattern, text, 1)] = new CacheValue { Result = result, InsertOrder = ++_insertCounter };
            _misses++;
        }
    }

    private static void EvictOldest()
    {
        CacheKey oldestKey = default;
        long minOrder = long.MaxValue;
        bool found = false;
        foreach (var kvp in _cache)
        {
            if (kvp.Value.InsertOrder < minOrder)
            {
                oldestKey = kvp.Key;
                minOrder = kvp.Value.InsertOrder;
                found = true;
            }
        }
        if (found) _cache.Remove(oldestKey);
    }

    public static (int Hits, int Misses, int Size) GetStats()
    {
        lock (_lock) { return (_hits, _misses, _cache.Count); }
    }

    public static void Clear()
    {
        lock (_lock)
        {
            _cache.Clear();
            _hits = 0;
            _misses = 0;
            _insertCounter = 0;
        }
    }
}

