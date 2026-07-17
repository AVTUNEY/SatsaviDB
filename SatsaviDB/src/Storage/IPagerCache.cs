namespace SatsaviDB.Storage;

internal readonly record struct PagerCacheMetrics(
    long Hits,
    long Misses,
    long Writes,
    long Evictions,
    int DirtyPages,
    int CachedPages);

internal interface IPagerCache
{
    void Open(int szPage, int szExtra, bool purgeable, Func<PgHdr, bool>? xStress);
    void Close();
    PgHdr? Fetch(uint pgno, bool create);
    void Release(PgHdr pg);
    void Drop(PgHdr pg);
    void MakeDirty(PgHdr pg);
    void MakeClean(PgHdr pg);
    void Pin(PgHdr pg);
    void Unpin(PgHdr pg);
    int PageCount();
    PgHdr? DirtyList();
    System.Collections.Generic.IEnumerable<PgHdr> AllPages();
    void CleanAll();
    void ClearWritable();
    void Truncate(uint pgno);
    void SetCacheSize(int n);
    int GetCacheSize();
    void SetSpillSize(int n);
    void SetPageSize(int sz);
    void Shrink();
    void Clear();
    void Move(uint oldPageNo, uint newPageNo);
    object? TakeSnapshot();
    object? TakeWriteSnapshot(uint originalPageCount);
    void CaptureSnapshotPage(object? snapshot, PgHdr page);
    void RestoreSnapshot(object? snapshot);
    void ReleaseSnapshot(object? snapshot);
    (long Hits, long Misses, long Writes) GetStats();
    PagerCacheMetrics GetOperationalMetrics();
    void ResetStats();
    void IncrementWriteCount();
}
