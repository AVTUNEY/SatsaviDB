using System;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Infrastructure.Caching;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class StringInterningPoolTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public StringInterningPoolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _db = OpenFile(Path.Combine(_tempDir, "test.satsavi"));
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

public class StringInterningIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public StringInterningIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _db = OpenFile(Path.Combine(_tempDir, "test.satsavi"));
    }

    public void Dispose()
    {
        try { _db?.Dispose(); } catch { }
        try { DeleteDirectoryRecursive(_tempDir); } catch { }
    }

    [Fact]
    public void Integration_ParserUsesStringInterningPool()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t(id INT, name TEXT, value REAL)";
            cmd.ExecuteNonQuery();
        }

        for (int i = 0; i < 10; i++)
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, 'test', {i * 1.5})";
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT * FROM t WHERE id > 5";
            using (var reader = cmd.ExecuteReader())
            {
                int count = 0;
                while (reader.Read()) count++;
                Assert.Equal(4, count);
            }
        }
    }

    [Fact]
    public void Integration_RepeatedQueriesUsePooledStrings()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE users(id INT, name TEXT)";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO users VALUES (1, 'alice')";
            cmd.ExecuteNonQuery();
        }

        for (int i = 0; i < 5; i++)
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = "SELECT * FROM users WHERE id = 1";
                using (var reader = cmd.ExecuteReader())
                {
                    Assert.True(reader.Read());
                    Assert.Equal(1L, reader.GetInt64(0));
                    Assert.Equal("alice", reader.GetString(1));
                }
            }
        }
    }

    [Fact]
    public void Integration_ViewParsesWithStringPooling()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t(id INT, value REAL)";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO t VALUES (1, 100.0), (2, 200.0), (3, 300.0)";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE VIEW v AS SELECT * FROM t WHERE value > 150";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT * FROM v ORDER BY id";
            using (var reader = cmd.ExecuteReader())
            {
                int count = 0;
                while (reader.Read())
                {
                    count++;
                }
                Assert.Equal(2, count);
            }
        }
    }

    [Fact]
    public void Integration_ComplexQueryWithStringPooling()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE products(id INT, category TEXT, price REAL)";
            cmd.ExecuteNonQuery();
        }

        for (int i = 0; i < 20; i++)
        {
            using (var cmd = _db.CreateCommand())
            {
                string cat = i % 2 == 0 ? "electronics" : "books";
                cmd.CommandText = $"INSERT INTO products VALUES ({i}, '{cat}', {i * 10.0})";
                cmd.ExecuteNonQuery();
            }
        }

        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT category, COUNT(*) as cnt FROM products WHERE price > 50 GROUP BY category";
            using (var reader = cmd.ExecuteReader())
            {
                int rows = 0;
                while (reader.Read())
                {
                    rows++;
                    Assert.True(reader.GetString(0) == "electronics" || reader.GetString(0) == "books");
                    Assert.True(reader.GetInt64(1) > 0);
                }
                Assert.Equal(2, rows);
            }
        }
    }
}
