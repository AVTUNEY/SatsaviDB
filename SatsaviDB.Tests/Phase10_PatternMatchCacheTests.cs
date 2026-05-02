using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Memory;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

/// <summary>
/// Tests for Phase 10: Pattern Match Cache
/// Tests the LRU cache for LIKE/GLOB pattern matching results
/// </summary>
public class Phase10_PatternMatchCacheTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase10_PatternMatchCacheTests()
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
        PatternMatchCache.Clear();
        var (hits, misses, size) = PatternMatchCache.GetStats();
        Assert.Equal(0, hits);
        Assert.Equal(0, misses);
        Assert.Equal(0, size);
    }

    [Fact]
    public void Cache_CacheLike_StoresResult()
    {
        PatternMatchCache.Clear();
        PatternMatchCache.CacheLike("hello%", "helloworld", true);
        Assert.True(PatternMatchCache.TryGetLike("hello%", "helloworld", out var result));
        Assert.True(result);
    }

    [Fact]
    public void Cache_CacheLike_DifferentPatternMisses()
    {
        PatternMatchCache.Clear();
        PatternMatchCache.CacheLike("hello%", "helloworld", true);
        Assert.False(PatternMatchCache.TryGetLike("world%", "helloworld", out _));
    }

    [Fact]
    public void Cache_CacheLike_DifferentTextMisses()
    {
        PatternMatchCache.Clear();
        PatternMatchCache.CacheLike("hello%", "helloworld", true);
        Assert.False(PatternMatchCache.TryGetLike("hello%", "goodbye", out _));
    }

    [Fact]
    public void Cache_CacheGlob_StoresResult()
    {
        PatternMatchCache.Clear();
        PatternMatchCache.CacheGlob("hello*", "helloworld", true);
        Assert.True(PatternMatchCache.TryGetGlob("hello*", "helloworld", out var result));
        Assert.True(result);
    }

    [Fact]
    public void Cache_CacheGlob_FalseResultCached()
    {
        PatternMatchCache.Clear();
        PatternMatchCache.CacheGlob("xyz*", "helloworld", false);
        Assert.True(PatternMatchCache.TryGetGlob("xyz*", "helloworld", out var result));
        Assert.False(result);
    }

    [Fact]
    public void Cache_TracksHitsAndMisses()
    {
        PatternMatchCache.Clear();
        
        PatternMatchCache.CacheLike("a%", "abc", true);
        PatternMatchCache.CacheLike("b%", "bcd", false);
        
        var (hits, misses, size) = PatternMatchCache.GetStats();
        Assert.Equal(0, hits);
        Assert.Equal(2, misses);
        Assert.Equal(2, size);

        // Now check cache - should increment hits
        PatternMatchCache.TryGetLike("a%", "abc", out _);
        (hits, misses, size) = PatternMatchCache.GetStats();
        Assert.Equal(1, hits);
        Assert.Equal(2, misses);
    }

    [Fact]
    public void Cache_MultiplePatterns()
    {
        PatternMatchCache.Clear();
        
        PatternMatchCache.CacheLike("a%", "abc", true);
        PatternMatchCache.CacheLike("b%", "bcd", false);
        PatternMatchCache.CacheLike("c%", "cde", true);
        
        Assert.True(PatternMatchCache.TryGetLike("a%", "abc", out var r1) && r1);
        Assert.True(PatternMatchCache.TryGetLike("b%", "bcd", out var r2) && !r2);
        Assert.True(PatternMatchCache.TryGetLike("c%", "cde", out var r3) && r3);
    }

    [Fact]
    public void Cache_LRUEviction()
    {
        PatternMatchCache.Clear();
        
        // Fill cache with 256 entries (max size)
        for (int i = 0; i < 256; i++)
        {
            PatternMatchCache.CacheLike($"pat{i}%", $"text{i}", i % 2 == 0);
        }

        var (_, _, size) = PatternMatchCache.GetStats();
        Assert.Equal(256, size);

        // Add one more - should evict oldest
        PatternMatchCache.CacheLike("pat256%", "text256", true);
        (_, _, size) = PatternMatchCache.GetStats();
        Assert.Equal(256, size);

        // First entry should be gone
        Assert.False(PatternMatchCache.TryGetLike("pat0%", "text0", out _));
        // New entry should be there
        Assert.True(PatternMatchCache.TryGetLike("pat256%", "text256", out _));
    }

    [Fact]
    public void Cache_AccessUpdatesClock()
    {
        PatternMatchCache.Clear();
        
        // Add 3 entries
        PatternMatchCache.CacheLike("a%", "a", true);
        PatternMatchCache.CacheLike("b%", "b", true);
        PatternMatchCache.CacheLike("c%", "c", true);

        // Access "a%" multiple times - should update its clock
        for (int i = 0; i < 50; i++)
            PatternMatchCache.TryGetLike("a%", "a", out _);

        // Fill cache to trigger eviction
        for (int i = 0; i < 255; i++)
        {
            PatternMatchCache.CacheLike($"x{i}%", $"x{i}", i % 2 == 0);
        }

        // "a%" should still be there (was accessed recently)
        Assert.True(PatternMatchCache.TryGetLike("a%", "a", out _));
        
        // "b%" and "c%" should be gone (not accessed recently)
        Assert.False(PatternMatchCache.TryGetLike("b%", "b", out _));
        Assert.False(PatternMatchCache.TryGetLike("c%", "c", out _));
    }

    [Fact]
    public void Cache_ThreadSafety()
    {
        PatternMatchCache.Clear();
        
        var tasks = new Task[10];
        for (int t = 0; t < 10; t++)
        {
            int threadId = t;
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < 50; i++)
                {
                    string pattern = $"pat{threadId}_{i % 5}%";
                    string text = $"text{threadId}_{i}";
                    bool result = i % 2 == 0;
                    
                    PatternMatchCache.CacheLike(pattern, text, result);
                    
                    if (i > 0)
                        PatternMatchCache.TryGetLike(pattern, text, out _);
                }
            });
        }

        Task.WaitAll(tasks);
        
        var (hits, misses, size) = PatternMatchCache.GetStats();
        Assert.True(size > 0);
        Assert.True(hits > 0);
        Assert.True(misses > 0);
    }

    [Fact]
    public void Cache_GlobThreadSafety()
    {
        PatternMatchCache.Clear();
        
        var tasks = new Task[8];
        for (int t = 0; t < 8; t++)
        {
            int threadId = t;
            tasks[t] = Task.Run(() =>
            {
                for (int i = 0; i < 30; i++)
                {
                    string pattern = $"glob{threadId}_{i % 3}*";
                    string text = $"text{threadId}_{i}";
                    
                    PatternMatchCache.CacheGlob(pattern, text, i % 2 == 0);
                    
                    if (i > 5)
                        PatternMatchCache.TryGetGlob(pattern, text, out _);
                }
            });
        }

        Task.WaitAll(tasks);
        
        var (hits, misses, size) = PatternMatchCache.GetStats();
        Assert.True(size > 0);
    }

    [Fact]
    public void Cache_MixedOperations()
    {
        PatternMatchCache.Clear();
        
        // Mix LIKE and GLOB operations
        PatternMatchCache.CacheLike("like1%", "value", true);
        PatternMatchCache.CacheGlob("glob1*", "value", false);
        PatternMatchCache.CacheLike("like2_", "value", true);
        PatternMatchCache.CacheGlob("glob2?", "value", true);

        Assert.True(PatternMatchCache.TryGetLike("like1%", "value", out _));
        Assert.True(PatternMatchCache.TryGetGlob("glob1*", "value", out _));
        Assert.True(PatternMatchCache.TryGetLike("like2_", "value", out _));
        Assert.True(PatternMatchCache.TryGetGlob("glob2?", "value", out _));

        var (hits, misses, size) = PatternMatchCache.GetStats();
        Assert.Equal(4, hits);
        Assert.Equal(4, misses);
        Assert.Equal(4, size);
    }

    [Fact]
    public void Cache_EmptyPatterns()
    {
        PatternMatchCache.Clear();
        
        PatternMatchCache.CacheLike("", "", true);
        Assert.True(PatternMatchCache.TryGetLike("", "", out var result));
        Assert.True(result);
    }

    [Fact]
    public void Cache_LargePatterns()
    {
        PatternMatchCache.Clear();
        
        string largePattern = new string('a', 1000) + "%";
        string largeText = new string('a', 1000) + "extra";
        
        PatternMatchCache.CacheLike(largePattern, largeText, true);
        Assert.True(PatternMatchCache.TryGetLike(largePattern, largeText, out _));
    }

    [Fact]
    public void Cache_SpecialCharacters()
    {
        PatternMatchCache.Clear();
        
        var patterns = new[] {
            ("hello\\world%", "hello\\world123"),
            ("test\\%pattern", "test%pattern"),
            ("file.*\\.txt", "file.document.txt"),
        };

        foreach (var (pattern, text) in patterns)
        {
            PatternMatchCache.CacheLike(pattern, text, true);
            Assert.True(PatternMatchCache.TryGetLike(pattern, text, out _));
        }
    }

    [Fact]
    public void Cache_ClearRemovesAll()
    {
        PatternMatchCache.Clear();
        
        for (int i = 0; i < 100; i++)
        {
            PatternMatchCache.CacheLike($"p{i}%", $"t{i}", true);
        }

        var (_, _, size) = PatternMatchCache.GetStats();
        Assert.Equal(100, size);

        PatternMatchCache.Clear();
        (_, _, size) = PatternMatchCache.GetStats();
        Assert.Equal(0, size);
    }

    [Fact]
    public void Cache_ConsistentResults()
    {
        PatternMatchCache.Clear();
        
        // Store a result
        PatternMatchCache.CacheLike("test%", "testing", true);
        
        // Retrieve it multiple times - should be same result
        for (int i = 0; i < 100; i++)
        {
            Assert.True(PatternMatchCache.TryGetLike("test%", "testing", out var result));
            Assert.True(result);
        }

        var (hits, _, _) = PatternMatchCache.GetStats();
        Assert.Equal(100, hits);
    }
}
