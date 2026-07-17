using System;
using SatsaviDB.Types;

namespace SatsaviDB.Storage;

[Flags]
internal enum PageTypeFlags : byte
{
    IntKey = 0x01,
    ZeroData = 0x02,
    LeafData = 0x04,
    Leaf = 0x08,
}

internal struct CellInfo
{
    public long NKey;
    public int PayloadOffset;
    public uint NPayload;
    public ushort NLocal;
    public ushort NSize;
}

internal sealed class MemPage
{
    public bool IsInit;
    public bool IntKey;
    public bool IntKeyLeaf;
    public uint Pgno;

    public bool Leaf;
    public byte HdrOffset;
    public byte ChildPtrSize;
    public byte Max1BytePayload;
    public byte NOverflow;

    public ushort MaxLocal;
    public ushort MinLocal;
    public ushort CellOffset;
    public int NFree;
    public ushort NCell;
    public ushort MaskPage;

    public ushort[] AiOvfl = new ushort[4];
    public byte[]?[] ApOvfl = new byte[]?[4];

    public BtShared? Bt;
    public byte[]? Data;
    public PgHdr? DbPage;

    public PageTypeFlags Flags;
}

internal enum BtLockType : byte { Read = 1, Write = 2 }

internal sealed class BtLock
{
    public BTree? Btree;
    public uint ITable;
    public BtLockType ELock;
    public BtLock? Next;
}

internal sealed class BtShared
{
    public Pager? Pager;
    public MemPage? Page1;

    public OpenFlags OpenFlags;
    public bool AutoVacuum;
    public bool IncrVacuum;
    public bool DoTruncate;

    public TransactionState InTransaction;
    public byte Max1BytePayload;
    public BtSharedFlags BtsFlags;

    public ushort MaxLocal;
    public ushort MinLocal;
    public ushort MaxLeaf;
    public ushort MinLeaf;
    public uint PageSize;
    public uint UsableSize;
    public int NTransaction;
    public long SplitCount;

    public uint NPage;

    public Schema? BtSchema;
    public object? SchemaOwner;

    public int NRef;
    public BtShared? Next;
    public BtLock? PLock;
    public BTree? PWriter;
    public BtCursor? Cursors;

    public byte[]? TmpSpace;
    public int NPreformatSize;

    public readonly object Mutex = new();

    public Bitvec? HasContent;
}

[Flags]
internal enum BtSharedFlags : ushort
{
    ReadOnly = 0x0001,
    PageSizeFixed = 0x0002,
    SecureDelete = 0x0004,
    Overwrite = 0x0008,
    FastSecure = 0x000c,
    InitiallyEmpty = 0x0010,
    NoWal = 0x0020,
    Exclusive = 0x0040,
    Pending = 0x0080,
}

internal sealed partial class BTree
{
    public object? Db;
    public BtShared? Bt;
    public TransactionState InTrans;
    public bool Sharable;
    public bool Locked;
    public int WantToLock;
    public int NBackup;
    public uint IDataVersion;
    public BTree? Next;
    public BTree? Prev;

    public BtLock Lock = new();
}

internal enum TransactionState : byte
{
    None = 0,
    Read = 1,
    Write = 2,
}

internal sealed class BtCursor
{
    public CursorState EState;
    public CursorFlags CurFlags;
    public PagerGetFlags CurPagerFlags;
    public byte Hints;
    public int SkipNext;

    public BTree? Pbtree;
    public uint[]? AOverflow;

    public byte[]? SavedKey;
    public long NKey;

    public BtShared? Bt;
    public BtCursor? Next;
    public CellInfo Info;
    public uint PgnoRoot;
    public sbyte IPage;
    public bool CurIntKey;

    public ushort Ix;
    public ushort[] AiIdx = new ushort[BTreeConstants.MaxDepth - 1];
    public KeyInfo? PKeyInfo;

    public MemPage? PPage;
    public MemPage?[] ApPage = new MemPage?[BTreeConstants.MaxDepth - 1];

    public MemPage? CachedCellPage;
    public ushort CachedCellIndex;
    public int CachedCellOffset;
    public CellInfo CachedCellInfo;
    public bool HasCachedCellInfo;

    public const byte BTCF_WriteFlag = 0x01;
    public const byte BTCF_ValidNKey = 0x02;
    public const byte BTCF_ValidOvfl = 0x04;
    public const byte BTCF_AtLast = 0x08;
    public const byte BTCF_Incrblob = 0x10;
    public const byte BTCF_Multiple = 0x20;
    public const byte BTCF_Pinned = 0x40;
}

internal enum CursorState : byte
{
    Valid = 0,
    Invalid = 1,
    SkipNext = 2,
    RequireSeek = 3,
    Fault = 4,
}

[Flags]
internal enum CursorFlags : byte
{
    None = 0,
    Write = 0x01,
    ValidNKey = 0x02,
    ValidOvfl = 0x04,
    AtLast = 0x08,
    Incrblob = 0x10,
    Multiple = 0x20,
    Pinned = 0x40,
}

internal sealed class KeyInfo
{
    public TextEncoding Enc;
    public ushort NKeyField;
    public ushort NAllField;
    public string[]? CollNames;
    public byte[]? SortFlags;
    public BlobKeyComparison? Comparer;
}

internal delegate int BlobKeyComparison(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right);

internal struct BtreePayload
{

    public byte[]? PKey;
    public long NKey;
    public byte[]? PData;
    public int NData;
    public int NZero;

    public object[]? AMem;
    public ushort NMem;
}

[Flags]
internal enum BtreeInsertFlags
{
    None = 0,
    UseCurrentPosition = 1,
}

internal static class BTreeConstants
{
    public const int MaxDepth = 20;
    public const int MaxLocal = 65501;

    public const int FreePageCount = 0;
    public const int SchemaVersion = 1;
    public const int FileFormat = 2;
    public const int DefaultCache = 3;
    public const int LargestRoot = 4;
    public const int TextEncoding = 5;
    public const int UserVersion = 6;
    public const int IncrVacuum = 7;
    public const int ApplicationId = 8;
    public const int DataVersion = 15;

    public const int IntKey = 1;
    public const int BlobKey = 2;

    public const byte SavePosition = 0x02;
    public const byte AuxDelete = 0x04;
    public const byte Append = 0x08;
    public const byte Preformat = 0x80;

    public const byte PtrmapRootPage = 1;
    public const byte PtrmapFreePage = 2;
    public const byte PtrmapOverflow1 = 3;
    public const byte PtrmapOverflow2 = 4;
    public const byte PtrmapBtree = 5;

    public const int OmitJournal = 1;
    public const int Memory = 2;
    public const int Single = 4;
    public const int Unordered = 8;
}

internal class BtCursorPool
{
    private readonly Stack<BtCursor> _available = new();
    private readonly int _capacity;
    private int _allocCount;
    private int _reuseCount;

    internal BtCursorPool(int capacity = 64) => _capacity = capacity;

    internal BtCursor Rent()
    {
        if (_available.Count > 0)
        {
            _reuseCount++;
            return _available.Pop();
        }

        _allocCount++;
        return new BtCursor();
    }

    internal void Return(BtCursor cursor)
    {
        if (_available.Count >= _capacity)
            return;

        Reset(cursor);
        _available.Push(cursor);
    }

    private static void Reset(BtCursor cursor)
    {
        cursor.EState = CursorState.Invalid;
        cursor.CurFlags = CursorFlags.None;
        cursor.CurPagerFlags = 0;
        cursor.Hints = 0;
        cursor.SkipNext = 0;
        cursor.Pbtree = null;
        cursor.AOverflow = null;
        cursor.SavedKey = null;
        cursor.NKey = 0;
        cursor.Bt = null;
        cursor.Next = null;
        cursor.Info = default;
        cursor.PgnoRoot = 0;
        cursor.IPage = 0;
        cursor.CurIntKey = false;
        cursor.Ix = 0;
        cursor.PKeyInfo = null;
        cursor.PPage = null;
        cursor.CachedCellPage = null;
        cursor.CachedCellIndex = 0;
        cursor.CachedCellOffset = 0;
        cursor.CachedCellInfo = default;
        cursor.HasCachedCellInfo = false;

        Array.Clear(cursor.AiIdx, 0, cursor.AiIdx.Length);
        Array.Clear(cursor.ApPage, 0, cursor.ApPage.Length);
    }

    internal (int Available, int Allocations, int Reuses) GetStats()
        => (_available.Count, _allocCount, _reuseCount);

    internal void ResetStats()
    {
        _allocCount = 0;
        _reuseCount = 0;
    }
}
