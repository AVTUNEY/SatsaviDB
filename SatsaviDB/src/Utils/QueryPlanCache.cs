using System.Security.Cryptography;
using System.Text;

namespace SatsaviDB.Utils;

public sealed class QueryPlanCache : IDisposable
{
    private readonly Dictionary<string, CachedPlan> _cache;
    private readonly LinkedList<string> _lruOrder;
    private readonly int _maxSize;
    private readonly object _lock = new();
    private long _hits = 0;
    private long _misses = 0;

    private sealed class CachedPlan
    {
        public global::SatsaviDB.Vdbe.Vdbe Vdbe { get; set; } = null!;
        public LinkedListNode<string>? LruNode { get; set; }
        public int HitCount { get; set; }
        public long CreatedAt { get; set; }
    }

    public QueryPlanCache(int maxSize = 256)
    {
        _maxSize = maxSize < 2 ? 2 : maxSize;
        _cache = new Dictionary<string, CachedPlan>(_maxSize);
        _lruOrder = new LinkedList<string>();
    }

    public bool TryGetPlan(string normalizedSql, out global::SatsaviDB.Vdbe.Vdbe? vdbe)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(normalizedSql, out var cached))
            {
                if (cached.LruNode != null)
                {
                    _lruOrder.Remove(cached.LruNode);
                    cached.LruNode = _lruOrder.AddLast(normalizedSql);
                }
                cached.HitCount++;
                _hits++;
                vdbe = cached.Vdbe;
                return true;
            }
            _misses++;
            vdbe = null;
            return false;
        }
    }

    public void CachePlan(string normalizedSql, global::SatsaviDB.Vdbe.Vdbe vdbe)
    {
        lock (_lock)
        {
            if (_cache.Count >= _maxSize && !_cache.ContainsKey(normalizedSql))
            {
                var oldest = _lruOrder.First!.Value;
                _lruOrder.RemoveFirst();
                _cache.Remove(oldest);
            }

            if (_cache.TryGetValue(normalizedSql, out var existing))
            {
                existing.Vdbe = vdbe;
                existing.HitCount++;
            }
            else
            {
                var node = _lruOrder.AddLast(normalizedSql);
                _cache[normalizedSql] = new CachedPlan
                {
                    Vdbe = vdbe,
                    LruNode = node,
                    HitCount = 1,
                    CreatedAt = DateTime.UtcNow.Ticks
                };
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _cache.Clear();
            _lruOrder.Clear();
            _hits = 0;
            _misses = 0;
        }
    }

    public (long Hits, long Misses, double HitRate, int Size) GetStats()
    {
        lock (_lock)
        {
            long total = _hits + _misses;
            double hitRate = total > 0 ? (double)_hits / total : 0.0;
            return (_hits, _misses, hitRate, _cache.Count);
        }
    }

    public void Dispose()
    {
        Clear();
    }
}

public static class SqlNormalizer
{
    [ThreadStatic]
    private static StringBuilder? _normSb;

    public static string Normalize(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return sql;

        var sb = _normSb ??= new StringBuilder(256);
        sb.Clear();
        bool inString = false;
        bool inComment = false;
        char stringChar = '\0';
        int prevWasSpace = 0;

        for (int i = 0; i < sql.Length; i++)
        {
            char c = sql[i];

            if ((c == '\'' || c == '"') && !inComment)
            {
                if (!inString)
                {
                    inString = true;
                    stringChar = c;
                    sb.Append(c);
                }
                else if (c == stringChar)
                {
                    if (i + 1 < sql.Length && sql[i + 1] == stringChar)
                    {
                        sb.Append(c).Append(c);
                        i++;
                    }
                    else
                    {
                        inString = false;
                        sb.Append(c);
                    }
                }
                else
                {
                    sb.Append(c);
                }
                continue;
            }

            if (inString)
            {
                sb.Append(c);
                continue;
            }

            if (!inComment && c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                inComment = true;
                continue;
            }

            if (inComment && (c == '\n' || c == '\r'))
            {
                inComment = false;
                prevWasSpace = 1;
                continue;
            }

            if (inComment)
                continue;

            if (char.IsWhiteSpace(c))
            {
                if (prevWasSpace == 0 && sb.Length > 0)
                {
                    prevWasSpace = 1;
                }
                continue;
            }

            if (prevWasSpace > 0 && sb.Length > 0)
            {
                sb.Append(' ');
            }
            prevWasSpace = 0;

            sb.Append(char.ToLowerInvariant(c));
        }

        string result = sb.ToString().Trim();
        return result;
    }

    public static string ComputeSqlHash(string normalizedSql)
    {
        if (string.IsNullOrEmpty(normalizedSql))
            return "";

        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalizedSql));
        return BitConverter.ToString(hash, 0, 8).Replace("-", "");
    }
}
