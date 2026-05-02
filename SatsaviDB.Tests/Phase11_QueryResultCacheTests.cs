using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Memory;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class Phase11_QueryResultCacheTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase11_QueryResultCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _db = OpenFile(Path.Combine(_tempDir, "test.db"));
    }

    public void Dispose()
    {
        try { _db?.Dispose(); } catch { }
        try { DeleteDirectoryRecursive(_tempDir); } catch { }
    }
    [Fact]
    public void Cache_Clear_ResetsStats()
    {
        QueryResultCache.Clear();
        var (hits, misses, invalidations, size) = QueryResultCache.GetStats();
        Assert.Equal(0, hits);
        Assert.Equal(0, misses);
        Assert.Equal(0, invalidations);
        Assert.Equal(0, size);
    }

    [Fact]
    public void Cache_CachesResult_RetrievesResult()
    {
        QueryResultCache.Clear();
        
        var rows = new List<object[]> { new object[] { 1, "Alice" } };
        QueryResultCache.CacheResult("SELECT * FROM users", rows, 2);
        
        Assert.True(QueryResultCache.TryGetResult("SELECT * FROM users", out var cached, out var colCount));
        Assert.Equal(2, colCount);
        Assert.Single(cached);
        Assert.Equal(1, cached[0][0]);
    }

    [Fact]
    public void Cache_DifferentQuery_Misses()
    {
        QueryResultCache.Clear();
        
        var rows = new List<object[]> { new object[] { 1 } };
        QueryResultCache.CacheResult("SELECT id FROM users", rows, 1);
        
        Assert.False(QueryResultCache.TryGetResult("SELECT name FROM users", out _, out _));
    }

    [Fact]
    public void Cache_TracksHitsAndMisses()
    {
        QueryResultCache.Clear();
        
        var rows1 = new List<object[]> { new object[] { 1 } };
        QueryResultCache.CacheResult("SELECT 1", rows1, 1);
        
        var rows2 = new List<object[]> { new object[] { 2 } };
        QueryResultCache.CacheResult("SELECT 2", rows2, 1);

        var (hits, misses, _, size) = QueryResultCache.GetStats();
        Assert.Equal(0, hits);
        Assert.Equal(2, misses);
        Assert.Equal(2, size);

        // Hit cache
        QueryResultCache.TryGetResult("SELECT 1", out _, out _);
        (hits, misses, _, _) = QueryResultCache.GetStats();
        Assert.Equal(1, hits);
        Assert.Equal(2, misses);
    }

    [Fact]
    public void Cache_InvalidatesClearsCacheOnWrite()
    {
        QueryResultCache.Clear();
        
        var rows = new List<object[]> { new object[] { 1 } };
        QueryResultCache.CacheResult("SELECT id FROM users", rows, 1);

        var (_, _, _, size) = QueryResultCache.GetStats();
        Assert.Equal(1, size);

        // Simulate write operation
        QueryResultCache.Invalidate();

        (_, _, _, size) = QueryResultCache.GetStats();
        Assert.Equal(0, size);
    }

    [Fact]
    public void Cache_InvalidateTracksInvalidationCount()
    {
        QueryResultCache.Clear();
        
        for (int i = 0; i < 5; i++)
        {
            var rows = new List<object[]> { new object[] { i } };
            QueryResultCache.CacheResult($"SELECT {i}", rows, 1);
        }

        for (int i = 0; i < 3; i++)
        {
            QueryResultCache.Invalidate();
        }

        var (_, _, invalidations, _) = QueryResultCache.GetStats();
        Assert.Equal(3, invalidations);
    }

    [Fact]
    public void Cache_LRUEvictionWhenFull()
    {
        QueryResultCache.Clear();
        
        for (int i = 0; i < 64; i++)
        {
            var rows = new List<object[]> { new object[] { i } };
            QueryResultCache.CacheResult($"SELECT {i}", rows, 1);
        }

        var (_, _, _, size) = QueryResultCache.GetStats();
        Assert.Equal(64, size);

        var newRows = new List<object[]> { new object[] { 999 } };
        QueryResultCache.CacheResult("SELECT 999", newRows, 1);

        (_, _, _, size) = QueryResultCache.GetStats();
        Assert.Equal(64, size);

        Assert.False(QueryResultCache.TryGetResult("SELECT 0", out _, out _));
        Assert.True(QueryResultCache.TryGetResult("SELECT 999", out _, out _));
    }

    [Fact]
    public void Cache_AccessUpdatesClock()
    {
        QueryResultCache.Clear();

        for (int i = 0; i < 10; i++)
        {
            var rows = new List<object[]> { new object[] { i } };
            QueryResultCache.CacheResult($"SELECT {i}", rows, 1);
        }

        for (int i = 10; i < 80; i++)
        {
            if (i % 5 == 0)
            {
                QueryResultCache.TryGetResult("SELECT 5", out _, out _);
            }
            
            var rows = new List<object[]> { new object[] { i } };
            QueryResultCache.CacheResult($"SELECT {i}", rows, 1);
        }

        Assert.True(QueryResultCache.TryGetResult("SELECT 5", out _, out _), 
            "Frequently accessed item should remain in cache");
        
        var (_, _, _, size) = QueryResultCache.GetStats();
        Assert.Equal(64, size);
    }

    [Fact]
    public void Cache_RejectsNullRows()
    {
        QueryResultCache.Clear();
        
        QueryResultCache.CacheResult("SELECT * FROM table", null, 1);
        
        Assert.False(QueryResultCache.TryGetResult("SELECT * FROM table", out _, out _));
    }

    [Fact]
    public void Cache_RejectsLargeResultSets()
    {
        QueryResultCache.Clear();
        
        var largeRows = new List<object[]>();
        for (int i = 0; i < 15000; i++)
        {
            largeRows.Add(new object[] { i });
        }

        QueryResultCache.CacheResult("SELECT * FROM huge_table", largeRows, 1);
        
        // Should not cache results > 10000 rows
        Assert.False(QueryResultCache.TryGetResult("SELECT * FROM huge_table", out _, out _));
    }

    [Fact]
    public void IsDeterministic_RejectsNonDeterministicFunctions()
    {
        var nonDeterministic = new[] {
            "SELECT CURRENT_TIMESTAMP",
            "SELECT CURRENT_DATE",
            "SELECT CURRENT_TIME",
            "SELECT NOW()",
            "SELECT DATE('now')",
            "SELECT DATETIME()",
            "SELECT RANDOM()",
            "SELECT LAST_INSERT_ROWID()",
        };

        foreach (var query in nonDeterministic)
        {
            Assert.False(QueryResultCache.IsLikelyDeterministic(query), $"Should reject: {query}");
        }
    }

    [Fact]
    public void IsDeterministic_RejectsWriteOperations()
    {
        var nonDeterministic = new[] {
            "INSERT INTO users VALUES (1, 'Test')",
            "UPDATE users SET name = 'Test'",
            "DELETE FROM users",
            "CREATE TABLE test (id INT)",
            "DROP TABLE test",
            "ALTER TABLE test ADD COLUMN name TEXT",
        };

        foreach (var query in nonDeterministic)
        {
            Assert.False(QueryResultCache.IsLikelyDeterministic(query), $"Should reject: {query}");
        }
    }

    [Fact]
    public void IsDeterministic_AcceptsSelectQueries()
    {
        var deterministic = new[] {
            "SELECT * FROM users",
            "SELECT id, name FROM users WHERE id = 1",
            "SELECT COUNT(*) FROM users",
            "SELECT * FROM users ORDER BY name",
            "SELECT DISTINCT category FROM products",
            "SELECT * FROM users WHERE name LIKE 'John%'",
        };

        foreach (var query in deterministic)
        {
            Assert.True(QueryResultCache.IsLikelyDeterministic(query), $"Should accept: {query}");
        }
    }

    [Fact]
    public void Cache_MultipleQueries()
    {
        QueryResultCache.Clear();
        
        var queries = new[] { "SELECT 1", "SELECT 2", "SELECT 3", "SELECT 4", "SELECT 5" };
        foreach (var query in queries)
        {
            var rows = new List<object[]> { new object[] { int.Parse(query.Split()[1]) } };
            QueryResultCache.CacheResult(query, rows, 1);
        }

        var (_, _, _, size) = QueryResultCache.GetStats();
        Assert.Equal(5, size);

        foreach (var query in queries)
        {
            Assert.True(QueryResultCache.TryGetResult(query, out _, out _));
        }
    }

    [Fact]
    public void Cache_EmptyResultSet()
    {
        QueryResultCache.Clear();
        
        var emptyRows = new List<object[]>();
        QueryResultCache.CacheResult("SELECT * FROM empty_table", emptyRows, 1);
        
        Assert.True(QueryResultCache.TryGetResult("SELECT * FROM empty_table", out var cached, out var colCount));
        Assert.Empty(cached);
        Assert.Equal(1, colCount);
    }

    [Fact]
    public void Cache_ThreadSafety()
    {
        QueryResultCache.Clear();
        
        var tasks = new Task[10];
        for (int t = 0; t < 10; t++)
        {
            int threadId = t;
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < 30; i++)
                {
                    string query = $"SELECT {threadId}_{i}";
                    var rows = new List<object[]> { new object[] { threadId * 1000 + i } };
                    QueryResultCache.CacheResult(query, rows, 1);
                    
                    if (i > 5)
                        QueryResultCache.TryGetResult(query, out _, out _);
                }
            });
        }

        Task.WaitAll(tasks);
        
        var (hits, misses, _, size) = QueryResultCache.GetStats();
        Assert.True(size > 0);
        Assert.True(hits > 0);
        Assert.True(misses > 0);
    }

    [Fact]
    public void Cache_ConcurrentInvalidation()
    {
        QueryResultCache.Clear();
        
        // Cache some results
        for (int i = 0; i < 10; i++)
        {
            var rows = new List<object[]> { new object[] { i } };
            QueryResultCache.CacheResult($"SELECT {i}", rows, 1);
        }

        var tasks = new Task[5];
        for (int t = 0; t < 5; t++)
        {
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < 20; i++)
                {
                    if (i % 3 == 0)
                        QueryResultCache.Invalidate();
                    else
                    {
                        var rows = new List<object[]> { new object[] { i } };
                        QueryResultCache.CacheResult($"SELECT {i}", rows, 1);
                    }
                }
            });
        }

        Task.WaitAll(tasks);
        
        var (_, _, invalidations, _) = QueryResultCache.GetStats();
        Assert.True(invalidations > 0);
    }

    [Fact]
    public void Cache_ClearRemovesAll()
    {
        QueryResultCache.Clear();
        
        // Fill cache
        for (int i = 0; i < 50; i++)
        {
            var rows = new List<object[]> { new object[] { i } };
            QueryResultCache.CacheResult($"SELECT {i}", rows, 1);
        }

        var (_, _, _, size) = QueryResultCache.GetStats();
        Assert.Equal(50, size);

        QueryResultCache.Clear();
        (_, _, _, size) = QueryResultCache.GetStats();
        Assert.Equal(0, size);
    }

    [Fact]
    public void Cache_LargeRowData()
    {
        QueryResultCache.Clear();
        
        var largeString = new string('x', 10000);
        var rows = new List<object[]>
        {
            new object[] { 1, largeString },
            new object[] { 2, largeString },
            new object[] { 3, largeString }
        };
        
        QueryResultCache.CacheResult("SELECT id, data FROM large_table", rows, 2);
        
        Assert.True(QueryResultCache.TryGetResult("SELECT id, data FROM large_table", out var cached, out _));
        Assert.Equal(3, cached.Count);
        Assert.Equal(largeString, cached[0][1]);
    }

    [Fact]
    public void Cache_VariedDataTypes()
    {
        QueryResultCache.Clear();
        
        var rows = new List<object[]>
        {
            new object[] { 1, "text", 3.14, true, (object)null },
            new object[] { 2, "more", 2.71, false, (object)null }
        };
        
        QueryResultCache.CacheResult("SELECT id, name, value, flag, optional FROM mixed", rows, 5);
        
        Assert.True(QueryResultCache.TryGetResult("SELECT id, name, value, flag, optional FROM mixed", out var cached, out var colCount));
        Assert.Equal(5, colCount);
        Assert.Equal(2, cached.Count);
        Assert.Equal(3.14, cached[0][2]);
        Assert.True((bool)cached[0][3]);
        Assert.Null(cached[1][4]);
    }
}
