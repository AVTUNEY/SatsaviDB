namespace SatsaviDB.Infrastructure.Caching;

/// <summary>
/// A small, bounded cache for UTF-8 values used while executing one statement.
/// Direct mapping keeps lookup allocation-free and an admission filter avoids
/// retaining values that occur only once in a scan.
/// </summary>
internal sealed class Utf8ConversionCache
{
    private const int DefaultCapacity = 32;

    private struct CacheEntry
    {
        internal int Hash;
        internal byte[]? KeyBytes;
        internal string? Value;
    }

    private readonly CacheEntry[] _entries;
    private readonly int[] _seenHashes;
    private readonly byte[] _seenCounts;
    private readonly object _gate = new();
    private readonly int _mask;
    private int _count;

    public Utf8ConversionCache(int capacity = DefaultCapacity)
    {
        int actualCapacity = Math.Clamp(capacity, 8, 128);
        _entries = new CacheEntry[actualCapacity];
        _seenHashes = new int[actualCapacity];
        _seenCounts = new byte[actualCapacity];
        _mask = (actualCapacity & (actualCapacity - 1)) == 0
            ? actualCapacity - 1
            : -1;
    }

    public bool TryGetValue(byte[] bytes, int offset, int length, out string? result)
    {
        if (bytes == null || length == 0)
        {
            result = null;
            return false;
        }

        int hash = GetKey(bytes, offset, length);
        lock (_gate)
        {
            ref CacheEntry entry = ref _entries[Slot(hash)];
            if (EntryMatches(in entry, hash, bytes, offset, length))
            {
                result = entry.Value;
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

        int hash = GetKey(bytes, offset, length);
        lock (_gate)
        {
            int slot = Slot(hash);
            ref CacheEntry entry = ref _entries[slot];
            if (EntryMatches(in entry, hash, bytes, offset, length))
                return entry.Value!;

            string value = System.Text.Encoding.UTF8.GetString(bytes, offset, length);
            if (!ShouldAdmit(hash))
                return value;

            var keyBytes = new byte[length];
            bytes.AsSpan(offset, length).CopyTo(keyBytes);
            if (entry.KeyBytes == null)
                _count++;
            entry.Hash = hash;
            entry.KeyBytes = keyBytes;
            entry.Value = value;
            return value;
        }
    }

    public (int count, int capacity) GetStats()
    {
        lock (_gate)
            return (_count, _entries.Length);
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_entries);
            Array.Clear(_seenHashes);
            Array.Clear(_seenCounts);
            _count = 0;
        }
    }

    private bool ShouldAdmit(int hash)
    {
        int slot = Slot(unchecked(hash * 31));
        if (_seenCounts[slot] != 0 && _seenHashes[slot] == hash)
        {
            if (_seenCounts[slot] < byte.MaxValue)
                _seenCounts[slot]++;
            return _seenCounts[slot] >= 2;
        }

        _seenHashes[slot] = hash;
        _seenCounts[slot] = 1;
        return false;
    }

    private static bool EntryMatches(in CacheEntry entry, int hash,
        byte[] bytes, int offset, int length)
        => entry.Hash == hash &&
           entry.KeyBytes is { } keyBytes &&
           keyBytes.Length == length &&
           bytes.AsSpan(offset, length).SequenceEqual(keyBytes);

    private int Slot(int hash)
        => _mask >= 0 ? hash & _mask : (int)((uint)hash % (uint)_entries.Length);

    private static int GetKey(byte[] bytes, int offset, int length)
    {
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
