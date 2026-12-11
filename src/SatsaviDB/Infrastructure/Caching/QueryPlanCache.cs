using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SatsaviDB.Compiler;

namespace SatsaviDB.Infrastructure;

internal sealed class QueryPlanCache : IDisposable
{
    private readonly Dictionary<string, CachedPlan> _cache;
    private readonly LinkedList<string> _lruOrder;
    private readonly int _maxSize;
    private readonly object _lock = new();
    private long _hits = 0;
    private long _misses = 0;

    private sealed class CachedPlan
    {
        public global::SatsaviDB.Execution.Vdbe Vdbe { get; set; } = null!;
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

    public bool TryGetPlan(string normalizedSql, out global::SatsaviDB.Execution.Vdbe? vdbe)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(normalizedSql, out var cached))
            {
                if (cached.LruNode != null)
                {
                    _lruOrder.Remove(cached.LruNode);
                    _lruOrder.AddLast(cached.LruNode);
                }
                cached.HitCount++;
                _hits++;
                vdbe = cached.Vdbe.CloneTemplate();
                return true;
            }
            _misses++;
            vdbe = null;
            return false;
        }
    }

    internal bool TryRecordHit(string normalizedSql)
    {
        lock (_lock)
        {
            if (!_cache.TryGetValue(normalizedSql, out var cached))
                return false;

            if (cached.LruNode != null)
            {
                _lruOrder.Remove(cached.LruNode);
                _lruOrder.AddLast(cached.LruNode);
            }

            cached.HitCount++;
            _hits++;
            return true;
        }
    }

    // SatsaviConnection rejects overlapping operations, so its exact-SQL hot
    // cache can update the connection-owned LRU without taking the general
    // cache lock used by diagnostic/direct cache access.
    internal bool TryRecordHitForActiveConnection(string normalizedSql)
    {
        if (!_cache.TryGetValue(normalizedSql, out var cached))
            return false;

        if (cached.LruNode != null)
        {
            _lruOrder.Remove(cached.LruNode);
            _lruOrder.AddLast(cached.LruNode);
        }

        cached.HitCount++;
        _hits++;
        return true;
    }

    public void CachePlan(string normalizedSql, global::SatsaviDB.Execution.Vdbe vdbe)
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
                existing.Vdbe = vdbe.CloneTemplate();
                existing.HitCount++;
            }
            else
            {
                var node = _lruOrder.AddLast(normalizedSql);
                _cache[normalizedSql] = new CachedPlan
                {
                    Vdbe = vdbe.CloneTemplate(),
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

internal static class SqlNormalizer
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

            if (c is ':' or '@' or '$' or '#')
            {
                sb.Append(c);
                while (i + 1 < sql.Length && IsVariableNameChar(sql[i + 1]))
                    sb.Append(sql[++i]);
                continue;
            }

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

    private static bool IsVariableNameChar(char c) =>
        char.IsLetterOrDigit(c) || c == '_' || c == ':';

    public static string NormalizeWithParams(
        string sql,
        out List<object?>? extractedLiterals,
        out int explicitParamCount)
    {
        if (string.IsNullOrWhiteSpace(sql))
        {
            extractedLiterals = null;
            explicitParamCount = 0;
            return sql;
        }

        var sb = _normSb ??= new StringBuilder(sql.Length + 16);
        sb.Clear();

        List<object?>? literals = null;
        int explicitCount = 0;
        bool skipLiteralExtraction = false;   // true for DDL, PRAGMA, and similar
        bool firstToken = true;
        bool skipNextLiteral = false;
        TokenType prevType = TokenType.Eof;

        var tok = new Tokenizer(sql);
        while (true)
        {
            var t = tok.Next();
            if (t.Type is TokenType.Eof or TokenType.Semi)
                break;

            if (firstToken)
            {
                firstToken = false;
                skipLiteralExtraction = t.Type is TokenType.Pragma
                                              or TokenType.Create
                                              or TokenType.Drop
                                              or TokenType.Alter
                                              or TokenType.Attach
                                              or TokenType.Detach
                                              or TokenType.Vacuum
                                              or TokenType.Analyze
                                              or TokenType.Reindex;
            }

            if (sb.Length > 0)
            {
                bool noSpaceBefore = t.Type is TokenType.Comma or TokenType.RParen
                                              or TokenType.Dot or TokenType.Semi;
                bool noSpaceAfterPrev = prevType is TokenType.LParen or TokenType.Dot;
                if (!noSpaceBefore && !noSpaceAfterPrev)
                    sb.Append(' ');
            }

            bool isLiteral = t.Type is TokenType.String or TokenType.Integer
                                    or TokenType.Float  or TokenType.Null
                                    or TokenType.Blob;

            if (isLiteral && !skipLiteralExtraction && !skipNextLiteral)
            {
                sb.Append('?');
                object? value = t.Type switch
                {
                    TokenType.Integer => ParseInt64Literal(t.Value),
                    TokenType.Float   => ParseDoubleLiteral(t.Value),
                    TokenType.String  => t.Value,          // Tokenizer already unescapes
                    TokenType.Null    => null,
                    TokenType.Blob    => ParseBlobLiteral(t.Value),
                    _                 => null
                };
                (literals ??= new List<object?>()).Add(value);
                prevType = TokenType.Variable;
            }
            else if (isLiteral && skipNextLiteral)
            {
                AppendLiteralToken(sb, t);
                prevType = t.Type;
            }
            else if (t.Type == TokenType.Variable)
            {
                sb.Append('?');
                explicitCount++;
                prevType = TokenType.Variable;
            }
            else
            {
                sb.Append(t.Value.ToLowerInvariant());
                prevType = t.Type;
            }

            skipNextLiteral = t.Type is TokenType.Limit or TokenType.Offset or TokenType.Like or TokenType.Glob or TokenType.Is
                || (skipNextLiteral && t.Type is TokenType.Minus or TokenType.Not);
        }

        extractedLiterals = literals;
        explicitParamCount = explicitCount;
        return sb.ToString().Trim();
    }

    private static void AppendLiteralToken(StringBuilder sb, Token t)
    {
        if (t.Type == TokenType.String)
        {
            sb.Append('\'');
            sb.Append((t.Value ?? string.Empty).Replace("'", "''"));
            sb.Append('\'');
        }
        else if (t.Type == TokenType.Blob)
        {
            sb.Append("x'");
            sb.Append(t.Value ?? string.Empty);
            sb.Append('\'');
        }
        else
        {
            sb.Append((t.Value ?? string.Empty).ToLowerInvariant());
        }
    }

    private static object? ParseInt64Literal(string text)
    {
        ReadOnlySpan<char> span = text;
        if (span.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            if (long.TryParse(span[2..], NumberStyles.HexNumber, null, out long hex))
                return hex;
        }
        if (long.TryParse(span, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n))
            return n;
        if (double.TryParse(span, NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
            return d;
        return text;
    }

    private static double ParseDoubleLiteral(string text) =>
        double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out double d)
            ? d : 0.0;

    private static byte[] ParseBlobLiteral(string hexText)
    {
        if (string.IsNullOrEmpty(hexText))
            return [];
        int byteCount = hexText.Length / 2;
        var bytes = new byte[byteCount];
        for (int i = 0; i < byteCount; i++)
            bytes[i] = Convert.ToByte(hexText.Substring(i * 2, 2), 16);
        return bytes;
    }
}
