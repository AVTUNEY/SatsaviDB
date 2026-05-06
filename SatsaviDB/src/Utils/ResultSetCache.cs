using System.Text;

namespace SatsaviDB.Utils;

public sealed class ResultSetCache : IDisposable
{
    private sealed class CachedResult
    {
        public required List<object[]> Rows { get; set; }
        public string[]? ColumnNames { get; set; }
        public DateTime CachedAt { get; set; }
        public int ColumnCount { get; set; }
        public LinkedListNode<string>? LruNode { get; set; }
        public long HitCount { get; set; }
    }

    private readonly Dictionary<string, CachedResult> _cache;
    private readonly LinkedList<string> _lruOrder;
    private readonly int _maxSize;
    private readonly object _lock = new();
    private long _hits = 0;
    private long _misses = 0;

    public ResultSetCache(int maxSize = 128)
    {
        _maxSize = maxSize < 2 ? 2 : maxSize;
        _cache = new Dictionary<string, CachedResult>(_maxSize);
        _lruOrder = new LinkedList<string>();
    }

    public bool TryGetResult(
        string normalizedSql,
        SatsaviParameter[]? parameters,
        out List<object[]>? rows,
        out string[]? columnNames,
        out int columnCount)
    {
        lock (_lock)
        {
            string key = GetCacheKey(normalizedSql, parameters);

            if (_cache.TryGetValue(key, out var cached))
            {
                if (cached.LruNode != null)
                {
                    _lruOrder.Remove(cached.LruNode);
                    cached.LruNode = _lruOrder.AddLast(key);
                }

                cached.HitCount++;
                _hits++;

                rows = new List<object[]>(cached.Rows);
                columnNames = cached.ColumnNames;
                columnCount = cached.ColumnCount;
                return true;
            }

            _misses++;
            rows = null;
            columnNames = null;
            columnCount = 0;
            return false;
        }
    }
    public void CacheResult(
        string normalizedSql,
        SatsaviParameter[]? parameters,
        List<object[]> rows,
        string[]? columnNames,
        int columnCount)
    {
        lock (_lock)
        {
            if (rows.Count > 100_000)
                return;

            string key = GetCacheKey(normalizedSql, parameters);

            if (_cache.Count >= _maxSize && !_cache.ContainsKey(key))
            {
                var oldest = _lruOrder.First!.Value;
                _lruOrder.RemoveFirst();
                _cache.Remove(oldest);
            }

            if (_cache.TryGetValue(key, out var existing))
            {
                existing.Rows = rows;
                existing.ColumnNames = columnNames;
                existing.ColumnCount = columnCount;
                existing.CachedAt = DateTime.UtcNow;
            }
            else
            {
                var node = _lruOrder.AddLast(key);
                _cache[key] = new CachedResult
                {
                    Rows = rows,
                    ColumnNames = columnNames,
                    ColumnCount = columnCount,
                    CachedAt = DateTime.UtcNow,
                    LruNode = node,
                    HitCount = 0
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

    private static string GetCacheKey(string normalizedSql, SatsaviParameter[]? parameters)
    {
        string paramHash = HashParameters(parameters);
        return $"{normalizedSql}:{paramHash}";
    }

    [ThreadStatic]
    private static StringBuilder? _hashParamSb;

    private static string HashParameters(SatsaviParameter[]? parameters)
    {
        if (parameters == null || parameters.Length == 0)
            return "noparams";

        var sb = _hashParamSb ??= new StringBuilder(128);
        sb.Clear();
        foreach (var param in parameters)
        {
            if (param.Value == null)
            {
                sb.Append("null|");
            }
            else
            {
                sb.Append(param.Value.GetType().Name);
                sb.Append(':');
                Span<char> hashBuf = stackalloc char[16];
                param.Value.GetHashCode().TryFormat(hashBuf, out int hashLen);
                sb.Append(hashBuf[..hashLen]);
                sb.Append('|');
            }
        }

        return sb.ToString();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _cache.Clear();
            _lruOrder.Clear();
        }
    }
}

public sealed class SatsaviParameterHasher
{
    [ThreadStatic]
    private static StringBuilder? _hashSb;

    public static string HashParameters(params object?[] values)
    {
        if (values == null || values.Length == 0)
            return "noparams";

        var sb = _hashSb ??= new StringBuilder(128);
        sb.Clear();
        foreach (var value in values)
        {
            if (value == null)
            {
                sb.Append("null|");
            }
            else
            {
                sb.Append(value.GetType().Name);
                sb.Append(':');
                Span<char> hashBuf = stackalloc char[16];
                value.GetHashCode().TryFormat(hashBuf, out int hashLen);
                sb.Append(hashBuf[..hashLen]);
                sb.Append('|');
            }
        }

        return sb.ToString();
    }
}
