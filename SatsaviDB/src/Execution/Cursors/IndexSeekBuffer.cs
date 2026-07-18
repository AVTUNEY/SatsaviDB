using System;
using System.Collections.Generic;

namespace SatsaviDB.Execution;


internal sealed class IndexSeekBuffer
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




    public void EnsureBuffer(string indexName)
    {
        lock (_lock)
        {
            if (!_indexBuffers.TryGetValue(indexName, out _))
                _indexBuffers[indexName] = new();
        }
    }




    public void AddPrefetched(string indexName, byte[] key, long rowid)
    {
        lock (_lock)
        {
            if (!_indexBuffers.TryGetValue(indexName, out var buffer))
                return;


            if (buffer.Count >= _bufferSize)
            {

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




    public bool TryGetPrefetched(string indexName, byte[] key, out long rowid)
    {
        rowid = 0;
        lock (_lock)
        {
            if (!_indexBuffers.TryGetValue(indexName, out var buffer))
                return false;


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





    public List<long> PrefetchNext(string indexName, int count = 8)
    {
        var result = new List<long>(count);

        lock (_lock)
        {
            if (!_indexBuffers.TryGetValue(indexName, out var buffer))
                return result;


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




    public void Clear(string indexName)
    {
        lock (_lock)
        {
            if (_indexBuffers.TryGetValue(indexName, out var buffer))
                buffer.Clear();
        }
    }




    public void ClearAll()
    {
        lock (_lock)
        {
            foreach (var buffer in _indexBuffers.Values)
                buffer.Clear();
        }
    }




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
