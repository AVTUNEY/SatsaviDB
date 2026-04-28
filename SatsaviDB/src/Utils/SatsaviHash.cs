using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace SatsaviDB.Utils;


public sealed class SatsaviHash
{

    private const uint KnuthConst = 0x9E3779B1u;

    private HashElem?[] _table = Array.Empty<HashElem?>();
    private HashElem? _first;
    private int _count;

    public int Count => _count;


    public bool Insert(string key, object value)
    {
        ArgumentNullException.ThrowIfNull(key);

        if (_count >= 5 && _count > 2 * _table.Length)
            Rehash(Math.Max(8, _count * 2));

        uint h = Hash(key);
        if (_table.Length > 0)
        {
            var slot = (int)(h % (uint)_table.Length);
            HashElem? elem = FindInChain(_table[slot], key);
            if (elem is not null)
            {
                elem.Value = value;
                return false;
            }
        }

        var newElem = new HashElem(key, value, h);
        if (_table.Length == 0)
        {
            Rehash(8);
        }

        var bucket = (int)(h % (uint)_table.Length);
        newElem.Next = _table[bucket];
        if (_table[bucket] is not null) _table[bucket]!.Prev = newElem;
        _table[bucket] = newElem;


        newElem.NextAll = _first;
        if (_first is not null) _first.PrevAll = newElem;
        _first = newElem;

        _count++;
        return true;
    }


    public object? Remove(string key)
    {
        if (_table.Length == 0) return null;
        var slot = (int)(Hash(key) % (uint)_table.Length);
        HashElem? elem = FindInChain(_table[slot], key);
        if (elem is null) return null;


        if (elem.Prev is not null) elem.Prev.Next = elem.Next;
        else _table[slot] = elem.Next;
        if (elem.Next is not null) elem.Next.Prev = elem.Prev;


        if (elem.PrevAll is not null) elem.PrevAll.NextAll = elem.NextAll;
        else _first = elem.NextAll;
        if (elem.NextAll is not null) elem.NextAll.PrevAll = elem.PrevAll;

        _count--;
        return elem.Value;
    }


    public object? Find(string key)
    {
        if (_table.Length == 0) return null;
        var slot = (int)(Hash(key) % (uint)_table.Length);
        return FindInChain(_table[slot], key)?.Value;
    }

    public bool TryGetValue(string key, [NotNullWhen(true)] out object? value)
    {
        value = Find(key);
        return value is not null;
    }


    public void Clear()
    {
        _table = Array.Empty<HashElem?>();
        _first = null;
        _count = 0;
    }


    public IEnumerable<(string Key, object Value)> Entries()
    {
        var cur = _first;
        while (cur is not null)
        {
            yield return (cur.Key, cur.Value);
            cur = cur.NextAll;
        }
    }


    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint Hash(string key)
    {
        uint h = 0;
        foreach (var c in key)
        {

            h = h * KnuthConst ^ (uint)(c & 0xDF);
        }
        return h;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static HashElem? FindInChain(HashElem? chain, string key)
    {
        for (var e = chain; e is not null; e = e.Next)
        {
            if (string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase))
                return e;
        }
        return null;
    }

    private void Rehash(int newSize)
    {
        var newTable = new HashElem?[newSize];

        for (var e = _first; e is not null; e = e.NextAll)
        {
            var slot = (int)(e.HashCode % (uint)newSize);
            e.Prev = null;
            e.Next = newTable[slot];
            if (newTable[slot] is not null) newTable[slot]!.Prev = e;
            newTable[slot] = e;
        }

        _table = newTable;
    }


    private sealed class HashElem
    {
        public readonly string Key;
        public readonly uint HashCode;
        public object Value;


        public HashElem? Next;
        public HashElem? Prev;


        public HashElem? NextAll;
        public HashElem? PrevAll;

        public HashElem(string key, object value, uint hash)
        {
            Key = key;
            Value = value;
            HashCode = hash;
        }
    }
}
