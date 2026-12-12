using System;
using SatsaviDB.Infrastructure;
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
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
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

        var cache = _conn.QueryPlanCache;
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

        var cache = _conn.QueryPlanCache;
        cache.Clear();


        DbHelper.Query(_conn, "SELECT * FROM t1");
        var (h1, _, _, s1) = cache.GetStats();
        Assert.Equal(1, s1);


        DbHelper.Exec(_conn, "ALTER TABLE t1 ADD COLUMN val TEXT");


        var (h2, m2, _, s2) = cache.GetStats();
        Assert.Equal(0, s2);
    }

    [Fact]
    public void CacheIsPreservedOnDml_AndCachedPlanReadsFreshRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE dml_cache(id INT PRIMARY KEY, value TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO dml_cache VALUES(1, 'before')");

        var cache = _conn.QueryPlanCache;
        cache.Clear();
        var before = DbHelper.Query(
            _conn, "SELECT id, value FROM dml_cache ORDER BY id");
        Assert.Single(before);
        Assert.Equal(["1", "before"], before[0]);
        Assert.Equal(1, cache.GetStats().Size);

        DbHelper.Exec(_conn, "INSERT INTO dml_cache VALUES(2, 'after')");

        Assert.Equal(1, cache.GetStats().Size);
        var after = DbHelper.Query(
            _conn, "SELECT id, value FROM dml_cache ORDER BY id");
        Assert.Equal(2, after.Count);
        Assert.Equal(["1", "before"], after[0]);
        Assert.Equal(["2", "after"], after[1]);
        Assert.Equal(1, cache.GetStats().Hits);
    }

    [Fact]
    public void CacheKey_KeepsSpellingAndWhitespace_BecauseResultNamesDependOnThem()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY)");
        var cache = _conn.QueryPlanCache;
        cache.Clear();

        string[] variants =
        [
            "SELECT id + 1 FROM t1 WHERE id = 1",
            "SELECT  id + 1  FROM  t1  WHERE  id  =  1",
            "select id + 1 from t1 where id = 1",
            "SELECT ID + 1 FROM t1 WHERE id = 1",
        ];
        foreach (string sql in variants)
        {
            using var command = _conn.CreateCommand(sql);
            using var reader = command.ExecuteReader();
            Assert.Equal(sql[7..sql.IndexOf(" FROM", StringComparison.OrdinalIgnoreCase)].Trim(), reader.GetName(0));
        }

        var (hits, misses, _, size) = cache.GetStats();
        Assert.Equal(0, hits);
        Assert.Equal(variants.Length, misses);
        Assert.Equal(variants.Length, size);
    }

    [Fact]
    public void CacheKey_SameTextWithStringLiteral_HitsTheCachedPlan()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, name TEXT)");
        var cache = _conn.QueryPlanCache;
        cache.Clear();

        DbHelper.Query(_conn, "SELECT * FROM t1 WHERE name = 'foo  bar'");
        DbHelper.Query(_conn, "SELECT * FROM t1 WHERE name = 'foo  bar'");
        DbHelper.Query(_conn, "SELECT * FROM t1 WHERE name = 'foo bar'");

        var (hits, misses, _, size) = cache.GetStats();
        Assert.Equal(1, hits);
        Assert.Equal(2, misses);
        Assert.Equal(2, size);
    }

    [Fact]
    public void LruEviction_RemovesOldestEntry()
    {
        var cache = new QueryPlanCache(maxSize: 3);


        var vdbe1 = new global::SatsaviDB.Execution.Vdbe();
        var vdbe2 = new global::SatsaviDB.Execution.Vdbe();
        var vdbe3 = new global::SatsaviDB.Execution.Vdbe();
        var vdbe4 = new global::SatsaviDB.Execution.Vdbe();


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

        var cache = _conn.QueryPlanCache;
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
