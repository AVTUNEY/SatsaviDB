using System.Runtime.InteropServices;

namespace SatsaviDB.Utils.Memory;

public unsafe class UnmanagedPageCache : IDisposable
{
    private const int BUCKET_COUNT = 1024;
    private const int MAX_PAGES = 8192;

    private struct CacheEntry
    {
        public uint PageNumber;
        public byte* PageData;              // Pointer to 4KB page buffer
        public CacheEntry* NextInBucket;    // Hash bucket chain
        public CacheEntry* LruPrev;         // LRU doubly-linked list
        public CacheEntry* LruNext;
        public uint Flags;
        public long RefCount;
    }

    private CacheEntry* _buckets;          // Hash bucket array [BUCKET_COUNT]
    private CacheEntry* _entries;          // Pre-allocated entries [MAX_PAGES]
    private CacheEntry* _lruHead;          // LRU list head
    private CacheEntry* _lruTail;          // LRU list tail
    private int _entryCount;               // Current number of cached pages
    private readonly int _pageSize;
    private readonly int _extraSize;
    private readonly UnmanagedMemoryPool _pool;
    private int _hits;
    private int _misses;
    private bool _disposed;

    public UnmanagedPageCache(int pageSize, int extraSize, UnmanagedMemoryPool pool)
    {
        _pageSize = pageSize;
        _extraSize = extraSize;
        _pool = pool ?? throw new ArgumentNullException(nameof(pool));
        _entryCount = 0;
        _hits = 0;
        _misses = 0;
        _disposed = false;

        _buckets = (CacheEntry*)Marshal.AllocHGlobal(sizeof(CacheEntry*) * BUCKET_COUNT);
        for (int i = 0; i < BUCKET_COUNT; i++)
            _buckets[i] = default;

        _entries = (CacheEntry*)Marshal.AllocHGlobal(sizeof(CacheEntry) * MAX_PAGES);
        for (int i = 0; i < MAX_PAGES; i++)
            _entries[i] = default;
    }
    
    public byte* GetOrInsert(uint pageNumber, out bool isNew)
    {
        if (_disposed)
            throw new ObjectDisposedException(nameof(UnmanagedPageCache));

        int bucket = (int)(pageNumber % BUCKET_COUNT);
        var entry = &_buckets[bucket];

        while (entry->PageNumber != 0 || entry->PageData != null)
        {
            if (entry->PageNumber == pageNumber)
            {
                isNew = false;
                _hits++;
                entry->RefCount++;
                MoveToLruHead(entry);
                return entry->PageData;
            }

            if (entry->NextInBucket == null)
                break;

            entry = entry->NextInBucket;
        }

        _misses++;
        
        if (_entryCount >= MAX_PAGES)
            EvictLRU();

        var newEntry = &_entries[_entryCount++];
        newEntry->PageNumber = pageNumber;
        newEntry->PageData = (byte*)_pool.Allocate((ulong)_pageSize);
        newEntry->RefCount = 1;
        newEntry->Flags = 0;
        newEntry->NextInBucket = null;

        if (_buckets[bucket].PageData != null)
        {
            var chain = &_buckets[bucket];
            while (chain->NextInBucket != null)
                chain = chain->NextInBucket;
            chain->NextInBucket = newEntry;
        }
        else
        {
            _buckets[bucket] = *newEntry;
        }

        AddToLruHead(newEntry);
        isNew = true;
        return newEntry->PageData;
    }

    public void Pin(byte* pageData)
    {
        var entry = FindEntryByData(pageData);
        if (entry != null)
            entry->RefCount++;
    }

    public void Unpin(byte* pageData)
    {
        var entry = FindEntryByData(pageData);
        if (entry != null && entry->RefCount > 0)
            entry->RefCount--;
    }

    public void Pin(uint pageNumber)
    {
        var entry = FindEntryByPageNo(pageNumber);
        if (entry != null)
            entry->RefCount++;
    }

    public void Unpin(uint pageNumber)
    {
        var entry = FindEntryByPageNo(pageNumber);
        if (entry != null && entry->RefCount > 0)
            entry->RefCount--;
    }

    public void Unref(uint pageNumber)
    {
        var entry = FindEntryByPageNo(pageNumber);
        if (entry != null && entry->RefCount > 0)
            entry->RefCount--;
    }

    public void MarkDirty(uint pageNumber)
    {
        var entry = FindEntryByPageNo(pageNumber);
        if (entry != null)
            entry->Flags |= 0x01; // Dirty flag
    }

    public void MarkClean(uint pageNumber)
    {
        var entry = FindEntryByPageNo(pageNumber);
        if (entry != null)
            entry->Flags &= ~0x01u; // Clear dirty flag
    }

    public void Drop(uint pageNumber)
    {
        var entry = FindEntryByPageNo(pageNumber);
        if (entry != null && entry->RefCount == 0)
        {
            _pool.Free(entry->PageData);
            entry->PageNumber = 0;
            entry->PageData = null;
        }
    }

    private CacheEntry* FindEntryByPageNo(uint pageNumber)
    {
        int bucket = (int)(pageNumber % BUCKET_COUNT);
        var entry = &_buckets[bucket];
        
        while (entry->PageData != null)
        {
            if (entry->PageNumber == pageNumber)
                return entry;
            
            if (entry->NextInBucket == null)
                break;
            
            entry = entry->NextInBucket;
        }
        
        return null;
    }

    private CacheEntry* FindEntryByData(byte* pageData)
    {
        for (int i = 0; i < _entryCount; i++)
        {
            if (_entries[i].PageData == pageData)
                return &_entries[i];
        }
        return null;
    }

    private void MoveToLruHead(CacheEntry* entry)
    {
        if (entry->LruPrev == null)
            return;

        if (entry->LruPrev != null)
            entry->LruPrev->LruNext = entry->LruNext;
        else
            _lruHead = entry->LruNext;

        if (entry->LruNext != null)
            entry->LruNext->LruPrev = entry->LruPrev;
        else
            _lruTail = entry->LruPrev;

        AddToLruHead(entry);
    }
    
    private void AddToLruHead(CacheEntry* entry)
    {
        entry->LruPrev = null;
        entry->LruNext = _lruHead;
        
        if (_lruHead != null)
            _lruHead->LruPrev = entry;
        
        _lruHead = entry;
        
        if (_lruTail == null)
            _lruTail = entry;
    }
    
    private void EvictLRU()
    {
        if (_lruTail == null)
            return;

        var toEvict = _lruTail;

        if (toEvict->RefCount > 0)
            return;

        _pool.Free(toEvict->PageData);

        if (toEvict->LruPrev != null)
            toEvict->LruPrev->LruNext = null;
        else
            _lruHead = null;

        _lruTail = toEvict->LruPrev;

        uint pageNo = toEvict->PageNumber;
        int bucket = (int)(pageNo % BUCKET_COUNT);
        
        var entry = &_buckets[bucket];
        if (entry->PageData == toEvict->PageData)
        {
            *entry = *entry->NextInBucket;
        }
        else
        {
            while (entry->NextInBucket != null)
            {
                if (entry->NextInBucket == toEvict)
                {
                    entry->NextInBucket = toEvict->NextInBucket;
                    break;
                }
                entry = entry->NextInBucket;
            }
        }

        _entryCount--;
    }

    public (long Hits, long Misses, long Writes) GetStats()
    {
        return (_hits, _misses, 0);
    }
    
    public void Clear()
    {
        for (int i = 0; i < _entryCount; i++)
        {
            if (_entries[i].PageData != null)
                _pool.Free(_entries[i].PageData);
            _entries[i] = default;
        }
        _entryCount = 0;
        _lruHead = null;
        _lruTail = null;

        for (int i = 0; i < BUCKET_COUNT; i++)
            _buckets[i] = default;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        Clear();
        Marshal.FreeHGlobal((IntPtr)_buckets);
        Marshal.FreeHGlobal((IntPtr)_entries);
        _disposed = true;
    }
}
