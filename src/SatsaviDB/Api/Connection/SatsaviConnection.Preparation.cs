using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    internal SatsaviStatement Prepare(string sql)
    {
        EnsureOpen();
        ResourceLimits.Validate();
        ArgumentNullException.ThrowIfNull(sql);
        if (sql.Length > ResourceLimits.MaxSqlLength)
            throw new SatsaviException(
                $"SQL text exceeds the maximum length of {ResourceLimits.MaxSqlLength} characters.",
                ResultCode.TooBig);

        if (EnableQueryPlanCache && Schema.TriggerNewRow == null &&
            Schema.TriggerOldRow == null && !IsMutationSql(sql))
            return PrepareWithPlanCache(sql);

        return CompileStatement(sql, sql);
    }

    private SatsaviStatement PrepareWithPlanCache(string sql)
    {
        string normalized;
        string cacheKey;
        List<object?>? extractedLiterals;
        int explicitCount;
        bool exactSelectCacheable = IsSelectLikeSql(sql);
        if (exactSelectCacheable &&
            TryGetLastExactSelectCacheKey(sql, out normalized, out var cachedExactKey))
        {
            extractedLiterals = null;
            explicitCount = 0;
            cacheKey = BuildPlanCacheKey(normalized);
            if (!string.Equals(cacheKey, cachedExactKey, StringComparison.Ordinal))
                ClearLastExactSelectCache();
        }
        else if (!Schema.HasTriggers && CanExtractInsertLiterals(sql))
        {
            normalized = SqlNormalizer.NormalizeWithParams(
                sql, out extractedLiterals, out explicitCount);
            cacheKey = BuildPlanCacheKey(normalized);
        }
        else
        {
            normalized = SqlNormalizer.Normalize(sql);
            extractedLiterals = null;
            explicitCount = 0;
            cacheKey = BuildPlanCacheKey(normalized);
        }

        SatsaviStatement? statement = null;
        if (exactSelectCacheable && extractedLiterals == null &&
            TryGetLastExactSelectTemplate(sql, out var lastExactTemplate))
        {
            bool cacheHit = Volatile.Read(ref _activeOperation) != 0
                ? _queryPlanCache.TryRecordHitForActiveConnection(cacheKey)
                : _queryPlanCache.TryRecordHit(cacheKey);
            if (cacheHit)
                statement = RentCachedStatement(lastExactTemplate!.CloneTemplate());
            else
                ClearLastExactSelectCache();
        }

        if (statement == null && _queryPlanCache.TryGetPlan(cacheKey, out var cachedVdbe))
        {
            if (exactSelectCacheable && extractedLiterals == null)
                StoreLastExactSelectCacheEntry(sql, normalized, cacheKey, cachedVdbe!);
            statement = RentCachedStatement(cachedVdbe!);
        }
        else if (statement == null)
        {
            statement = CompileStatement(normalized, sql);
            _queryPlanCache.CachePlan(cacheKey, statement.Vdbe);
            if (exactSelectCacheable && extractedLiterals == null)
                StoreLastExactSelectCacheEntry(sql, normalized, cacheKey, statement.Vdbe);
        }

        if (extractedLiterals != null)
        {
            for (int i = 0; i < extractedLiterals.Count; i++)
                statement.BindLiteralValue(explicitCount + i + 1, extractedLiterals[i]);
        }
        return statement;
    }

    private SatsaviStatement CompileStatement(string sqlToCompile, string originalSql, bool resolveNames = true)
    {
        var statement = SqlCompilationPipeline.Compile(
            sqlToCompile,
            originalSql,
            Schema,
            _stringPool,
            ResourceLimits,
            CaseSensitiveLike,
            resolveNames);
        statement.Vdbe.Btree = _btree;
        statement.Vdbe.Db = this;
        return statement;
    }

    internal SatsaviStatement GetOrPrepareSubquery(string sql)
    {
        EnsureOpen();
        return CompileStatement(sql, sql, resolveNames: false);
    }

    internal long PlanGeneration { get; private set; }

    internal void ClearQueryPlanCache()
    {
        _queryPlanCache.Clear();
        ClearLastExactSelectCache();
        PlanGeneration++;
    }

    private SatsaviStatement RentCachedStatement(Vdbe cachedVdbe)
    {
        cachedVdbe.Btree = _btree;
        cachedVdbe.Db = this;
        cachedVdbe.Pc = 0;
        cachedVdbe.Rc = 0;
        cachedVdbe.NChange = 0;
        cachedVdbe.EVdbeState = VdbeState.Init;
        cachedVdbe.ZErrMsg = null;
        return StatementPool.Rent(cachedVdbe);
    }

    private string GetSchemaKey()
    {
        if (_cachedSchemaKey != null && _cachedSchemaVersion == Schema.SchemaVersion)
            return _cachedSchemaKey;
        var names = new List<string>();
        foreach (var table in Schema.Tables)
            names.Add(table.Name);
        if (names.Count == 0)
        {
            _cachedSchemaKey = string.Empty;
            _cachedSchemaVersion = Schema.SchemaVersion;
            return string.Empty;
        }
        names.Sort(StringComparer.Ordinal);
        _cachedSchemaKey = string.Join(",", names);
        _cachedSchemaVersion = Schema.SchemaVersion;
        return _cachedSchemaKey;
    }

    internal void InvalidateSchemaKey() => _cachedSchemaKey = null;

    private string BuildPlanCacheKey(string normalizedSql)
    {
        string schemaKey = GetSchemaKey();
        return $"{schemaKey}:stats={Schema.StatisticsVersion}:like={(CaseSensitiveLike ? 1 : 0)}:{normalizedSql}";
    }

    private bool TryGetLastExactSelectCacheKey(
        string sql, out string normalizedSql, out string cacheKey)
    {
        if (_lastExactSelectSql != null &&
            string.Equals(_lastExactSelectSql, sql, StringComparison.Ordinal) &&
            _lastExactSelectSchemaVersion == Schema.SchemaVersion &&
            _lastExactSelectStatisticsVersion == Schema.StatisticsVersion &&
            _lastExactSelectCaseSensitiveLike == CaseSensitiveLike &&
            _lastExactSelectNormalizedSql != null &&
            _lastExactSelectCacheKey != null)
        {
            normalizedSql = _lastExactSelectNormalizedSql;
            cacheKey = _lastExactSelectCacheKey;
            return true;
        }
        normalizedSql = string.Empty;
        cacheKey = string.Empty;
        return false;
    }

    private bool TryGetLastExactSelectTemplate(string sql, out Vdbe? template)
    {
        template = null;
        if (TryGetLastExactSelectCacheKey(sql, out _, out _) &&
            _lastExactSelectTemplate != null)
        {
            template = _lastExactSelectTemplate;
            return true;
        }
        return false;
    }

    private void StoreLastExactSelectCacheEntry(
        string sql, string normalizedSql, string cacheKey, Vdbe templateSource)
    {
        _lastExactSelectSql = sql;
        _lastExactSelectNormalizedSql = normalizedSql;
        _lastExactSelectCacheKey = cacheKey;
        _lastExactSelectTemplate = templateSource.CloneTemplate();
        _lastExactSelectSchemaVersion = Schema.SchemaVersion;
        _lastExactSelectStatisticsVersion = Schema.StatisticsVersion;
        _lastExactSelectCaseSensitiveLike = CaseSensitiveLike;
    }

    private void ClearLastExactSelectCache()
    {
        _lastExactSelectSql = null;
        _lastExactSelectNormalizedSql = null;
        _lastExactSelectCacheKey = null;
        _lastExactSelectTemplate = null;
        _lastExactSelectSchemaVersion = -1;
        _lastExactSelectStatisticsVersion = -1;
        _lastExactSelectCaseSensitiveLike = false;
    }

    private static bool IsMutationSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;
        var trimmed = sql.AsSpan().TrimStart();
        return trimmed.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("REPLACE", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSelectLikeSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return false;
        var trimmed = sql.AsSpan().TrimStart();
        return trimmed.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("WITH", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CanExtractInsertLiterals(string sql)
    {
        var tokenizer = new Tokenizer(sql);
        var first = tokenizer.Next();
        if (first.Type is not (TokenType.Insert or TokenType.Replace))
            return false;
        while (true)
        {
            var token = tokenizer.Next();
            if (token.Type is TokenType.Eof or TokenType.Semi)
                return true;
            if (token.Type is TokenType.Select or TokenType.With)
                return false;
            if (string.Equals(token.Value, "RAISE", StringComparison.OrdinalIgnoreCase))
                return false;
        }
    }
}
