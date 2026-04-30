using SatsaviDB.Utils.Memory;
using SatsaviDB.Vdbe;
using Xunit;

namespace SatsaviDB.Tests;

public class PoolingTests
{
    [Fact]
    public void EphemeralSetPool_RentAndReturn()
    {
        // Clear pool
        EphemeralSetPool.Clear();
        int initialCount = EphemeralSetPool.PooledCount;
        Assert.Equal(0, initialCount);

        // Rent a set
        var set1 = EphemeralSetPool.Rent();
        Assert.NotNull(set1);
        set1.Add("test");
        Assert.True(set1.Contains("test"));

        // Return it to pool
        EphemeralSetPool.Return(set1);
        Assert.Equal(1, EphemeralSetPool.PooledCount);

        // Rent again - should be cleared
        var set2 = EphemeralSetPool.Rent();
        Assert.NotNull(set2);
        Assert.False(set2.Contains("test")); // Should be cleared
        Assert.Equal(0, EphemeralSetPool.PooledCount); // Taken from pool
    }

    [Fact]
    public void EphemeralRowListPool_RentAndReturn()
    {
        // Clear pool
        EphemeralRowListPool.Clear();
        int initialCount = EphemeralRowListPool.PooledCount;
        Assert.Equal(0, initialCount);

        // Rent a list
        var list1 = EphemeralRowListPool.Rent();
        Assert.NotNull(list1);
        list1.Add(new byte[] { 1, 2, 3 });
        Assert.Equal(1, list1.Count);

        // Return it to pool
        EphemeralRowListPool.Return(list1);
        Assert.Equal(1, EphemeralRowListPool.PooledCount);

        // Rent again - should be cleared
        var list2 = EphemeralRowListPool.Rent();
        Assert.NotNull(list2);
        Assert.Equal(0, list2.Count); // Should be cleared
        Assert.Equal(0, EphemeralRowListPool.PooledCount); // Taken from pool
    }

    [Fact]
    public void ComparerCache_ReturnsSameInstance()
    {
        // Comparers are singletons, so caching them should always return same instance
        var comparer1 = ComparerCache.OrdinalIgnoreCase;
        var comparer2 = ComparerCache.OrdinalIgnoreCase;
        Assert.Same(comparer1, comparer2);
    }

    [Fact]
    public void AggregateContextPool_RentAndUse()
    {
        var ctx1 = AggregateContextPool.Rent();
        Assert.NotNull(ctx1);
        
        // Set user data
        ctx1.UserData = "test";
        Assert.Equal("test", ctx1.UserData);

        // Return to pool
        AggregateContextPool.Return(ctx1);

        // Rent again - should be cleared
        var ctx2 = AggregateContextPool.Rent();
        Assert.NotNull(ctx2);
        Assert.Null(ctx2.UserData);
    }
}
