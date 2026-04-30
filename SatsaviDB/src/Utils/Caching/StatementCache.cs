using System;
using System.Collections.Generic;
using SatsaviDB.Compiler;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Utils.Caching
{
    public sealed class StatementCache
    {
        private readonly Dictionary<string, CachedStatement> _cache;
        private readonly int _capacity;
        private string? _lruKey;

        public struct CachedStatement
        {
            public SatsaviStatement Statement;
            public long LastAccessTicks;
        }

        public StatementCache(int capacity = 32)
        {
            _capacity = Math.Max(8, capacity);
            _cache = new(StringComparer.Ordinal);
        }

        public bool TryGet(string sql, out SatsaviStatement stmt)
        {
            if (_cache.TryGetValue(sql, out var cached))
            {
                cached.LastAccessTicks = Environment.TickCount64;
                _cache[sql] = cached;
                stmt = cached.Statement;
                return true;
            }
            stmt = null!;
            return false;
        }
        
        public void Add(string sql, SatsaviStatement stmt)
        {
            if (sql == null || sql.Length == 0) return;

            if (_cache.Count >= _capacity)
                EvictLRU();

            _cache[sql] = new CachedStatement
            {
                Statement = stmt,
                LastAccessTicks = Environment.TickCount64
            };
        }

        private void EvictLRU()
        {
            if (_cache.Count == 0) return;
            
            string? lruKey = null;
            long oldestTicks = long.MaxValue;

            foreach (var kvp in _cache)
            {
                if (kvp.Value.LastAccessTicks < oldestTicks)
                {
                    oldestTicks = kvp.Value.LastAccessTicks;
                    lruKey = kvp.Key;
                }
            }

            if (lruKey != null && _cache.Remove(lruKey, out var evicted))
                evicted.Statement.Dispose();
        }

        public void Clear()
        {
            foreach (var stmt in _cache.Values)
                stmt.Statement.Dispose();
            _cache.Clear();
        }
    }
}
