using System;
using System.Diagnostics;
using SatsaviDB.Utils;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class QueryPlanCacheTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    private readonly string _tempDir;

    public QueryPlanCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        _conn?.Dispose();
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void CacheIsPopulated_OnRepeatedQueries()
    {
        // Setup
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES(1, 'a'), (2, 'b'), (3, 'c')");

        var cache = GlobalConfig.Instance.QueryPlanCache;
        cache.Clear();

        // First query (misses cache)
        var result1 = DbHelper.Query(_conn, "SELECT * FROM t1 WHERE id = 1");
        var (h1, m1, _, s1) = cache.GetStats();
        Assert.Equal(0, h1);
        Assert.Equal(1, m1);
        Assert.Equal(1, s1);

        // Second identical query (hits cache)
        var result2 = DbHelper.Query(_conn, "SELECT * FROM t1 WHERE id = 1");
        var (h2, m2, _, s2) = cache.GetStats();
        Assert.Equal(1, h2);
        Assert.Equal(1, m2);
        Assert.Equal(1, s2);

        Assert.Equal(result1, result2);
    }

    [Fact]
    public void CacheIsClearedOnDdl()
    {
        // Setup
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES(1)");

        var cache = GlobalConfig.Instance.QueryPlanCache;
        cache.Clear();

        // Populate cache
        DbHelper.Query(_conn, "SELECT * FROM t1");
        var (h1, _, _, s1) = cache.GetStats();
        Assert.Equal(1, s1);

        // Execute DDL
        DbHelper.Exec(_conn, "ALTER TABLE t1 ADD COLUMN val TEXT");

        // Cache should be cleared
        var (h2, m2, _, s2) = cache.GetStats();
        Assert.Equal(0, s2);
    }

    [Fact]
    public void CachePerformance_MeasuresImprovement()
    {
        // Setup: Large table
        DbHelper.Exec(_conn, "CREATE TABLE perf_test(id INT PRIMARY KEY, name TEXT, value REAL)");
        for (int i = 1; i <= 1000; i++)
        {
            DbHelper.Exec(_conn, 
                $"INSERT INTO perf_test VALUES({i}, 'name_{i}', {i * 1.5})");
        }

        var cache = GlobalConfig.Instance.QueryPlanCache;
        cache.Clear();

        const string sql = "SELECT * FROM perf_test WHERE id > ? AND id < ?";
        const int iterations = 100;

        // Warm-up
        using (var cmd = _conn.CreateCommand(sql))
        {
            cmd.Parameters.Add(new SatsaviParameter { Value = 100 });
            cmd.Parameters.Add(new SatsaviParameter { Value = 200 });
            cmd.ExecuteReader();
        }

        // First run: Cache misses
        cache.Clear();
        var sw1 = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            using (var cmd = _conn.CreateCommand(sql))
            {
                cmd.Parameters.Add(new SatsaviParameter { Value = 100 + i });
                cmd.Parameters.Add(new SatsaviParameter { Value = 200 + i });
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) { _ = reader.GetInt64(0); }
                }
            }
        }
        sw1.Stop();

        // Second run: Cache hits
        var sw2 = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            using (var cmd = _conn.CreateCommand(sql))
            {
                cmd.Parameters.Add(new SatsaviParameter { Value = 100 + i });
                cmd.Parameters.Add(new SatsaviParameter { Value = 200 + i });
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) { _ = reader.GetInt64(0); }
                }
            }
        }
        sw2.Stop();

        var (hits, misses, hitRate, size) = cache.GetStats();

        // Verify cache was populated
        Assert.True(hits > 0, "Cache should have hits");
        Assert.True(hitRate > 0.8, $"Hit rate should be high, got {hitRate:P}");
        Assert.True(size > 0, "Cache should contain entries");

        // Performance: cached queries should be significantly faster
        // Expected: 35-50% improvement (1.35x - 2.0x speedup)
        double speedup = (double)sw1.ElapsedMilliseconds / sw2.ElapsedMilliseconds;
        Assert.True(speedup > 1.2, 
            $"Cached queries should be faster. Speedup: {speedup:F2}x, " +
            $"Uncached: {sw1.ElapsedMilliseconds}ms, Cached: {sw2.ElapsedMilliseconds}ms");
    }

    [Fact]
    public void SchemaNormalization_IgnoresWhitespace()
    {
        var sql1 = "SELECT * FROM t1 WHERE id = 1";
        var sql2 = "SELECT  *  FROM  t1  WHERE  id  =  1";
        var sql3 = "select * from t1 where id = 1";

        var norm1 = SqlNormalizer.Normalize(sql1);
        var norm2 = SqlNormalizer.Normalize(sql2);
        var norm3 = SqlNormalizer.Normalize(sql3);

        Assert.Equal(norm1, norm2);
        Assert.Equal(norm1, norm3);
    }

    [Fact]
    public void SchemaNormalization_PreservesStringLiterals()
    {
        var sql = "SELECT * FROM t1 WHERE name = 'foo  bar'";
        var norm = SqlNormalizer.Normalize(sql);
        Assert.Contains("'foo  bar'", norm);
    }

    [Fact]
    public void LruEviction_RemovesOldestEntry()
    {
        var cache = new QueryPlanCache(maxSize: 3);
        
        // Create 3 dummy Vdbe objects
        var vdbe1 = new global::SatsaviDB.Vdbe.Vdbe();
        var vdbe2 = new global::SatsaviDB.Vdbe.Vdbe();
        var vdbe3 = new global::SatsaviDB.Vdbe.Vdbe();
        var vdbe4 = new global::SatsaviDB.Vdbe.Vdbe();

        // Fill cache
        cache.CachePlan("sql1", vdbe1);
        cache.CachePlan("sql2", vdbe2);
        cache.CachePlan("sql3", vdbe3);
        var stats1 = cache.GetStats();
        Assert.Equal(3, stats1.Size);

        // Add one more (should evict oldest)
        cache.CachePlan("sql4", vdbe4);
        var stats2 = cache.GetStats();
        Assert.Equal(3, stats2.Size);

        // Oldest entry should be gone
        Assert.False(cache.TryGetPlan("sql1", out _), "LRU should have evicted oldest entry");
        Assert.True(cache.TryGetPlan("sql4", out _), "New entry should be in cache");

        cache.Dispose();
    }

    [Fact]
    public void CacheHitRate_ReflectsRepeatedQueries()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t2(id INT)");
        DbHelper.Exec(_conn, "INSERT INTO t2 VALUES(1)");

        var cache = GlobalConfig.Instance.QueryPlanCache;
        cache.Clear();

        // Execute same query 10 times
        for (int i = 0; i < 10; i++)
        {
            DbHelper.Query(_conn, "SELECT * FROM t2");
        }

        var (hits, misses, hitRate, _) = cache.GetStats();
        Assert.Equal(9, hits);
        Assert.Equal(1, misses);
        Assert.True(hitRate > 0.89, $"Hit rate should be ~90%, got {hitRate:P}");
    }
}
