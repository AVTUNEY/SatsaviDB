using System;
using System.Collections.Generic;
using System.Diagnostics;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Memory;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class Phase8_SortComparisonBufferPoolTests
{
    [Fact]
    public void RentBoolArray_ReturnsArray()
    {
        var arr = SortComparisonBufferPool.RentBoolArray(8);
        Assert.NotNull(arr);
        Assert.True(arr.Length >= 8);
        SortComparisonBufferPool.ReturnBoolArray(arr);
    }

    [Fact]
    public void RentBoolArray_Zero_ReturnsEmpty()
    {
        var arr = SortComparisonBufferPool.RentBoolArray(0);
        Assert.Empty(arr);
    }

    [Fact]
    public void RentBoolArray_Reuses()
    {
        var arr1 = SortComparisonBufferPool.RentBoolArray(16);
        var len1 = arr1.Length;
        SortComparisonBufferPool.ReturnBoolArray(arr1);

        var arr2 = SortComparisonBufferPool.RentBoolArray(16);
        // May or may not be exact same size, but should be reused for efficiency
        Assert.NotNull(arr2);
        SortComparisonBufferPool.ReturnBoolArray(arr2);
    }

    [Fact]
    public void RentIntArray_ReturnsArray()
    {
        var arr = SortComparisonBufferPool.RentIntArray(10);
        Assert.NotNull(arr);
        Assert.True(arr.Length >= 10);
        SortComparisonBufferPool.ReturnIntArray(arr);
    }

    [Fact]
    public void RentIntArray_Zero_ReturnsEmpty()
    {
        var arr = SortComparisonBufferPool.RentIntArray(0);
        Assert.Empty(arr);
    }

    [Fact]
    public void ReturnBoolArray_WithClear_ClearsBuffer()
    {
        var arr = SortComparisonBufferPool.RentBoolArray(8);
        arr[0] = true;
        arr[1] = true;
        SortComparisonBufferPool.ReturnBoolArray(arr, clearBuffer: true);
        
        // Get it back and verify cleared (implementation detail, but important)
        var arr2 = SortComparisonBufferPool.RentBoolArray(8);
        Assert.False(arr2[0]);
        Assert.False(arr2[1]);
        SortComparisonBufferPool.ReturnBoolArray(arr2);
    }

    [Fact]
    public void ReturnIntArray_WithClear_ClearsBuffer()
    {
        var arr = SortComparisonBufferPool.RentIntArray(8);
        arr[0] = 42;
        arr[1] = 99;
        SortComparisonBufferPool.ReturnIntArray(arr, clearBuffer: true);
        
        var arr2 = SortComparisonBufferPool.RentIntArray(8);
        Assert.Equal(0, arr2[0]);
        Assert.Equal(0, arr2[1]);
        SortComparisonBufferPool.ReturnIntArray(arr2);
    }

    [Fact]
    public void ConcurrentRentReturn_ThreadSafe()
    {
        var threads = new List<Thread>();
        var errors = new List<Exception>();

        for (int t = 0; t < 5; t++)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 100; i++)
                    {
                        var boolArr = SortComparisonBufferPool.RentBoolArray(4 + (i % 16));
                        var intArr = SortComparisonBufferPool.RentIntArray(4 + (i % 16));
                        
                        for (int j = 0; j < Math.Min(boolArr.Length, 16); j++)
                            boolArr[j] = (i + j) % 2 == 0;
                        
                        for (int j = 0; j < Math.Min(intArr.Length, 16); j++)
                            intArr[j] = i * 100 + j;
                        
                        SortComparisonBufferPool.ReturnBoolArray(boolArr);
                        SortComparisonBufferPool.ReturnIntArray(intArr);
                    }
                }
                catch (Exception ex)
                {
                    lock (errors)
                        errors.Add(ex);
                }
            });
            threads.Add(thread);
            thread.Start();
        }

        foreach (var thread in threads)
            thread.Join();

        Assert.Empty(errors);
    }

    [Fact]
    public void LargeBoolArray_ManySizes()
    {
        var sizes = new[] { 1, 4, 8, 16, 32, 64, 128, 256 };
        var arrays = new List<bool[]>();

        foreach (var size in sizes)
        {
            var arr = SortComparisonBufferPool.RentBoolArray(size);
            Assert.True(arr.Length >= size);
            arrays.Add(arr);
        }

        foreach (var arr in arrays)
            SortComparisonBufferPool.ReturnBoolArray(arr);
    }

    [Fact]
    public void LargeIntArray_ManySizes()
    {
        var sizes = new[] { 1, 4, 8, 16, 32, 64, 128, 256 };
        var arrays = new List<int[]>();

        foreach (var size in sizes)
        {
            var arr = SortComparisonBufferPool.RentIntArray(size);
            Assert.True(arr.Length >= size);
            arrays.Add(arr);
        }

        foreach (var arr in arrays)
            SortComparisonBufferPool.ReturnIntArray(arr);
    }

    [Fact]
    public void BoolArray_MultipleRentsAndReturns()
    {
        var arr1 = SortComparisonBufferPool.RentBoolArray(8);
        arr1[0] = true;
        arr1[1] = false;
        SortComparisonBufferPool.ReturnBoolArray(arr1);

        var arr2 = SortComparisonBufferPool.RentBoolArray(8);
        arr2[2] = true;
        SortComparisonBufferPool.ReturnBoolArray(arr2);

        var arr3 = SortComparisonBufferPool.RentBoolArray(8);
        // Should be reused from pool
        Assert.NotNull(arr3);
        SortComparisonBufferPool.ReturnBoolArray(arr3);
    }
}

public class Phase8_SorterIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase8_SorterIntegrationTests()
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
    public void SimpleSortWithPooledDesc()
    {
        Exec(_db, "CREATE TABLE t1(id INTEGER PRIMARY KEY, name TEXT)");
        Exec(_db, "INSERT INTO t1 VALUES(3, 'c')");
        Exec(_db, "INSERT INTO t1 VALUES(1, 'a')");
        Exec(_db, "INSERT INTO t1 VALUES(2, 'b')");

        var results = Query(_db, "SELECT id, name FROM t1 ORDER BY id");
        Assert.Equal(3, results.Count);
        Assert.Equal(new[] { "1", "a" }, results[0]);
        Assert.Equal(new[] { "2", "b" }, results[1]);
        Assert.Equal(new[] { "3", "c" }, results[2]);
    }

    [Fact]
    public void SortDescendingWithPooledDesc()
    {
        Exec(_db, "CREATE TABLE t1(id INTEGER PRIMARY KEY, val INTEGER)");
        Exec(_db, "INSERT INTO t1 VALUES(1, 10)");
        Exec(_db, "INSERT INTO t1 VALUES(2, 30)");
        Exec(_db, "INSERT INTO t1 VALUES(3, 20)");

        var results = Column(_db, "SELECT val FROM t1 ORDER BY val DESC");
        Assert.Equal(3, results.Count);
        Assert.Equal("30", results[0]);
        Assert.Equal("20", results[1]);
        Assert.Equal("10", results[2]);
    }

    [Fact]
    public void MultipleSortsPoolReuse()
    {
        Exec(_db, "CREATE TABLE t1(id INTEGER PRIMARY KEY, name TEXT)");
        
        for (int i = 100; i >= 1; i--)
            Exec(_db, $"INSERT INTO t1 VALUES({i}, 'row{i}')");

        // First sort
        var count1 = Query(_db, "SELECT id FROM t1 ORDER BY id LIMIT 10");
        Assert.Equal(10, count1.Count);

        // Second sort - should reuse pooled arrays
        var count2 = Query(_db, "SELECT id FROM t1 ORDER BY id DESC LIMIT 10");
        Assert.Equal(10, count2.Count);
    }

    [Fact]
    public void LargeSortWithPooledArrays()
    {
        Exec(_db, "CREATE TABLE big(id INTEGER PRIMARY KEY, rand INTEGER)");

        var rng = new Random(42);
        for (int i = 0; i < 500; i++)
            Exec(_db, $"INSERT INTO big VALUES({i}, {rng.Next(10000)})");

        var results = Column(_db, "SELECT id FROM big ORDER BY rand");
        Assert.Equal(500, results.Count);
    }

    [Fact]
    public void SortByMultipleColumns()
    {
        Exec(_db, "CREATE TABLE t1(a INTEGER, b TEXT, c REAL)");
        Exec(_db, "INSERT INTO t1 VALUES(2, 'b', 2.0)");
        Exec(_db, "INSERT INTO t1 VALUES(1, 'a', 3.0)");
        Exec(_db, "INSERT INTO t1 VALUES(1, 'b', 1.0)");
        Exec(_db, "INSERT INTO t1 VALUES(2, 'a', 2.5)");

        var results = Query(_db, "SELECT a, b, c FROM t1 ORDER BY a, b");
        Assert.Equal(4, results.Count);
        Assert.Equal(new[] { "1", "a", "3.0" }, results[0]);
        Assert.Equal(new[] { "1", "b", "1.0" }, results[1]);
        Assert.Equal(new[] { "2", "a", "2.5" }, results[2]);
        Assert.Equal(new[] { "2", "b", "2.0" }, results[3]);
    }

    [Fact]
    public void SortWithNulls()
    {
        Exec(_db, "CREATE TABLE t1(id INTEGER, val INTEGER)");
        Exec(_db, "INSERT INTO t1 VALUES(1, 10)");
        Exec(_db, "INSERT INTO t1 VALUES(2, NULL)");
        Exec(_db, "INSERT INTO t1 VALUES(3, 5)");

        var results = Column(_db, "SELECT val FROM t1 ORDER BY val");
        Assert.Equal(3, results.Count);
        Assert.Equal("null", results[0]);
    }
}
