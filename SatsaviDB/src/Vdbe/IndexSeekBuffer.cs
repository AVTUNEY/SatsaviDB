using System;
using System.Collections.Generic;

namespace SatsaviDB.Vdbe;

/// <summary>
/// Buffers and prefetches index entries for batch seeks, improving cache locality.
/// Accumulates seeked entries and provides batched access for better performance.
/// </summary>
public sealed class IndexSeekBuffer
{
    private class CachedEntry
    {
        public byte[] Key = null!;
        public long Rowid;
        public bool Visited;
    }

    private readonly int _bufferSize;
    private readonly Dictionary<string, List<CachedEntry>> _indexBuffers;
    private readonly object _lock = new();

    public IndexSeekBuffer(int bufferSize = 64)
    {
        _bufferSize = Math.Max(8, bufferSize);
        _indexBuffers = new();
    }

    /// <summary>
    /// Gets or creates a buffer for an index.
    /// </summary>
    public void EnsureBuffer(string indexName)
    {
        lock (_lock)
        {
            if (!_indexBuffers.ContainsKey(indexName))
                _indexBuffers[indexName] = new();
        }
    }

    /// <summary>
    /// Adds a prefetched entry to the buffer.
    /// </summary>
    public void AddPrefetched(string indexName, byte[] key, long rowid)
    {
        lock (_lock)
        {
            if (!_indexBuffers.TryGetValue(indexName, out var buffer))
                return;
            
            // Evict oldest entries if buffer is full
            if (buffer.Count >= _bufferSize)
            {
                // Find unvisited entry or remove oldest
                int removeIdx = -1;
                for (int i = 0; i < buffer.Count; i++)
                {
                    if (!buffer[i].Visited)
                    {
                        removeIdx = i;
                        break;
                    }
                }
                if (removeIdx < 0) removeIdx = 0;
                buffer.RemoveAt(removeIdx);
            }

            buffer.Add(new CachedEntry { Key = (byte[])key.Clone(), Rowid = rowid, Visited = false });
        }
    }

    /// <summary>
    /// Tries to find a prefetched entry matching the key.
    /// </summary>
    public bool TryGetPrefetched(string indexName, byte[] key, out long rowid)
    {
        rowid = 0;
        lock (_lock)
        {
            if (!_indexBuffers.TryGetValue(indexName, out var buffer))
                return false;

            // Linear search for matching key (typically small buffer)
            for (int i = 0; i < buffer.Count; i++)
            {
                if (buffer[i].Key.AsSpan().SequenceEqual(key))
                {
                    buffer[i].Visited = true;
                    rowid = buffer[i].Rowid;
                    return true;
                }
            }
            return false;
        }
    }

    /// <summary>
    /// Prefetch the next N entries from an index cursor starting at current position.
    /// Returns list of rowids for adjacent entries.
    /// </summary>
    public List<long> PrefetchNext(string indexName, int count = 8)
    {
        var result = new List<long>(count);
        
        lock (_lock)
        {
            if (!_indexBuffers.TryGetValue(indexName, out var buffer))
                return result;

            // Return up to 'count' unvisited rowids from buffer
            int fetched = 0;
            foreach (var entry in buffer)
            {
                if (fetched >= count) break;
                if (!entry.Visited)
                {
                    result.Add(entry.Rowid);
                    fetched++;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Clear buffer for an index to reclaim memory.
    /// </summary>
    public void Clear(string indexName)
    {
        lock (_lock)
        {
            if (_indexBuffers.TryGetValue(indexName, out var buffer))
                buffer.Clear();
        }
    }

    /// <summary>
    /// Clear all buffers.
    /// </summary>
    public void ClearAll()
    {
        lock (_lock)
        {
            foreach (var buffer in _indexBuffers.Values)
                buffer.Clear();
        }
    }

    /// <summary>
    /// Get current buffer statistics.
    /// </summary>
    public (int TotalBuffers, int TotalEntries) GetStats()
    {
        lock (_lock)
        {
            int totalEntries = 0;
            foreach (var buffer in _indexBuffers.Values)
                totalEntries += buffer.Count;
            return (_indexBuffers.Count, totalEntries);
        }
    }
}
