using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Common;

namespace SatsaviDB.Types;

internal readonly struct LogEst : IEquatable<LogEst>, IComparable<LogEst>
{
    private readonly short Value;
    public LogEst(short v) => Value = v;

    public static implicit operator LogEst(short v) => new(v);
    public static implicit operator short(LogEst le) => le.Value;

    public static LogEst operator +(LogEst a, LogEst b) => new((short)(a.Value + b.Value));
    public static LogEst operator -(LogEst a, LogEst b) => new((short)(a.Value - b.Value));

    public bool Equals(LogEst other) => Value == other.Value;
    public int CompareTo(LogEst other) => Value.CompareTo(other.Value);
    public override bool Equals(object? obj) => obj is LogEst le && Equals(le);
    public override int GetHashCode() => Value.GetHashCode();
    public override string ToString() => $"LogEst({Value})";
}

internal struct Token
{
    public int Offset;
    public int Length;
    public bool IsEmpty => Length == 0;

    private ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> source) => source.Slice(Offset, Length);

    public string ToString(ReadOnlySpan<byte> source) =>
        System.Text.Encoding.UTF8.GetString(Slice(source));

    public override string ToString() => $"Token(off={Offset}, len={Length})";
}

internal sealed class Schema
{

    public int SchemaVersion;

    public int IVersion;

    public SchemaFlags Flags;

    public TextEncoding Encoding;

    public readonly SatsaviHash TableHash = new();

    public readonly SatsaviHash IndexHash = new();

    public readonly SatsaviHash TriggerHash = new();

    public readonly SatsaviHash FKeyHash = new();
}

[Flags]
internal enum SchemaFlags : ushort
{
    None = 0,
    SchemaLoaded = 0x0001,
    UnresetViews = 0x0002,
    Empty = 0x0004,
}

internal sealed class Db
{

    public string Name = string.Empty;

    public Schema? Schema;

    public byte SafetyLevel;

    public bool IsInMemory;
}

internal sealed class LookasideSlot
{
    public LookasideSlot? Next = null;
    public byte[]? Buffer = null;
}

internal sealed class Lookaside
{
    public bool Enabled;
    public bool MallocOnly;
    public ushort SmallSize;
    public int MaxSize;
    public uint Hits;
    public uint Misses;
    public uint OomFrees;
    internal LookasideSlot? SmallFree = null;
    internal LookasideSlot? Free = null;
}

internal sealed class BusyHandler
{
    public Func<object?, int, bool>? Callback;
    public object? Arg;
    public int NExpiry;
    public int Count;

    public bool Invoke(int nTry) =>
        Callback is null || Callback(Arg, nTry);
}

internal sealed class VarNameList
{
    private int[] _data = Array.Empty<int>();
    private int _used;

    public int Count { get; private set; }

    public void Add(ReadOnlySpan<byte> name, int id)
    {

        int nameWords = (name.Length + 4) / 4;
        int needed = _used + 3 + nameWords;
        EnsureCapacity(needed);

        int start = _used;
        _data[start] = 0;
        _data[start + 1] = name.Length;
        _data[start + 2] = id;

        Span<byte> dst = System.Runtime.InteropServices.MemoryMarshal
            .AsBytes(_data.AsSpan(start + 3, nameWords));
        name.CopyTo(dst);
        dst[name.Length] = 0;

        if (_used > 0) _data[0] = start;
        _used = needed;
        Count++;
    }

    public int Find(ReadOnlySpan<byte> name)
    {
        if (_used == 0) return 0;
        int i = 3;
        while (i < _used)
        {
            int len = _data[i + 1];
            int id = _data[i + 2];
            int nameWords = (len + 4) / 4;
            Span<byte> stored = System.Runtime.InteropServices.MemoryMarshal
                .AsBytes(_data.AsSpan(i + 3, nameWords));
            if (stored.Slice(0, len).SequenceEqual(name)) return id;
            int next = _data[i];
            if (next == 0) break;
            i = next;
        }
        return 0;
    }

    private void EnsureCapacity(int needed)
    {
        if (_data.Length >= needed) return;
        int newLen = Math.Max(needed, _data.Length * 2 + 16);
        Array.Resize(ref _data, newLen);
    }
}

internal sealed class FuncDefHash
{
    private const int Size = 23;
    private readonly object?[] _buckets = new object?[Size];

    public void Insert(string name, object funcDef)
    {
        int h = HashName(name);
        _buckets[h] = funcDef;
    }

    public object? Find(string name)
    {
        int h = HashName(name);
        return _buckets[h];
    }

    private static int HashName(string name)
    {
        uint h = 0;
        foreach (var c in name)
        {
            h = h * 31 + (uint)(c & 0xDF);
        }
        return (int)(h % Size);
    }
}

