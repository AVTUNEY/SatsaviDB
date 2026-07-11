using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PageCacheLifecycleTests
{
    [Fact]
    public void Release_DoesNotAllowNegativeRefCount()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);

        var page = cache.Fetch(1, create: true);
        Assert.NotNull(page);

        cache.Release(page);
        cache.Release(page);

        Assert.Equal(0, page.RefCount);
        Assert.Equal(0, cache.RefCount());
    }

    [Fact]
    public void DirtyUnpinnedPage_IsNotEvictedAsCleanLruVictim()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);
        cache.SetCacheSize(1);

        var dirty = cache.Fetch(1, create: true);
        Assert.NotNull(dirty);
        cache.MakeDirty(dirty);
        cache.Unpin(dirty);

        var second = cache.Fetch(2, create: true);
        Assert.NotNull(second);

        Assert.NotNull(cache.Fetch(1, create: false));
    }

    [Fact]
    public void RepeatedUnpin_DoesNotCreateDuplicateLruEntry()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);
        cache.SetCacheSize(1);

        var page = cache.Fetch(1, create: true);
        Assert.NotNull(page);

        cache.Unpin(page);
        cache.Unpin(page);

        _ = cache.Fetch(2, create: true);

        Assert.Equal(1, cache.PageCount());
    }

    [Fact]
    public void PinnedPage_IsNotEvictedAsLruVictim()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);
        cache.SetCacheSize(1);

        var pinned = cache.Fetch(1, create: true);
        Assert.NotNull(pinned);

        var second = cache.Fetch(2, create: true);
        Assert.NotNull(second);

        Assert.NotNull(cache.Fetch(1, create: false));
    }
}
