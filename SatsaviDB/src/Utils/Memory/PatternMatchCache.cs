using System;
using System.Collections.Generic;
using System.Threading;

namespace SatsaviDB.Utils.Memory;

public static class PatternMatchCache
{
    private const int MaxCacheSize = 256;
    private static readonly object _lock = new object();

    private enum PatternType : byte { Like, Glob }

    private class CacheEntry
    {
        public string Pattern { get; set; }
        public string Text { get; set; }
        public PatternType Type { get; set; }
        public bool Result { get; set; }
        public long LastUsed { get; set; }

        public CacheEntry(string pattern, string text, PatternType type, bool result)
        {
            Pattern = pattern;
            Text = text;
            Type = type;
            Result = result;
            LastUsed = Interlocked.Increment(ref _accessCounter);
        }
    }

    private static long _accessCounter = 0;
    private static readonly List<CacheEntry> _cache = new();
    private static int _hits = 0;
    private static int _misses = 0;

    public static bool TryGetLike(string pattern, string text, out bool result)
    {
        lock (_lock)
        {
            var entry = _cache.Find(e => e.Type == PatternType.Like && e.Pattern == pattern && e.Text == text);
            if (entry != null)
            {
                entry.LastUsed = Interlocked.Increment(ref _accessCounter);
                _hits++;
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
            if (_cache.Count >= MaxCacheSize)
            {
                // Evict oldest entry
                int minIdx = 0;
                long minUsed = _cache[0].LastUsed;
                for (int i = 1; i < _cache.Count; i++)
                {
                    if (_cache[i].LastUsed < minUsed)
                    {
                        minIdx = i;
                        minUsed = _cache[i].LastUsed;
                    }
                }
                _cache.RemoveAt(minIdx);
            }
            _cache.Add(new CacheEntry(pattern, text, PatternType.Like, result));
            _misses++;
        }
    }

    public static bool TryGetGlob(string pattern, string text, out bool result)
    {
        lock (_lock)
        {
            var entry = _cache.Find(e => e.Type == PatternType.Glob && e.Pattern == pattern && e.Text == text);
            if (entry != null)
            {
                entry.LastUsed = Interlocked.Increment(ref _accessCounter);
                _hits++;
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
            if (_cache.Count >= MaxCacheSize)
            {
                // Evict oldest entry
                int minIdx = 0;
                long minUsed = _cache[0].LastUsed;
                for (int i = 1; i < _cache.Count; i++)
                {
                    if (_cache[i].LastUsed < minUsed)
                    {
                        minIdx = i;
                        minUsed = _cache[i].LastUsed;
                    }
                }
                _cache.RemoveAt(minIdx);
            }
            _cache.Add(new CacheEntry(pattern, text, PatternType.Glob, result));
            _misses++;
        }
    }

    public static (int Hits, int Misses, int Size) GetStats()
    {
        lock (_lock)
        {
            return (_hits, _misses, _cache.Count);
        }
    }

    public static void Clear()
    {
        lock (_lock)
        {
            _cache.Clear();
            _hits = 0;
            _misses = 0;
            _accessCounter = 0;
        }
    }
}
