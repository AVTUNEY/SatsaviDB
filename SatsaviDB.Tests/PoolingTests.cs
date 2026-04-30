using SatsaviDB.Utils.Memory;
using SatsaviDB.Vdbe;
using Xunit;

namespace SatsaviDB.Tests;

public class PoolingTests
{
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
        list1.Add(new byte[] { 1, 2, 3 });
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
}

