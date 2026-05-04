namespace SatsaviDB.Utils.Caching;

public sealed class Utf8ConversionCache
{
    private const int DefaultCapacity = 32;
    
    private struct CacheEntry
    {
        public byte[] KeyBytes;
        public string Value;
    }
    
    private readonly LinkedList<CacheEntry> _lruList;
    private readonly Dictionary<int, LinkedListNode<CacheEntry>> _cache;
    private readonly int _capacity;
    private readonly object _lock = new();

    public Utf8ConversionCache(int capacity = DefaultCapacity)
    {
        _capacity = Math.Max(8, Math.Min(capacity, 128));
        _lruList = new LinkedList<CacheEntry>();
        _cache = new Dictionary<int, LinkedListNode<CacheEntry>>(capacity);
    }

    public bool TryGetValue(byte[] bytes, int offset, int length, out string? result)
    {
        if (bytes == null || length == 0)
        {
            result = null;
            return false;
        }

        int key = GetKey(bytes, offset, length);

        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var node))
            {
                _lruList.Remove(node);
                _lruList.AddFirst(node);
                result = node.Value.Value;
                return true;
            }
        }

        result = null;
        return false;
    }

    public string GetOrCreate(byte[] bytes, int offset, int length)
    {
        if (bytes == null || length == 0)
            return string.Empty;

        int key = GetKey(bytes, offset, length);

        lock (_lock)
        {
            if (_cache.TryGetValue(key, out var node))
            {
                var cached = node.Value;
                if (cached.KeyBytes.Length == length &&
                    bytes.AsSpan(offset, length).SequenceEqual(cached.KeyBytes))
                {
                    _lruList.Remove(node);
                    _lruList.AddFirst(node);
                    return cached.Value;
                }
            }

            string str = System.Text.Encoding.UTF8.GetString(bytes, offset, length);
            
            byte[] keyBytes = new byte[length];
            Array.Copy(bytes, offset, keyBytes, 0, length);
            
            var entry = new CacheEntry { KeyBytes = keyBytes, Value = str };
            var newNode = _lruList.AddFirst(entry);
            _cache[key] = newNode;

            if (_cache.Count > _capacity)
            {
                var lruNode = _lruList.Last!;
                _lruList.RemoveLast();
                
                int lruKey = GetKey(lruNode.Value.KeyBytes, 0, lruNode.Value.KeyBytes.Length);
                _cache.Remove(lruKey);
            }

            return str;
        }
    }
    
    public (int count, int capacity) GetStats()
    {
        lock (_lock)
        {
            return (_cache.Count, _capacity);
        }
    }

    /// <summary>
    /// Clear the cache.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _lruList.Clear();
            _cache.Clear();
        }
    }
    
    private static int GetKey(byte[] bytes, int offset, int length)
    {
        if (length == 0)
            return 0;

        unchecked
        {
            int hash = 17;
            int end = offset + length;
            for (int i = offset; i < end; i++)
                hash = hash * 31 + bytes[i];
            return hash;
        }
    }
}
