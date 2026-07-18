using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class PageCacheLifecycleTests
{
    [Fact]
    public void OperationalMetrics_ReportHitsMissesEvictionsAndDirtyPages()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);
        cache.SetCacheSize(1);

        PgHdr first = Assert.IsType<PgHdr>(cache.Fetch(1, create: true));
        cache.MakeDirty(first);
        Assert.Equal(1, cache.GetOperationalMetrics().DirtyPages);
        cache.MakeClean(first);
        cache.Release(first);

        PgHdr second = Assert.IsType<PgHdr>(cache.Fetch(2, create: true));
        cache.Release(second);
        PgHdr hit = Assert.IsType<PgHdr>(cache.Fetch(2, create: false));
        cache.Release(hit);

        PagerCacheMetrics metrics = cache.GetOperationalMetrics();
        Assert.Equal(1, metrics.Hits);
        Assert.Equal(2, metrics.Misses);
        Assert.Equal(1, metrics.Evictions);
        Assert.Equal(0, metrics.DirtyPages);
        Assert.Equal(1, metrics.CachedPages);
    }

    [Fact]
    public void CapacityEviction_ReusesPageHeaderBufferAndBtreeHelper()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);
        cache.SetCacheSize(1);

        PgHdr first = Assert.IsType<PgHdr>(cache.Fetch(1, create: true));
        byte[] data = first.Data;
        var helper = new MemPage
        {
            IsInit = true,
            Data = data,
            DbPage = first,
        };
        first.BtPageHelper = helper;
        cache.Release(first);

        PgHdr second = Assert.IsType<PgHdr>(cache.Fetch(2, create: true));

        Assert.Same(first, second);
        Assert.Same(data, second.Data);
        Assert.Same(helper, second.BtPageHelper);
        Assert.False(helper.IsInit);
        Assert.Null(helper.Data);
        Assert.Null(helper.DbPage);
        Assert.Equal((uint)2, second.Pgno);
        Assert.Equal(1, second.RefCount);
    }

    [Fact]
    public void RepeatedCapacityEviction_HasBoundedAllocations()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);
        cache.SetCacheSize(1);

        PgHdr warmup = Assert.IsType<PgHdr>(cache.Fetch(1, create: true));
        warmup.BtPageHelper = new MemPage();
        cache.Release(warmup);

        // Exercise the actual eviction path before measuring. In particular, this
        // keeps first-use Dictionary.Remove and tiered-JIT/OSR setup out of the
        // steady-state allocation window on non-Windows runtimes.
        for (uint pageNumber = 2; pageNumber <= 10_001; pageNumber++)
        {
            PgHdr page = cache.Fetch(pageNumber, create: true)!;
            cache.Release(page);
        }
        long evictionsBefore = cache.GetOperationalMetrics().Evictions;

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (uint pageNumber = 10_002; pageNumber <= 20_001; pageNumber++)
        {
            PgHdr page = cache.Fetch(pageNumber, create: true)!;
            cache.Release(page);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < 4_096, $"Expected bounded allocation, observed {allocated:N0} bytes.");
        Assert.Equal(10_000, cache.GetOperationalMetrics().Evictions - evictionsBefore);
        Assert.Equal(1, cache.PageCount());
    }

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

    [Fact]
    public void LoweringCacheSize_EvictsUnpinnedPagesImmediately()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);
        cache.SetCacheSize(4);
        for (uint pageNumber = 1; pageNumber <= 4; pageNumber++)
        {
            PgHdr page = Assert.IsType<PgHdr>(cache.Fetch(pageNumber, create: true));
            cache.Release(page);
        }

        cache.SetCacheSize(1);

        Assert.Equal(1, cache.PageCount());
        Assert.Equal(3, cache.GetOperationalMetrics().Evictions);
    }

    [Fact]
    public void LoweringCacheSize_TrimsPinnedPagesAsTheyAreReleased()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);
        cache.SetCacheSize(3);
        PgHdr first = Assert.IsType<PgHdr>(cache.Fetch(1, create: true));
        PgHdr second = Assert.IsType<PgHdr>(cache.Fetch(2, create: true));
        PgHdr third = Assert.IsType<PgHdr>(cache.Fetch(3, create: true));

        cache.SetCacheSize(1);
        Assert.Equal(3, cache.PageCount());

        cache.Release(first);
        cache.Release(second);
        cache.Release(third);

        Assert.Equal(1, cache.PageCount());
        Assert.Equal(2, cache.GetOperationalMetrics().Evictions);
    }

    [Fact]
    public void DirtyList_IncludesPinnedAndUnpinnedDirtyPages()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);

        var pinned = cache.Fetch(2, create: true);
        var unpinned = cache.Fetch(1, create: true);
        Assert.NotNull(pinned);
        Assert.NotNull(unpinned);

        cache.MakeDirty(pinned);
        cache.MakeDirty(unpinned);
        cache.Release(unpinned);

        var dirty = cache.DirtyList();

        Assert.Same(unpinned, dirty);
        Assert.Same(pinned, dirty!.DirtyNext);
        Assert.Null(dirty.DirtyNext!.DirtyNext);
    }

    [Fact]
    public void RepeatedMakeDirty_KeepsPageOnDirtyListOnce()
    {
        var cache = new PCache();
        cache.Open(1024, 0, purgeable: true, xStress: null);

        var page = cache.Fetch(1, create: true);
        Assert.NotNull(page);

        cache.MakeDirty(page);
        cache.MakeDirty(page);

        var dirty = cache.DirtyList();

        Assert.Same(page, dirty);
        Assert.Null(dirty!.DirtyNext);
    }
}
