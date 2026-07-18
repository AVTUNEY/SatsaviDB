using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using SatsaviDB;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;
using Xunit;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class PoolingTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public PoolingTests()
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
    public void EphemeralSetPool_RentAndReturn()
    {

        EphemeralSetPool.Clear();
        int initialCount = EphemeralSetPool.PooledCount;
        Assert.Equal(0, initialCount);


        var set1 = EphemeralSetPool.Rent();
        Assert.NotNull(set1);
        set1.Add("test");
        Assert.Contains("test", set1);


        EphemeralSetPool.Return(set1);
        Assert.Equal(1, EphemeralSetPool.PooledCount);


        var set2 = EphemeralSetPool.Rent();
        Assert.NotNull(set2);
        Assert.DoesNotContain("test", set2);
        Assert.Equal(0, EphemeralSetPool.PooledCount);
    }

    [Fact]
    public void EphemeralRowListPool_RentAndReturn()
    {

        EphemeralRowListPool.Clear();
        int initialCount = EphemeralRowListPool.PooledCount;
        Assert.Equal(0, initialCount);


        var list1 = EphemeralRowListPool.Rent();
        Assert.NotNull(list1);
        var pooledBytes = ArrayPool<byte>.Shared.Rent(3);
        pooledBytes[0] = 1; pooledBytes[1] = 2; pooledBytes[2] = 3;
        list1.Add(pooledBytes);
        Assert.Single(list1);

        EphemeralRowListPool.Return(list1);
        Assert.Equal(1, EphemeralRowListPool.PooledCount);
        
        var list2 = EphemeralRowListPool.Rent();
        Assert.NotNull(list2);
        Assert.Empty(list2);
        Assert.Equal(0, EphemeralRowListPool.PooledCount);
    }

    [Fact]
    public void ComparerCache_ReturnsSameInstance()
    {

        var comparer1 = ComparerCache.OrdinalIgnoreCase;
        var comparer2 = ComparerCache.OrdinalIgnoreCase;
        Assert.Same(comparer1, comparer2);
    }

    [Fact]
    public void AggregateContextPool_RentAndUse()
    {
        var ctx1 = AggregateContextPool.Rent();
        Assert.NotNull(ctx1);
        
        ctx1.UserData = "test";
        Assert.Equal("test", ctx1.UserData);

        AggregateContextPool.Return(ctx1);
        
        var ctx2 = AggregateContextPool.Rent();
        Assert.NotNull(ctx2);
        Assert.Null(ctx2.UserData);
    }

    [Fact]
    public void ObjectPool_RepeatedRentAndReturn_DoesNotExhaustCapacityAccounting()
    {
        var pool = new ObjectPool<TestPoolable>(maxPoolSize: 2);

        for (int iteration = 0; iteration < 1_000; iteration++)
        {
            var item = pool.Rent();
            item.Value = iteration;
            pool.Return(item);
            Assert.Equal(1, pool.PooledCount);
        }

        Assert.Equal(0, pool.Rent().Value);
        Assert.Equal(0, pool.PooledCount);
    }

    private sealed class TestPoolable : IPoolable
    {
        public int Value { get; set; }
        public void Reset() => Value = 0;
    }
}
