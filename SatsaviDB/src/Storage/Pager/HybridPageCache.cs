using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB.Storage;

internal sealed class HybridPageCache : IPagerCache
{
    private readonly PCache _managed;
    private UnmanagedMemoryPool? _pool;
    private int _upgradeThreshold = 500;
    private bool _upgraded;

    public HybridPageCache()
    {
        _managed = new PCache();
        _pool = null;
        _upgraded = false;
    }

    public void Open(int szPage, int szExtra, bool purgeable, Func<PgHdr, bool>? xStress)
    {
        _managed.Open(szPage, szExtra, purgeable, xStress);
    }

    public void Close() => _managed.Close();

    public PgHdr? Fetch(uint pgno, bool create)
    {
        if (!_upgraded && _managed.PageCount() >= _upgradeThreshold)
        {
            _upgraded = true;
            _pool = new UnmanagedMemoryPool();
        }

        return _managed.Fetch(pgno, create);
    }

    public void Release(PgHdr pg) => _managed.Release(pg);

    public void Drop(PgHdr pg) => _managed.Drop(pg);

    public void MakeDirty(PgHdr pg) => _managed.MakeDirty(pg);

    public void MakeClean(PgHdr pg) => _managed.MakeClean(pg);

    public void Pin(PgHdr pg) => _managed.Pin(pg);

    public void Unpin(PgHdr pg) => _managed.Unpin(pg);

    public int PageCount() => _managed.PageCount();

    public PgHdr? DirtyList() => _managed.DirtyList();

    public IEnumerable<PgHdr> AllPages() => _managed.AllPages();

    public void CleanAll() => _managed.CleanAll();

    public void ClearWritable() => _managed.ClearWritable();

    public void Truncate(uint pgno) => _managed.Truncate(pgno);

    public void SetCacheSize(int n) => _managed.SetCacheSize(n);

    public int GetCacheSize() => _managed.GetCacheSize();

    public void SetSpillSize(int n) => _managed.SetSpillSize(n);

    public void SetPageSize(int sz) => _managed.SetPageSize(sz);

    public void Shrink() => _managed.Shrink();

    public void Clear()
    {
        _managed.Clear();
        _pool?.Dispose();
        _pool = null;
        _upgraded = false;
    }

    public void Move(uint oldPageNo, uint newPageNo) => _managed.Move(oldPageNo, newPageNo);

    public object? TakeSnapshot() => _managed.TakeSnapshot();

    public object? TakeWriteSnapshot(uint originalPageCount)
        => _managed.TakeWriteSnapshot(originalPageCount);

    public void CaptureSnapshotPage(object? snapshot, PgHdr page)
        => _managed.CaptureSnapshotPage(snapshot, page);

    public void RestoreSnapshot(object? snapshot) => _managed.RestoreSnapshot(snapshot);

    public void ReleaseSnapshot(object? snapshot) => _managed.ReleaseSnapshot(snapshot);

    public (long Hits, long Misses, long Writes) GetStats() => _managed.GetStats();

    PagerCacheMetrics IPagerCache.GetOperationalMetrics() => _managed.GetOperationalMetrics();

    public void ResetStats() => _managed.ResetStats();

    public void IncrementWriteCount() => _managed.IncrementWriteCount();
}
