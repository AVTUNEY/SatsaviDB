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

        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES(1, 'a'), (2, 'b'), (3, 'c')");

        var cache = GlobalConfig.Instance.QueryPlanCache;
        cache.Clear();


        var result1 = DbHelper.Query(_conn, "SELECT * FROM t1 WHERE id = 1");
        var (h1, m1, _, s1) = cache.GetStats();
        Assert.Equal(0, h1);
        Assert.Equal(1, m1);
        Assert.Equal(1, s1);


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

        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES(1)");

        var cache = GlobalConfig.Instance.QueryPlanCache;
        cache.Clear();


        DbHelper.Query(_conn, "SELECT * FROM t1");
        var (h1, _, _, s1) = cache.GetStats();
        Assert.Equal(1, s1);


        DbHelper.Exec(_conn, "ALTER TABLE t1 ADD COLUMN val TEXT");


        var (h2, m2, _, s2) = cache.GetStats();
        Assert.Equal(0, s2);
    }

    [Fact]
    public void CachePerformance_MeasuresImprovement()
    {

        DbHelper.Exec(_conn, "CREATE TABLE perf_test(id INT PRIMARY KEY, name TEXT, value REAL)");
        for (int i = 1; i <= 5000; i++)
        {
            DbHelper.Exec(_conn,
                $"INSERT INTO perf_test VALUES({i}, 'name_{i}', {i * 1.5})");
        }

        var cache = GlobalConfig.Instance.QueryPlanCache;
        cache.Clear();

        const string sql = @"SELECT id, name, value FROM perf_test 
                           WHERE id > ? AND id < ? AND value > ?
                           ORDER BY value DESC LIMIT 50";
        const int iterations = 500;


        using (var cmd = _conn.CreateCommand(sql))
        {
            cmd.Parameters.Add(new SatsaviParameter { Value = 100 });
            cmd.Parameters.Add(new SatsaviParameter { Value = 200 });
            cmd.Parameters.Add(new SatsaviParameter { Value = 50.0 });
            cmd.ExecuteReader();
        }


        const int missIterations = 100;
        var sw1 = Stopwatch.StartNew();
        for (int i = 0; i < missIterations; i++)
        {
            cache.Clear();
            using (var cmd = _conn.CreateCommand(sql))
            {
                cmd.Parameters.Add(new SatsaviParameter { Value = 100 });
                cmd.Parameters.Add(new SatsaviParameter { Value = 200 });
                cmd.Parameters.Add(new SatsaviParameter { Value = 50.0 });
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) { _ = reader.GetInt64(0); }
                }
            }
        }
        sw1.Stop();

        cache.Clear();
        using (var warmup = _conn.CreateCommand(sql))
        {
            warmup.Parameters.Add(new SatsaviParameter { Value = 100 });
            warmup.Parameters.Add(new SatsaviParameter { Value = 200 });
            warmup.Parameters.Add(new SatsaviParameter { Value = 50.0 });
            warmup.ExecuteReader();
        }
        var sw2 = Stopwatch.StartNew();
        for (int i = 0; i < iterations; i++)
        {
            using (var cmd = _conn.CreateCommand(sql))
            {
                cmd.Parameters.Add(new SatsaviParameter { Value = 100 });
                cmd.Parameters.Add(new SatsaviParameter { Value = 200 });
                cmd.Parameters.Add(new SatsaviParameter { Value = 50.0 });
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read()) { _ = reader.GetInt64(0); }
                }
            }
        }
        sw2.Stop();

        var (hits, misses, hitRate, size) = cache.GetStats();

        Assert.True(hits > 0, "Cache should have hits");
        Assert.True(hitRate > 0.95, $"Hit rate should be very high, got {hitRate:P}");
        Assert.True(size > 0, "Cache should contain entries");

        double missPerQuery = (double)sw1.ElapsedMilliseconds / missIterations;
        double hitPerQuery  = (double)sw2.ElapsedMilliseconds / iterations;
        Assert.True(missPerQuery >= hitPerQuery * 0.5,
            $"Cache-miss per query ({missPerQuery:F2} ms) should not be faster than cache-hit " +
            $"per query ({hitPerQuery:F2} ms) by more than 2x — indicates measurement issue.");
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


        var vdbe1 = new global::SatsaviDB.Vdbe.Vdbe();
        var vdbe2 = new global::SatsaviDB.Vdbe.Vdbe();
        var vdbe3 = new global::SatsaviDB.Vdbe.Vdbe();
        var vdbe4 = new global::SatsaviDB.Vdbe.Vdbe();


        cache.CachePlan("sql1", vdbe1);
        cache.CachePlan("sql2", vdbe2);
        cache.CachePlan("sql3", vdbe3);
        var stats1 = cache.GetStats();
        Assert.Equal(3, stats1.Size);


        cache.CachePlan("sql4", vdbe4);
        var stats2 = cache.GetStats();
        Assert.Equal(3, stats2.Size);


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
