using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Memory;
using System.Buffers;
using System.Runtime.CompilerServices;

namespace SatsaviDB.Execution;

[Flags]
internal enum MemFlags : ushort
{
    Undefined = 0x0000,
    Null = 0x0001,
    Str = 0x0002,
    Int = 0x0004,
    Real = 0x0008,
    Blob = 0x0010,
    IntReal = 0x0020,
    AffMask = 0x003f,
    FromBind = 0x0040,
    Cleared = 0x0100,
    Term = 0x0200,
    Zero = 0x0400,
    Subtype = 0x0800,
    TypeMask = 0x0dbf,
    Dyn = 0x1000,
    Static = 0x2000,
    Ephem = 0x4000,
    Agg = 0x8000,
}

internal struct Mem
{
    public long I;
    public double R;
    public byte[]? Z;
    public int N;
    public MemFlags Flags;
    public byte Enc;
    public byte ESubtype;

    public int NZero;
    public object? Obj;
    public Action<object?>? XDel;
    public SortedSet<long>? RowSet;
    public HashSet<long>? BloomFilter;
    public ulong SmallIntSetBits;
    public bool SmallIntSetValid;
    private bool _rowSetFromPool;

    public Mem() { Flags = MemFlags.Null; }

    public object? ToObject()
    {
        if ((Flags & MemFlags.Null) != 0) return null;
        if ((Flags & MemFlags.IntReal) != 0) return (double)I;
        if ((Flags & MemFlags.Int) != 0) return I;
        if ((Flags & MemFlags.Real) != 0) return R;
        if ((Flags & MemFlags.Str) != 0) return Z != null ? System.Text.Encoding.UTF8.GetString(Z, 0, N) : string.Empty;
        if ((Flags & MemFlags.Blob) != 0) return Z != null ? Z[..N] : Array.Empty<byte>();
        return null;
    }

    private const byte JsonSubtype = (byte)'J';

    internal readonly bool IsJson => (Flags & MemFlags.Subtype) != 0 && ESubtype == JsonSubtype && Z != null;

    internal void MarkJson()
    {
        Flags |= MemFlags.Subtype;
        ESubtype = JsonSubtype;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetNull()
    {
        Release();
        Flags = MemFlags.Null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetInt64(long v)
    {
        Release();
        I = v;
        Flags = MemFlags.Int;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetDouble(double v)
    {
        Release();
        R = v;
        Flags = MemFlags.Real;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetString(byte[] s, int len)
    {
        Release();
        Z = s;
        N = len;
        Flags = MemFlags.Str | MemFlags.Term;
        Enc = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBlob(byte[] b, int len)
    {
        Release();
        Z = b;
        N = len;
        Flags = MemFlags.Blob;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetStringSpan(ReadOnlySpan<byte> data)
    {
        data.CopyTo(PrepareOwnedBuffer(data.Length));
        Flags = MemFlags.Str | MemFlags.Term | MemFlags.Dyn;
        Enc = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void SetBlobSpan(ReadOnlySpan<byte> data)
    {
        data.CopyTo(PrepareOwnedBuffer(data.Length));
        Flags = MemFlags.Blob | MemFlags.Dyn;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> PrepareTextWrite(int length)
    {
        Span<byte> destination = PrepareOwnedBuffer(length);
        Flags = MemFlags.Str | MemFlags.Term | MemFlags.Dyn;
        Enc = 1;
        return destination;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal Span<byte> PrepareBlobWrite(int length)
    {
        Span<byte> destination = PrepareOwnedBuffer(length);
        Flags = MemFlags.Blob | MemFlags.Dyn;
        NZero = 0;
        return destination;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Span<byte> PrepareOwnedBuffer(int length)
    {
        byte[]? buffer = Z;
        if (buffer == null || buffer.Length < length || (Flags & MemFlags.Dyn) == 0)
        {
            Release();
            buffer = ArrayPool<byte>.Shared.Rent(length);
            Z = buffer;
            XDel = VdbeMem.s_returnByteArrayToSharedPool;
        }
        N = length;
        return buffer.AsSpan(0, length);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Release()
    {
        byte[]? buffer = Z;
        if (buffer != null)
        {
            if ((Flags & MemFlags.Dyn) != 0 && XDel != null)
                XDel(buffer);
            Z = null;
            N = 0;
        }
        else if ((Flags & (MemFlags.Str | MemFlags.Blob)) != 0)
        {
            N = 0;
        }
        XDel = null;
        Flags &= ~(MemFlags.Dyn | MemFlags.Static | MemFlags.Ephem);
    }

    public void ReleaseRowSet()
    {
        if (RowSet != null && _rowSetFromPool)
        {
            RowSetPool.Return(RowSet);
            RowSet = null;
            _rowSetFromPool = false;
        }
    }

    public void SetPooledRowSet(SortedSet<long> rowSet)
    {
        ReleaseRowSet();
        RowSet = rowSet;
        _rowSetFromPool = true;
    }

    public void ReleaseTransientCollections()
    {
        if (Obj is EphemeralStringSet stringSet)
            EphemeralSetPool.Return(stringSet);
        else if (Obj is PooledRowidList rowidList)
            PooledRowidListPool.Return(rowidList);
        else if (Obj is PooledRowidSet rowidSet)
            PooledRowidSetPool.Return(rowidSet);
        Obj = null;

        ReleaseRowSet();
        BloomFilter?.Clear();
        BloomFilter = null;
        SmallIntSetBits = 0;
        SmallIntSetValid = false;
    }

    public Mem ShallowCopy()
    {
        var m = new Mem
        {
            I = I,
            R = R,
            NZero = NZero,
            Z = Z,
            N = N,
            Flags = Flags & ~MemFlags.Dyn,
            Enc = Enc,
            ESubtype = ESubtype,
            Obj = Obj,
            XDel = XDel,
            RowSet = RowSet,
            BloomFilter = BloomFilter,
        };

        if ((m.Flags & MemFlags.Ephem) != 0 || (m.Flags & MemFlags.Static) != 0) { }
        else if ((m.Flags & MemFlags.Str) != 0 || (m.Flags & MemFlags.Blob) != 0)
            m.Flags |= MemFlags.Ephem;
        return m;
    }

    public static Mem CloneMem(Mem src)
    {
        var dst = new Mem
        {
            I = src.I,
            R = src.R,
            NZero = src.NZero,
            Flags = src.Flags & ~MemFlags.Dyn,
            Enc = src.Enc,
            ESubtype = src.ESubtype,
            Obj = src.Obj,
            XDel = src.XDel,
            RowSet = src.RowSet,
            BloomFilter = src.BloomFilter,
        };
        if (src.Z != null && src.N > 0)
        {
            var cloneBuf = ArrayPool<byte>.Shared.Rent(src.N);
            src.Z.AsSpan(0, src.N).CopyTo(cloneBuf);
            dst.Z = cloneBuf;
            dst.N = src.N;
            dst.XDel = VdbeMem.s_returnByteArrayToPool;
            dst.Flags |= MemFlags.Dyn;
        }
        return dst;
    }

    public Mem Clone() => CloneMem(this);
}

internal struct VdbeOp
{
    public Opcode Opcode;
    public P4Type P4Type;
    public ushort P5;
    public int P1;
    public int P2;
    public int P3;
    public P4Union P4;
}

internal struct P4Union
{
    public int I;
    public long I64;
    public double R;
    public string? Z;
    public byte[]? Blob;
    public object? P;
    public int[]? Ai;
    public SubProgram? PProgram;
    public object? PKeyInfo;
    public SatsaviDB.Functions.FuncDef? FuncCache;
}

internal enum CursorType : byte
{
    BTree = 0,
    Sorter = 1,
    VTab = 2,
    Pseudo = 3,
}

internal sealed class VdbeCursor
{
    public CursorType ECurType;
    public sbyte IDb;
    public bool NullRow;
    public bool DeferredMoveto;
    public bool IsTable;
    public bool IsEphemeral;
    public bool UseRandomRowid;
    public bool IsOrdered;
    public bool NoReuse;
    public ushort SeekHit;
    internal BtCursor? PBtCursor;
    public SorterState? PSorter;
    public object? PVCur;
    private EphemeralCursorStore? _ephemeralStore;
    public List<byte[]>? EphRows
    {
        get
        {
            _ephemeralStore?.ReadAllPendingRows();
            return _ephemeralStore?.Rows;
        }
        set
        {
            if (value == null)
                throw new InvalidOperationException("Release ephemeral cursor storage through ReleaseEphemeralRows.");
            if (_ephemeralStore == null)
                _ephemeralStore = EphemeralCursorStorePool.Rent(value);
            else
                _ephemeralStore.Rows = value;
        }
    }
    public List<RowFingerprint>? EphRowFingerprints
    {
        get => _ephemeralStore?.RowFingerprints;
        set
        {
            if (_ephemeralStore == null)
            {
                if (value == null) return;
                throw new InvalidOperationException("Ephemeral rows must be initialized before fingerprints.");
            }
            _ephemeralStore.RowFingerprints = value;
        }
    }
    public int EphReadIdx = -1;
    public int EphScanEnd = int.MaxValue;
    public HashSet<string>? EphValueSet
    {
        get => _ephemeralStore?.ValueSet;
        set
        {
            if (_ephemeralStore == null)
            {
                if (value == null) return;
                throw new InvalidOperationException("Ephemeral rows must be initialized before value sets.");
            }
            _ephemeralStore.ValueSet = value;
        }
    }
    public HashSet<RowFingerprint>? EphFingerprintSet
    {
        get => _ephemeralStore?.FingerprintSet;
        set
        {
            if (_ephemeralStore == null)
            {
                if (value == null) return;
                throw new InvalidOperationException("Ephemeral rows must be initialized before fingerprint sets.");
            }
            _ephemeralStore.FingerprintSet = value;
        }
    }
    public SatsaviDB.Compiler.IndexInfo? IndexData;
    public SatsaviDB.Compiler.IndexEntry PersistentIndexEntry;
    public bool HasPersistentIndexEntry;
    public long PersistentIndexRowid;
    public bool HasPersistentIndexRowid;
    public int IndexReadIdx;
    public int IndexReadEnd = -1;
    public bool UseMaterializedIndex;
    public int NativeCompositeSeekCount;
    public bool NativeCompositeMaterializationAttempted;
    public SatsaviDB.Compiler.FtsIndex? FtsTable;
    public IEnumerator<long>? FtsScanEnum;
    public SatsaviDB.Compiler.FtsMatches? FtsMatchRows;
    public long FtsCurrentRowid;
    public SatsaviDB.Compiler.RTreeIndex? RTreeTable;
    public IEnumerator<long>? RTreeScanEnum;
    public long RTreeCurrentRowid;
    internal PooledRowidList? RTreeMatchRowids;
    public int RTreeMatchIdx;
    public List<(string term, long doc, long cnt)>? Fts5VocabRows;
    public int Fts5VocabIdx;
    public object? PKeyInfo;
    public uint PgnoRoot;
    public long SeqCount;
    public CollatedCompoundRows? CompoundRows;
    public long AllocatedRowid;
    public bool HasAllocatedRowid;
    public uint CacheStatus;
    public int SeekResult;
    public uint IHdrOffset;
    public short NField;
    public ushort NHdrParsed;
    public long MovetoTarget;
    public uint[]? AOffset;
    public byte[]? ARow;
    public byte[]? ARowBuf;
    public uint PayloadSize;
    public uint SzRow;
    public uint[]? AType;
    public long[]? RowidExistsCacheKeys;
    public byte[]? RowidExistsCacheValues;
    public long[]? RowidPayloadCacheKeys;
    public byte[]?[]? RowidPayloadCacheRows;
    public RowidPayloadHeader?[]? RowidPayloadCacheHeaders;
    public long[]? RowidColumnCacheKeys;
    public Mem[]? RowidColumnCacheValues;
    public byte[]? RowidColumnCacheValid;
    public int RowidColumnCacheColumn = -1;
    public bool RowHeaderUsesPayloadCache;
    private uint[]? _ownedAType;
    private uint[]? _ownedAOffset;
    public long ReadCacheDataVersion = -1;
    internal BTree? ReadCacheBtree;
    internal long BtCursorContentVersion = -1;
    public byte[]? SmallRowidSet;
    public long SmallRowidSetBase;
    public int SmallRowidSetLength;
    public bool SmallRowidSetValid;
    public bool SmallRowidSetDense;
    public long CachedPayloadRowid;
    public bool HasCachedPayloadRowid;

    internal bool HoldsCurrentRow(uint cacheCounter) => CacheStatus == cacheCounter || HasCachedPayloadRowid;

    public int PseudoReg;

    internal void ReleaseEphemeralRows()
    {
        if (PVCur is JsonTableCursorState jsonState)
            jsonState.CloseDocument();

        var store = _ephemeralStore;
        _ephemeralStore = null;
        store?.Release();
    }

    internal void ShareEphemeralRowsFrom(VdbeCursor source)
    {
        if (ReferenceEquals(this, source))
            return;
        ReleaseEphemeralRows();
        _ephemeralStore = source._ephemeralStore?.AddReference();
    }

    internal int EphemeralStoreReferenceCount => _ephemeralStore?.ReferenceCount ?? 0;
    internal bool HasEphemeralStore => _ephemeralStore != null;
    internal int EphRowCount
    {
        get
        {
            _ephemeralStore?.ReadAllPendingRows();
            return _ephemeralStore?.RowCount ?? 0;
        }
    }

    internal bool HasEphemeralRow(int index) => _ephemeralStore?.HasRow(index) == true;

    internal void ReadEphemeralRowsOnDemand(SatsaviStatement source)
        => (_ephemeralStore ?? throw new InvalidOperationException("Ephemeral cursor is not open.")).PendingRows = source;

    internal RecursionQueue OpenRecursionQueue(int[] descending, string?[]? collations)
    {
        EphemeralCursorStore store = _ephemeralStore ?? throw new InvalidOperationException("Ephemeral cursor is not open.");
        return store.Queue ??= new RecursionQueue(descending, collations);
    }

    internal bool UsesEphemeralArena => _ephemeralStore?.Arena != null;
    internal EphemeralRecordArena EnableEphemeralArena()
        => (_ephemeralStore ?? throw new InvalidOperationException("Ephemeral cursor is not open."))
            .EnableArena();
    internal EphemeralRecordArena? EphemeralArena => _ephemeralStore?.Arena;
    internal void AttachEphemeralMemoryBudget(ExecutionMemoryBudget? budget)
        => _ephemeralStore?.AttachMemoryBudget(budget);
    internal ReadOnlySpan<byte> GetEphemeralRowSpan(int index)
        => (_ephemeralStore ?? throw new InvalidOperationException("Ephemeral cursor is not open."))
            .GetRowSpan(index);
    internal void ClearEphemeralRows()
        => _ephemeralStore?.ClearRows();
    internal void LoadEphemeralRow(int index)
    {
        if (_ephemeralStore == null)
            throw new InvalidOperationException("Ephemeral cursor is not open.");
        if (_ephemeralStore.Arena == null)
        {
            ARow = _ephemeralStore.Rows[index];
            return;
        }

        ReadOnlySpan<byte> record = _ephemeralStore.Arena.GetSpan(index);
        if (ARowBuf == null || ARowBuf.Length < record.Length)
            ARowBuf = new byte[Math.Max(record.Length, 64)];
        record.CopyTo(ARowBuf);
        ARow = ARowBuf;
    }

    internal void ReleaseSorter()
    {
        PSorter?.ReleaseBuffers();
        PSorter = null;
    }

    internal void UsePayloadHeader(RowidPayloadHeader header)
    {
        if (!RowHeaderUsesPayloadCache)
        {
            _ownedAType = AType;
            _ownedAOffset = AOffset;
        }
        AType = header.Types;
        AOffset = header.Offsets;
        NField = header.FieldCount;
        RowHeaderUsesPayloadCache = true;
    }

    internal void EnsureOwnedRowHeader()
    {
        if (!RowHeaderUsesPayloadCache)
            return;
        AType = _ownedAType;
        AOffset = _ownedAOffset;
        _ownedAType = null;
        _ownedAOffset = null;
        RowHeaderUsesPayloadCache = false;
    }

    internal void CloseBtreeCursor(BtCursorPool pool)
    {
        PBtCursor?.Close(pool);
        PBtCursor = null;
    }

    internal void ResetTransientState(BtCursorPool pool)
    {
        CloseBtreeCursor(pool);
        ReleaseSorter();
        ReleaseEphemeralRows();
        FtsScanEnum?.Dispose();
        RTreeScanEnum?.Dispose();
        if (RTreeMatchRowids != null)
        {
            PooledRowidListPool.Return(RTreeMatchRowids);
            RTreeMatchRowids = null;
        }

        if (PVCur is IDisposable disposableState)
            disposableState.Dispose();

        ECurType = CursorType.BTree;
        NullRow = true;
        DeferredMoveto = false;
        IsTable = false;
        IsEphemeral = false;
        UseRandomRowid = false;
        IsOrdered = false;
        NoReuse = false;
        SeekHit = 0;
        PVCur = null;
        IndexData = null;
        PersistentIndexEntry = default;
        HasPersistentIndexEntry = false;
        PersistentIndexRowid = 0;
        HasPersistentIndexRowid = false;
        IndexReadIdx = 0;
        IndexReadEnd = -1;
        UseMaterializedIndex = false;
        NativeCompositeSeekCount = 0;
        NativeCompositeMaterializationAttempted = false;
        CompoundRows = null;
        FtsTable = null;
        FtsScanEnum = null;
        FtsMatchRows = null;
        FtsCurrentRowid = 0;
        RTreeTable = null;
        RTreeScanEnum = null;
        RTreeCurrentRowid = 0;
        RTreeMatchIdx = 0;
        Fts5VocabRows = null;
        Fts5VocabIdx = 0;
        PKeyInfo = null;
        PgnoRoot = 0;
        SeqCount = 0;
        AllocatedRowid = 0;
        HasAllocatedRowid = false;
        CacheStatus = uint.MaxValue;
        SeekResult = 0;
        IHdrOffset = 0;
        NField = 0;
        NHdrParsed = 0;
        MovetoTarget = 0;
        ARow = null;
        PayloadSize = 0;
        SzRow = 0;
        if (RowidExistsCacheValues != null)
            Array.Clear(RowidExistsCacheValues);
        if (RowidPayloadCacheKeys != null)
            Array.Clear(RowidPayloadCacheKeys);
        if (RowidPayloadCacheRows != null)
            Array.Clear(RowidPayloadCacheRows);
        if (RowidPayloadCacheHeaders != null)
            Array.Clear(RowidPayloadCacheHeaders);
        ClearRowidColumnCache();
        EnsureOwnedRowHeader();
        ReadCacheDataVersion = -1;
        ReadCacheBtree = null;
        BtCursorContentVersion = -1;
        if (SmallRowidSet != null)
            Array.Clear(SmallRowidSet);
        SmallRowidSetBase = 0;
        SmallRowidSetLength = 0;
        SmallRowidSetValid = false;
        SmallRowidSetDense = false;
        CachedPayloadRowid = 0;
        HasCachedPayloadRowid = false;
        PseudoReg = 0;
    }

    internal void ClearRowidColumnCache()
    {
        if (RowidColumnCacheValues != null && RowidColumnCacheValid != null)
        {
            for (int i = 0; i < RowidColumnCacheValid.Length; i++)
            {
                if (RowidColumnCacheValid[i] != 0)
                    RowidColumnCacheValues[i].Release();
            }
            Array.Clear(RowidColumnCacheValid);
        }
        if (RowidColumnCacheKeys != null)
            Array.Clear(RowidColumnCacheKeys);
        RowidColumnCacheColumn = -1;
    }

    internal void InvalidateRowidColumnCache(long rowid)
    {
        var keys = RowidColumnCacheKeys;
        var values = RowidColumnCacheValues;
        var valid = RowidColumnCacheValid;
        if (keys == null || values == null || valid == null)
            return;
        int slot = (int)((ulong)rowid & (uint)(keys.Length - 1));
        if (valid[slot] == 0 || keys[slot] != rowid)
            return;
        values[slot].Release();
        valid[slot] = 0;
        keys[slot] = 0;
    }
}

internal sealed class RowidPayloadHeader
{
    internal RowidPayloadHeader(uint[] types, uint[] offsets, short fieldCount)
    {
        Types = types;
        Offsets = offsets;
        FieldCount = fieldCount;
    }

    internal uint[] Types { get; }
    internal uint[] Offsets { get; }
    internal short FieldCount { get; }
}

internal sealed class VdbeCursorArrayPool
{
    private sealed class CursorArrayPool
    {
        private readonly Stack<VdbeCursor[]> _pool = new();
        private readonly int _size;

        internal CursorArrayPool(int size) => _size = size;

        internal VdbeCursor[] Rent()
        {
            if (_pool.TryPop(out var arr))
                return arr;

            arr = new VdbeCursor[_size];
            for (int i = 0; i < arr.Length; i++)
                arr[i] = new VdbeCursor();
            return arr;
        }

        internal void Return(VdbeCursor[] arr)
        {
            if (_pool.Count < 4)
                _pool.Push(arr);
        }
    }

    private readonly Dictionary<int, CursorArrayPool> _pools = new();
    private readonly object _lock = new();

    internal VdbeCursor[] Rent(int size)
    {
        if (size <= 0)
            return Array.Empty<VdbeCursor>();

        lock (_lock)
        {
            if (!_pools.TryGetValue(size, out var pool))
            {
                pool = new CursorArrayPool(size);
                _pools[size] = pool;
            }

            return pool.Rent();
        }
    }

    internal void Return(VdbeCursor[] arr)
    {
        if (arr.Length == 0)
            return;

        lock (_lock)
        {
            if (_pools.TryGetValue(arr.Length, out var pool))
                pool.Return(arr);
        }
    }
}

internal readonly struct RowFingerprint : IEquatable<RowFingerprint>
{
    public readonly ulong A;
    public readonly ulong B;
    public readonly int Count;

    public RowFingerprint(ulong a, ulong b, int count)
    {
        A = a;
        B = b;
        Count = count;
    }

    public bool Equals(RowFingerprint other) => A == other.A && B == other.B && Count == other.Count;

    public override bool Equals(object? obj) => obj is RowFingerprint other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            ulong h = A ^ (B * 0x9E3779B185EBCA87UL) ^ (uint)Count;
            h ^= h >> 32;
            return (int)h;
        }
    }
}

internal sealed class SorterState
{
    private const int MaxRetainedMemElements = 131_072;
    private const int MaxRetainedIntElements = 262_144;
    private const int MaxRetainedPayloadBytes = 256 * 1024;
    private static readonly System.Buffers.ArrayPool<Mem> s_memPool =
        System.Buffers.ArrayPool<Mem>.Create(maxArrayLength: MaxRetainedMemElements, maxArraysPerBucket: 8);
    private static readonly System.Buffers.ArrayPool<int> s_intPool =
        System.Buffers.ArrayPool<int>.Create(maxArrayLength: MaxRetainedIntElements, maxArraysPerBucket: 8);
    private static readonly System.Buffers.ArrayPool<byte> s_bytePool =
        System.Buffers.ArrayPool<byte>.Create(maxArrayLength: MaxRetainedPayloadBytes, maxArraysPerBucket: 4_096);

    private SorterSpillState? _spill;
    private long _estimatedBufferBytes;
    private int _spilledRowCount;
    private ExecutionMemoryBudget? _memoryBudget;
    private long _reservedRowBytes;

    public Mem[] Buf = Array.Empty<Mem>();
    public int[] SortedIdx = Array.Empty<int>();
    public int RowCount = 0;
    public int Stride = 0;
    public int NOrderBy = 0;
    public bool[] Desc = Array.Empty<bool>();
    public string?[]? Collations = null;
    public int ReadIdx = -1;
    private bool _ownDesc = false;

    public bool UseExternalSort = false;
    public int? ExternalSortLimit = null;
    public bool ProjectFirstKeyAsData = false;
    public bool MaterializeMergedOutput = true;

    public TopKHeap? TopKHeapInstance = null;

    public void EnsureCapacity(int rowsNeeded, int stride)
    {
        if (Stride != 0 && Stride != stride)
        {
            ReleaseBuffers();
        }
        Stride = stride;
        int needed = checked(rowsNeeded * stride);
        if (Buf.Length < needed)
        {
            int newLen = Math.Max(needed, Buf.Length == 0 ? Math.Max(64, stride * 16) : Buf.Length * 2);
            var fresh = s_memPool.Rent(newLen);
            int copyLen = RowCount * stride;
            if (copyLen > 0) Buf.AsSpan(0, copyLen).CopyTo(fresh);
            if (fresh.Length > copyLen)
                Array.Clear(fresh, copyLen, fresh.Length - copyLen);
            if (Buf.Length > 0)
                ReturnMemArray(Buf);
            Buf = fresh;
        }
    }

    public void AddRow(Mem[] aMem, int srcBase, int n)
    {
        long rowBytes = EstimateRowBytes(aMem, srcBase, n);
        _memoryBudget?.Reserve(rowBytes, "sort row");
        _reservedRowBytes += rowBytes;
        try
        {
            EnsureCapacity(RowCount + 1, n);
            int dst = RowCount * n;
            for (int k = 0; k < n; k++)
                SorterCloneOrAliasInto(Buf, dst, k, aMem, srcBase);
            RowCount++;
            _estimatedBufferBytes += rowBytes;
        }
        catch
        {
            _memoryBudget?.Release(rowBytes);
            _reservedRowBytes -= rowBytes;
            throw;
        }
        if (!ExternalSortLimit.HasValue &&
            GlobalConfig.Instance.ExternalSortThreshold > 0 &&
            _estimatedBufferBytes >= GlobalConfig.Instance.ExternalSortThreshold)
        {
            SpillCurrentRun();
        }
    }

    public void CopyRowInto(int rowIndex, Mem[] aMem, int srcBase, int n)
    {
        EnsureCapacity(rowIndex + 1, n);
        int dst = rowIndex * n;
        long oldBytes = rowIndex < RowCount ? EstimateRowBytes(Buf, dst, n) : 0;
        long newBytes = EstimateRowBytes(aMem, srcBase, n);
        long delta = newBytes - oldBytes;
        if (delta > 0)
            _memoryBudget?.Reserve(delta, "sort row replacement");
        try
        {
            for (int k = 0; k < n; k++)
                SorterCloneOrAliasInto(Buf, dst, k, aMem, srcBase);
            if (delta < 0)
                _memoryBudget?.Release(-delta);
            _reservedRowBytes += delta;
        }
        catch
        {
            if (delta > 0)
                _memoryBudget?.Release(delta);
            throw;
        }
    }

    public void RemoveLastRow()
    {
        if (RowCount <= 0 || Stride <= 0)
            return;

        RowCount--;
        int start = RowCount * Stride;
        long rowBytes = EstimateRowBytes(Buf, start, Stride);
        for (int i = 0; i < Stride; i++)
            SorterReleaseMem(ref Buf[start + i]);
        _memoryBudget?.Release(rowBytes);
        _reservedRowBytes -= rowBytes;
    }

    private static void SorterCloneInto(ref Mem dst, in Mem src)
    {
        var prev = dst.Z;
        var prevFlags = dst.Flags;
        dst = new Mem
        {
            I = src.I,
            R = src.R,
            NZero = src.NZero,
            Flags = src.Flags & ~MemFlags.Dyn,
            Enc = src.Enc,
            ESubtype = src.ESubtype,
        };
        if (src.Z != null && src.N > 0)
        {
            var buf = s_bytePool.Rent(src.N);
            src.Z.AsSpan(0, src.N).CopyTo(buf);
            dst.Z = buf;
            dst.N = src.N;
            dst.Flags |= MemFlags.Dyn;
        }
        if (prev != null && (prevFlags & MemFlags.Dyn) != 0)
        {
            ReturnPayload(prev);
        }
    }

    private static void SorterCloneOrAliasInto(
        Mem[] destination,
        int destinationBase,
        int column,
        Mem[] source,
        int sourceBase)
    {
        ref Mem dst = ref destination[destinationBase + column];
        ref Mem src = ref source[sourceBase + column];
        if (src.Z != null && src.N > 0)
        {
            MemFlags payloadType = src.Flags & (MemFlags.Str | MemFlags.Blob);
            for (int prior = 0; prior < column; prior++)
            {
                ref Mem priorSource = ref source[sourceBase + prior];
                if (!ReferenceEquals(src.Z, priorSource.Z) ||
                    src.N != priorSource.N ||
                    payloadType != (priorSource.Flags & (MemFlags.Str | MemFlags.Blob)))
                {
                    continue;
                }

                SorterReleaseMem(ref dst);
                Mem owner = destination[destinationBase + prior];
                dst = owner;
                dst.Flags &= ~MemFlags.Dyn;
                return;
            }
        }

        SorterCloneInto(ref dst, in src);
    }

    private static void SorterReleaseMem(ref Mem m)
    {
        if (m.Z != null && (m.Flags & MemFlags.Dyn) != 0)
        {
            ReturnPayload(m.Z);
        }
        m = default;
    }

    public Span<Mem> Row(int idx)
        => _spill?.IsMerged == true
            ? _spill.ReadRow(idx)
            : Buf.AsSpan(idx * Stride, Stride);

    internal bool ReusesRowBuffer => _spill?.IsMerged == true;

    internal string? CollationOf(int column)
        => Collations != null && column < Collations.Length ? Collations[column] : null;

    internal int SpillRunCount => _spill?.TotalRunCount ?? 0;

    public void CompleteSort()
    {
        if (_spill == null)
        {
            EnsureSortedIdx();
            var comparer = new Infrastructure.Common.SorterComparer(
                Buf, Stride, NOrderBy, Desc, Collations);
            Array.Sort(SortedIdx, 0, RowCount, comparer);
            ReadIdx = -1;
            return;
        }

        if (RowCount > 0)
            SpillCurrentRun();
        _spill.CompleteMerge(_spilledRowCount, MaterializeMergedOutput);
        RowCount = _spilledRowCount;
        if (Buf.Length > 0)
        {
            ReturnMemArray(Buf);
            Buf = Array.Empty<Mem>();
        }
        if (SortedIdx.Length > 0)
        {
            ReturnIntArray(SortedIdx);
            SortedIdx = Array.Empty<int>();
        }
        ReadIdx = -1;
    }

    public void Reset()
    {
        if (_spill != null)
        {
            ReleaseSpill();
        }
        else
        {
            int n = RowCount * Stride;
            for (int i = 0; i < n; i++) SorterReleaseMem(ref Buf[i]);
        }
        RowCount = 0;
        ReadIdx = -1;
        TopKHeapInstance?.Release();
        TopKHeapInstance = null;
        UseExternalSort = false;
        ExternalSortLimit = null;
        ProjectFirstKeyAsData = false;
        ReleaseRowReservation();
    }

    public void EnsureSortedIdx()
    {
        if (SortedIdx.Length < RowCount)
        {
            if (SortedIdx.Length > 0)
                ReturnIntArray(SortedIdx);
            SortedIdx = s_intPool.Rent(Math.Max(RowCount, 16));
        }
        for (int i = 0; i < RowCount; i++) SortedIdx[i] = i;
    }

    private void ReturnBuf()
    {
        if (Buf.Length > 0)
        {
            int n = RowCount * Stride;
            for (int i = 0; i < n; i++) SorterReleaseMem(ref Buf[i]);
            ReturnMemArray(Buf);
            Buf = Array.Empty<Mem>();
        }
        RowCount = 0;
    }

    public void ReleaseBuffers()
    {
        TopKHeapInstance?.Release();
        TopKHeapInstance = null;
        ReleaseSpill();
        ReturnBuf();
        if (SortedIdx.Length > 0)
        {
            ReturnIntArray(SortedIdx);
            SortedIdx = Array.Empty<int>();
        }
        if (Desc.Length > 0 && _ownDesc)
        {
            SortComparisonBufferPool.ReturnBoolArray(Desc);
            Desc = Array.Empty<bool>();
            _ownDesc = false;
        }
        Stride = 0;
        ReleaseRowReservation();
    }

    internal int CompareRows(ReadOnlySpan<Mem> left, ReadOnlySpan<Mem> right)
    {
        for (int column = 0; column < NOrderBy && column < left.Length && column < right.Length; column++)
        {
            string? collation = Collations != null && column < Collations.Length
                ? Collations[column]
                : null;
            int comparison = VdbeMem.Compare(left[column], right[column], collation);
            if (comparison != 0)
                return Desc.Length > column && Desc[column] ? -comparison : comparison;
        }
        return 0;
    }

    private void SpillCurrentRun()
    {
        if (RowCount == 0)
            return;

        EnsureSortedIdx();
        var comparer = new Infrastructure.Common.SorterComparer(
            Buf, Stride, NOrderBy, Desc, Collations);
        Array.Sort(SortedIdx, 0, RowCount, comparer);
        _spill ??= new SorterSpillState(this, Stride);
        _spill.AddRun(Buf, SortedIdx, RowCount);
        _spilledRowCount = checked(_spilledRowCount + RowCount);

        int used = RowCount * Stride;
        for (int i = 0; i < used; i++)
            SorterReleaseMem(ref Buf[i]);
        RowCount = 0;
        _estimatedBufferBytes = 0;
        ReleaseRowReservation();
    }

    private void ReleaseSpill()
    {
        _spill?.Dispose();
        _spill = null;
        RowCount = 0;
        _spilledRowCount = 0;
        _estimatedBufferBytes = 0;
    }

    private static long EstimateRowBytes(Mem[] values, int start, int count)
    {
        long bytes = (long)count * 64;
        for (int i = 0; i < count; i++)
            bytes += Math.Max(values[start + i].N, 0);
        return bytes;
    }

    private static void ReturnMemArray(Mem[] array)
    {
        if (array.Length <= MaxRetainedMemElements)
            s_memPool.Return(array, clearArray: false);
    }

    private static void ReturnIntArray(int[] array)
    {
        if (array.Length <= MaxRetainedIntElements)
            s_intPool.Return(array, clearArray: false);
    }

    private static void ReturnPayload(byte[] array)
    {
        if (array.Length <= MaxRetainedPayloadBytes)
            s_bytePool.Return(array, clearArray: false);
    }

    public void SetPooledDesc(bool[] pooledDesc)
    {
        if (Desc.Length > 0 && _ownDesc)
        {
            SortComparisonBufferPool.ReturnBoolArray(Desc);
        }
        Desc = pooledDesc;
        _ownDesc = true;
    }

    internal void AttachMemoryBudget(ExecutionMemoryBudget? budget)
    {
        if (_reservedRowBytes != 0)
            throw new InvalidOperationException("Cannot replace a sorter memory budget while rows are retained.");
        _memoryBudget = budget;
    }

    private void ReleaseRowReservation()
    {
        _memoryBudget?.Release(_reservedRowBytes);
        _reservedRowBytes = 0;
    }
}

internal sealed class VdbeFrame
{
    public Vdbe? V;
    public VdbeFrame? PParent;
    public VdbeOp[]? AOp;
    public Mem[]? AMem;
    public VdbeCursor[]? ApCsr;
    public byte[]? AOnce;
    public object? Token;
    public long LastRowid;
    public int NCursor;
    public int Pc;
    public int NOp;
    public int NMem;
    public int NChildMem;
    public int NChildCsr;
    public long NChange;
    public long NDbChange;
}

internal sealed class SubProgram
{
    public VdbeOp[] AOp = Array.Empty<VdbeOp>();
    public int NOp;
    public int NMem;
    public int NCsr;
    public byte[]? AOnce;
    public object? Token;
    public SubProgram? PNext;
}

internal enum VdbeState : byte
{
    Init = 0,
    Ready = 1,
    Run = 2,
    Halt = 3,
}

internal sealed class VdbeObjectPool
{
    private const int MaxPoolSize = 32;
    private readonly Stack<Vdbe> _pool = new();
    private readonly object _lock = new();
    private Vdbe? _fastSlot;

    internal Vdbe Rent()
    {
        var fast = Interlocked.Exchange(ref _fastSlot, null);
        if (fast != null)
            return fast;

        lock (_lock)
        {
            return _pool.Count > 0 ? _pool.Pop() : new Vdbe();
        }
    }

    internal void Return(Vdbe vdbe)
    {
        vdbe.Db = null;
        vdbe.Btree = null;
        vdbe.ApArg = null;
        vdbe.PResultRow = null;
        vdbe.ZErrMsg = null;
        vdbe.PFrame = null;
        vdbe.PDelFrame = null;
        vdbe.TriggerParams = null;
        vdbe.OwnerObjectPool = null;
        vdbe.EVdbeState = VdbeState.Halt;

        if (Interlocked.CompareExchange(ref _fastSlot, vdbe, null) == null)
            return;

        lock (_lock)
        {
            if (_pool.Count < MaxPoolSize)
                _pool.Push(vdbe);
        }
    }
}

internal enum RowChangeCounting : byte
{
    None,
    Inserts,
    Deletes,
}

internal sealed class Vdbe
{
    internal static readonly Vdbe Detached = new() { EVdbeState = VdbeState.Halt };

    public object? Db;
    internal BTree? Btree;
    public int NVar;
    public int NMem;
    public int NCursor;
    public uint CacheCtr;
    public int Pc;
    public int Rc;
    public long NChange;
    public int IStatement;
    public long ICurrentTime;

    public Mem[] AMem = Array.Empty<Mem>();
    public Mem[] AVar = Array.Empty<Mem>();
    public Mem[]? ApArg;
    public VdbeCursor[] ApCsr = Array.Empty<VdbeCursor>();

    public VdbeOp[] AOp = Array.Empty<VdbeOp>();
    public int NOp;
    public int NOpAlloc;

    public Mem[]? AColName;
    public Mem[]? PResultRow;
    public string? ZErrMsg;

    public ushort NResColumn;
    public byte ErrorAction;
    public byte MinWriteFileFormat;
    public byte PrepFlags;
    public VdbeState EVdbeState;
    public bool NoAutoCommit;
    public bool ReadOnly;
    public bool BIsReader;
    public RowChangeCounting CountedRowChanges;
    public bool SkipsStatementJournal;
    public bool ChangesSchema;
    public bool HasEphemeralCursors;
    public bool HasSorterCursors;

    public string? ZSql;

    public VdbeFrame? PFrame;
    public VdbeFrame? PDelFrame;
    public int NFrame;

    public SubProgram? PProgram;


    public Mem[]? TriggerParams;
    internal BtCursorPool CursorPool = new(capacity: 64);
    internal VdbeCursorArrayPool CursorArrayPool = new();
    internal VdbeRegisterPool RegPool = new();
    internal VdbeObjectPool CloneObjectPool = new();
    internal VdbeObjectPool? OwnerObjectPool;

    public Dictionary<int, SatsaviDB.Compiler.SortMetadata>? SortMetadata;

    public Mem Reg(int idx) => AMem[idx];

    public VdbeCursor? Cursor(int i)
        => (i >= 0 && i < ApCsr.Length) ? ApCsr[i] : null;

    public void ReturnRegistersToPool()
    {
        if (AMem.Length > 0)
        {
            RegPool.Return(AMem);
            AMem = Array.Empty<Mem>();
        }

        if (AVar.Length > 0)
        {
            RegPool.Return(AVar);
            AVar = Array.Empty<Mem>();
        }
    }

    public void ReturnCursorArrayToPool()
    {
        if (ApCsr.Length > 0)
        {
            CursorArrayPool.Return(ApCsr);
            ApCsr = Array.Empty<VdbeCursor>();
        }
    }

    public Vdbe CloneTemplate()
    {
        var clone = CloneObjectPool.Rent();
        clone.NVar = NVar;
        clone.NMem = NMem;
        clone.NCursor = NCursor;
        clone.CacheCtr = 0;
        clone.Pc = 0;
        clone.Rc = 0;
        clone.NChange = 0;
        clone.IStatement = 0;
        clone.ICurrentTime = 0;
        clone.AOp = AOp;
        clone.NOp = NOp;
        clone.NOpAlloc = NOpAlloc;
        clone.AColName = AColName;
        clone.PResultRow = null;
        clone.ZErrMsg = null;
        clone.NResColumn = NResColumn;
        clone.ErrorAction = ErrorAction;
        clone.MinWriteFileFormat = MinWriteFileFormat;
        clone.PrepFlags = PrepFlags;
        clone.EVdbeState = VdbeState.Init;
        clone.NoAutoCommit = false;
        clone.ReadOnly = ReadOnly;
        clone.BIsReader = BIsReader;
        clone.CountedRowChanges = CountedRowChanges;
        clone.SkipsStatementJournal = SkipsStatementJournal;
        clone.ChangesSchema = ChangesSchema;
        clone.HasEphemeralCursors = HasEphemeralCursors;
        clone.HasSorterCursors = HasSorterCursors;
        clone.ZSql = ZSql;
        clone.PFrame = null;
        clone.PDelFrame = null;
        clone.NFrame = 0;
        clone.PProgram = PProgram;
        clone.TriggerParams = null;
        clone.SortMetadata = SortMetadata;
        clone.RegPool = RegPool;
        clone.CursorPool = CursorPool;
        clone.CursorArrayPool = CursorArrayPool;
        clone.CloneObjectPool = CloneObjectPool;
        clone.OwnerObjectPool = CloneObjectPool;

        if (clone.AMem.Length != AMem.Length || clone.AVar.Length != AVar.Length)
        {
            clone.ReturnRegistersToPool();
            clone.AMem = clone.RegPool.Rent(AMem.Length);
            clone.AVar = clone.RegPool.Rent(AVar.Length);
        }
        Array.Fill(clone.AMem, new Mem());
        Array.Fill(clone.AVar, new Mem());

        if (clone.ApCsr.Length != ApCsr.Length)
        {
            clone.ReturnCursorArrayToPool();
            clone.ApCsr = clone.CursorArrayPool.Rent(ApCsr.Length);
        }

        return clone;
    }

    internal void ReturnObjectToPool()
    {
        var pool = OwnerObjectPool;
        if (pool != null)
            pool.Return(this);
    }
}
