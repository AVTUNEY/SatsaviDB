using System;

namespace SatsaviDB.Storage;


internal enum PagerState : byte
{

    Open = 0,

    Reader = 1,

    Writer_Locked = 2,

    Writer_CacheClean = 3,

    Writer_Dbmod = 4,

    Writer_Finished = 5,

    Error = 6,
}


internal enum JournalMode : int
{
    Query = -1,
    Delete = 0,
    Persist = 1,
    Off = 2,
    Truncate = 3,
    Memory = 4,
    Wal = 5,
}


[Flags]
internal enum PagerFlags : uint
{
    OmitJournal = 0x0001,
    Memory = 0x0002,

    SynchronousOff = 0x01,
    SynchronousNormal = 0x02,
    SynchronousFull = 0x03,
    SynchronousExtra = 0x04,
    SynchronousMask = 0x07,
    FullFsync = 0x08,
    CkptFullFsync = 0x10,
    CacheSpill = 0x20,
    FlagsMask = 0x38,
}


[Flags]
internal enum PagerGetFlags : byte
{
    None = 0,
    NoContent = 0x01,
    ReadOnly = 0x02,
}


internal enum LockingMode : int
{
    Query = -1,
    Normal = 0,
    Exclusive = 1,
}


internal sealed class PagerSavepoint
{
    public long JournalOffset;
    public long SubRecordOffset;
    public uint PageCount;
    public Bitvec InSavepoint;
    public int NSubRec;
    public string? Name;
    public Dictionary<uint, byte[]>? PageSnapshot;
    public long MemSize;

    public PagerSavepoint(uint nPage, long journalOffset)
    {
        PageCount = nPage;
        JournalOffset = journalOffset;
        InSavepoint = new Bitvec(nPage);
    }
}


internal static class DbHeader
{
    public const int MagicOffset = 0;
    public const int MagicLength = 16;
    public const string MagicString = "SatsaviDB v1.0";

    public const int PageSizeOffset = 16;
    public const int WriteVersionOffset = 18;
    public const int ReadVersionOffset = 19;
    public const int ReservedSpaceOffset = 20;
    public const int MaxEmbeddedFracOffset = 21;
    public const int MinEmbeddedFracOffset = 22;
    public const int MinLeafFracOffset = 23;
    public const int ChangeCounterOffset = 24;
    public const int DbSizeOffset = 28;
    public const int FreelistHeadOffset = 32;
    public const int FreelistCountOffset = 36;

    public const int SchemaCookieOffset = 40;
    public const int SchemaFormatOffset = 44;
    public const int CacheSizeOffset = 48;
    public const int LargestRootOffset = 52;
    public const int TextEncodingOffset = 56;
    public const int UserVersionOffset = 60;
    public const int IncrVacuumOffset = 64;
    public const int ApplicationIdOffset = 68;

    public const int VersionValidForOffset = 92;
    public const int SatsaviVersionOffset = 96;

    public const int HeaderSize = 100;


    public const uint DefaultPageSize = 4096;
    public const uint MinPageSize = 512;
    public const uint MaxPageSize = 65536;


    public const byte IndexInterior = 0x02;
    public const byte TableInterior = 0x05;
    public const byte IndexLeaf = 0x0a;
    public const byte TableLeaf = 0x0d;
}


internal static class JournalHeader
{

    public static readonly byte[] Magic = { 0xd9, 0xd5, 0x05, 0xf9, 0x20, 0xa1, 0x63, 0xd7 };
    public const int Size = 28;
    public const int MagicOffset = 0;
    public const int NRecOffset = 8;
    public const int RandomOffset = 12;
    public const int DbSizeOffset = 16;
    public const int SectorSizeOffset = 20;
    public const int PageSizeOffset = 24;
}
