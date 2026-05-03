using System;
using System.Collections.Generic;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SatsaviDB.Storage;

[Flags]
public enum PageFlags : ushort
{
    Clean = 0x001,
    Dirty = 0x002,
    Writeable = 0x004,
    NeedSync = 0x008,
    DontWrite = 0x010,
    Mmap = 0x020,
    WalAppend = 0x040,
}

public sealed class PgHdr
{
    public uint Pgno;
    public byte[] Data;
    public byte[]? Extra;
    public PageFlags Flags;
    public long RefCount;

    public PgHdr? DirtyNext;
    public PgHdr? DirtyPrev;

    internal PCache? Cache;
    internal Pager? Pager;
    internal object? BtPageHelper;

    public PgHdr(int pageSize, int extraSize)
    {
        Data = ArrayPool<byte>.Shared.Rent(pageSize);
        Extra = extraSize > 0 ? new byte[extraSize] : null;
        Flags = PageFlags.Clean;
    }

    internal void Return()
    {
        ArrayPool<byte>.Shared.Return(Data, clearArray: false);
    }
}

internal sealed class PCache : IPagerCache
{

    private int _szPage;
    private int _szExtra;
    private bool _purgeable;
    private Func<PgHdr, bool>? _xStress;

    private int _nMax = 100;
    private int _nSpill;

    private readonly Dictionary<uint, PgHdr> _pages = new();

    private long _currentTimestamp = 0;
    private readonly Dictionary<uint, long> _lruTimestamps = new();

    private PgHdr? _pDirty;

    public long NHit;
    public long NMiss;
    public long NWrite;

    public void Open(int szPage, int szExtra, bool purgeable,
                     Func<PgHdr, bool>? xStress)
    {
        _szPage = szPage;
        _szExtra = szExtra;
        _purgeable = purgeable;
        _xStress = xStress;
    }

    public void SetPageSize(int sz) { _szPage = sz; }
    public void SetCacheSize(int n) { _nMax = n > 1 ? n : 1; }
    public int GetCacheSize() => _nMax;
    public void SetSpillSize(int n) { _nSpill = n; }

    public PgHdr? Fetch(uint pgno, bool create)
    {
        if (_pages.TryGetValue(pgno, out PgHdr? pg))
        {
            NHit++;
            Pin(pg);
            return pg;
        }
        NMiss++;
        if (!create) return null;

        if (_purgeable && _pages.Count >= _nMax)
            Evict();

        pg = new PgHdr(_szPage, _szExtra)
        {
            Pgno = pgno,
            Cache = this,
            Flags = PageFlags.Clean,
        };
        _pages[pgno] = pg;
        return pg;
    }

    public void Release(PgHdr pg)
    {
        pg.RefCount--;
        if (pg.RefCount == 0 && (pg.Flags & PageFlags.Dirty) == 0)
            _lruTimestamps[pg.Pgno] = _currentTimestamp++;
    }

    public void MakeDirty(PgHdr pg)
    {
        if ((pg.Flags & PageFlags.Dirty) != 0) return;
        pg.Flags = (pg.Flags & ~PageFlags.Clean) | PageFlags.Dirty;
        _lruTimestamps.Remove(pg.Pgno);

        pg.DirtyNext = _pDirty;
        pg.DirtyPrev = null;
        if (_pDirty != null) _pDirty.DirtyPrev = pg;
        _pDirty = pg;
    }

    public void MakeClean(PgHdr pg)
    {
        if ((pg.Flags & PageFlags.Dirty) == 0) return;

        if (pg.DirtyPrev != null) pg.DirtyPrev.DirtyNext = pg.DirtyNext;
        else _pDirty = pg.DirtyNext;
        if (pg.DirtyNext != null) pg.DirtyNext.DirtyPrev = pg.DirtyPrev;
        pg.DirtyNext = pg.DirtyPrev = null;
        pg.Flags = (pg.Flags & ~PageFlags.Dirty) | PageFlags.Clean;
        if (pg.RefCount == 0) _lruTimestamps[pg.Pgno] = _currentTimestamp++;
    }

    public void CleanAll()
    {
        PgHdr? p = _pDirty;
        while (p != null)
        {
            PgHdr? next = p.DirtyNext;
            MakeClean(p);
            p = next;
        }
    }

    public void ClearWritable()
    {
        foreach (var pg in _pages.Values)
            pg.Flags &= ~PageFlags.Writeable;
    }

    public PgHdr? DirtyList()
    {
        if (_pDirty == null) return null;

        _pDirty = MergeSortDirty(_pDirty);

        PgHdr? prev = null;
        for (var p = _pDirty; p != null; p = p.DirtyNext)
        {
            p.DirtyPrev = prev;
            prev = p;
        }
        return _pDirty;
    }

    private static PgHdr? MergeSortDirty(PgHdr? list)
    {
        if (list?.DirtyNext == null) return list;

        PgHdr? slow = list, fast = list.DirtyNext;
        while (fast?.DirtyNext != null) { slow = slow!.DirtyNext; fast = fast.DirtyNext!.DirtyNext; }
        PgHdr? second = slow!.DirtyNext;
        slow.DirtyNext = null;
        return MergeDirty(MergeSortDirty(list), MergeSortDirty(second));
    }

    private static PgHdr? MergeDirty(PgHdr? a, PgHdr? b)
    {
        PgHdr? head = null, tail = null;
        while (a != null && b != null)
        {
            PgHdr chosen;
            if (a.Pgno <= b.Pgno) { chosen = a; a = a.DirtyNext; }
            else { chosen = b; b = b.DirtyNext; }
            if (tail == null) head = tail = chosen;
            else { tail.DirtyNext = chosen; tail = chosen; }
        }
        var rest = a ?? b;
        if (tail != null) tail.DirtyNext = rest;
        else head = rest;
        return head;
    }

    public void Drop(PgHdr pg)
    {
        MakeClean(pg);
        _lruTimestamps.Remove(pg.Pgno);
        _pages.Remove(pg.Pgno);
        pg.Return();
    }

    public void Truncate(uint maxPgno)
    {
        var toRemove = new List<uint>();
        foreach (var kv in _pages)
            if (kv.Key > maxPgno) toRemove.Add(kv.Key);
        foreach (var k in toRemove)
        {
            Drop(_pages[k]);
        }
    }

    public void Move(uint oldPageNo, uint newPageNo)
    {
        if (_pages.TryGetValue(oldPageNo, out var pg))
        {
            _pages.Remove(oldPageNo);
            pg.Pgno = newPageNo;
            _pages[newPageNo] = pg;
        }
    }

    public void Clear()
    {
        foreach (var pg in _pages.Values)
            pg.Return();
        _pages.Clear();
        _lruTimestamps.Clear();
        _currentTimestamp = 0;
        _pDirty = null;
    }

    public void Close() => Clear();

    public object? TakeSnapshot()
    {
        var snap = new Dictionary<uint, byte[]>(_pages.Count);
        foreach (var kv in _pages)
        {
            int sz = _szPage;
            var copy = new byte[sz];
            Buffer.BlockCopy(kv.Value.Data, 0, copy, 0, sz);
            snap[kv.Key] = copy;
        }
        return snap;
    }

    public void RestoreSnapshot(object? snapshotObj)
    {
        if (snapshotObj is not Dictionary<uint, byte[]> snap)
            return;

        var toRemove = new List<uint>();
        foreach (var pgno in _pages.Keys)
            if (!snap.ContainsKey(pgno))
                toRemove.Add(pgno);
        foreach (var pgno in toRemove)
        {
            var pg = _pages[pgno];
            _pages.Remove(pgno);
            _lruTimestamps.Remove(pgno);
            if ((pg.Flags & PageFlags.Dirty) != 0)
            {
                if (pg.DirtyPrev != null) pg.DirtyPrev.DirtyNext = pg.DirtyNext;
                else _pDirty = pg.DirtyNext;
                if (pg.DirtyNext != null) pg.DirtyNext.DirtyPrev = pg.DirtyPrev;
            }
            pg.Return();
        }

        foreach (var kv in snap)
        {
            if (_pages.TryGetValue(kv.Key, out var pg))
            {
                Buffer.BlockCopy(kv.Value, 0, pg.Data, 0, _szPage);
                pg.Flags |= PageFlags.Dirty;
            }
            else
            {

                var newPg = new PgHdr(_szPage, _szExtra) { Pgno = kv.Key, Cache = this, Flags = PageFlags.Dirty };
                Buffer.BlockCopy(kv.Value, 0, newPg.Data, 0, _szPage);
                _pages[kv.Key] = newPg;
                newPg.DirtyNext = _pDirty;
                if (_pDirty != null) _pDirty.DirtyPrev = newPg;
                _pDirty = newPg;
            }
        }
    }

    public int PageCount() => _pages.Count;
    public long RefCount()
    {
        long n = 0;
        foreach (var pg in _pages.Values) n += pg.RefCount;
        return n;
    }
    public long PageRefcount(PgHdr pg) => pg.RefCount;

    public void ClearSyncFlags()
    {
        foreach (var pg in _pages.Values)
            pg.Flags &= ~PageFlags.NeedSync;
    }

    public int PercentDirty()
    {
        if (_nMax == 0) return 0;
        int dirty = 0;
        for (var p = _pDirty; p != null; p = p.DirtyNext) dirty++;
        return dirty * 100 / _nMax;
    }

    public void Shrink()
    {
        while (_lruTimestamps.Count > 0)
            EvictOldest();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Pin(PgHdr pg)
    {
        pg.RefCount++;
        _lruTimestamps.Remove(pg.Pgno);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Unpin(PgHdr pg)
    {
        if (pg.RefCount > 0)
            pg.RefCount--;
        if (pg.RefCount == 0)
            _lruTimestamps[pg.Pgno] = _currentTimestamp++;
    }

    public (long Hits, long Misses, long Writes) GetStats() => (NHit, NMiss, NWrite);

    public void ResetStats()
    {
        NHit = 0;
        NMiss = 0;
        NWrite = 0;
    }

    public void IncrementWriteCount() => NWrite++;

    private void Evict()
    {
        if (_xStress != null && _pDirty != null)
        {
            PgHdr? p = _pDirty;
            while (p != null && p.RefCount > 0) p = p.DirtyNext;
            if (p != null && _xStress(p))
                return;
        }

        EvictOldest();
    }

    private void EvictOldest()
    {
        if (_lruTimestamps.Count == 0) return;

        uint oldestPgno = uint.MaxValue;
        long oldestTime = long.MaxValue;

        foreach (var kv in _lruTimestamps)
        {
            if (kv.Value < oldestTime)
            {
                oldestTime = kv.Value;
                oldestPgno = kv.Key;
            }
        }

        if (oldestPgno != uint.MaxValue && _pages.TryGetValue(oldestPgno, out var pg))
            Drop(pg);
    }
}

