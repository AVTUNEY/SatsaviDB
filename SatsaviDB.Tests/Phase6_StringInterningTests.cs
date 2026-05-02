using System;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Caching;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class Phase6_StringInterningTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase6_StringInterningTests()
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
    public void Pool_Initialization_WarmsCommonStrings()
    {
        var pool = new StringInterningPool();
        var (count, bytes) = pool.GetStats();
        
        Assert.True(count > 20, $"Expected pre-warmed strings, got {count}");
        Assert.True(bytes > 1000, $"Expected reasonable byte estimate, got {bytes}");
    }

    [Fact]
    public void Intern_ReturnsSameReference_ForDuplicates()
    {
        var pool = new StringInterningPool();
        
        string str1 = pool.Intern("SELECT");
        string str2 = pool.Intern("SELECT");
        
        Assert.Same(str1, str2);
    }

    [Fact]
    public void Intern_ReturnsSameReference_ForNewStrings()
    {
        var pool = new StringInterningPool();
        
        string str1 = pool.Intern("uniqueTestString");
        string str2 = pool.Intern("uniqueTestString");
        
        Assert.Same(str1, str2);
    }

    [Fact]
    public void Intern_DifferentStrings_ReturnDifferentReferences()
    {
        var pool = new StringInterningPool();
        
        string str1 = pool.Intern("string1");
        string str2 = pool.Intern("string2");
        
        Assert.NotSame(str1, str2);
        Assert.NotEqual(str1, str2);
    }

    [Fact]
    public void InternUpper_WarmsLowerAndUpper()
    {
        var pool = new StringInterningPool();
        
        string lower = pool.InternUpper("select");
        string upper = pool.InternUpper("SELECT");
        
        Assert.Equal("SELECT", lower);
        Assert.Equal("SELECT", upper);
    }

    [Fact]
    public void Intern_NullAndEmpty_ReturnEmpty()
    {
        var pool = new StringInterningPool();
        
        string null_result = pool.Intern(null);
        string empty_result = pool.Intern("");
        
        Assert.Equal("", null_result);
        Assert.Equal("", empty_result);
    }

    [Fact]
    public void Intern_LimitCapacity_DoesNotGrowUnbounded()
    {
        var pool = new StringInterningPool();
        
        for (int i = 0; i < 300; i++)
        {
            pool.Intern($"testString{i}");
        }
        
        var (count, _) = pool.GetStats();
        
        Assert.True(count <= 270, $"Pool grew too large: {count}");
    }

    [Fact]
    public void Clear_ResetsToWarmState()
    {
        var pool = new StringInterningPool();
        
        pool.Intern("testString");
        var (count1, _) = pool.GetStats();
        
        pool.Clear();
        var (count2, _) = pool.GetStats();
        
        Assert.True(count1 > count2);
        Assert.True(count2 > 20);
    }

    [Fact]
    public void Intern_ThreadSafe_ConcurrentCalls()
    {
        var pool = new StringInterningPool();
        var results = new System.Collections.Concurrent.ConcurrentBag<string>();
        
        var threads = new System.Threading.Thread[10];
        for (int t = 0; t < 10; t++)
        {
            threads[t] = new System.Threading.Thread(() =>
            {
                for (int i = 0; i < 50; i++)
                {
                    var s = pool.Intern("SELECT");
                    results.Add(s);
                }
            });
            threads[t].Start();
        }
        
        foreach (var t in threads) t.Join();
        
        var first = results.First();
        Assert.True(results.All(s => ReferenceEquals(s, first)), "Thread safety broken - different references");
    }

    [Fact]
    public void Integration_StringPoolReducesAllocations()
    {
        var pool1 = new StringInterningPool();
        var pool2 = new StringInterningPool();
        
        var a1 = pool1.Intern("SELECT * FROM test");
        var a2 = pool1.Intern("SELECT * FROM test");
        
        var b1 = pool2.Intern("SELECT * FROM test");
        var b2 = pool2.Intern("SELECT * FROM test");
        
        Assert.Same(a1, a2);
        Assert.Same(b1, b2);
    }
}
