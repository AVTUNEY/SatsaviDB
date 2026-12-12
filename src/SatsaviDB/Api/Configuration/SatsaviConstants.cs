namespace SatsaviDB;

/// <summary>
/// Defines the supported open flags values.
/// </summary>
[Flags]
public enum OpenFlags : int
{
    /// <summary>
    /// Represents the read only value.
    /// </summary>
    ReadOnly = 0x00000001,
    /// <summary>
    /// Represents the read write value.
    /// </summary>
    ReadWrite = 0x00000002,
    /// <summary>
    /// Represents the create value.
    /// </summary>
    Create = 0x00000004,
    /// <summary>
    /// Represents the delete on close value.
    /// </summary>
    DeleteOnClose = 0x00000008,
    /// <summary>
    /// Represents the exclusive value.
    /// </summary>
    Exclusive = 0x00000010,
    /// <summary>
    /// Represents the auto proxy value.
    /// </summary>
    AutoProxy = 0x00000020,
    /// <summary>
    /// Represents the uri value.
    /// </summary>
    Uri = 0x00000040,
    /// <summary>
    /// Represents the memory value.
    /// </summary>
    Memory = 0x00000080,
    /// <summary>
    /// Represents the main db value.
    /// </summary>
    MainDb = 0x00000100,
    /// <summary>
    /// Represents the temp db value.
    /// </summary>
    TempDb = 0x00000200,
    /// <summary>
    /// Represents the transient db value.
    /// </summary>
    TransientDb = 0x00000400,
    /// <summary>
    /// Represents the main journal value.
    /// </summary>
    MainJournal = 0x00000800,
    /// <summary>
    /// Represents the temp journal value.
    /// </summary>
    TempJournal = 0x00001000,
    /// <summary>
    /// Represents the sub journal value.
    /// </summary>
    SubJournal = 0x00002000,
    /// <summary>
    /// Represents the super journal value.
    /// </summary>
    SuperJournal = 0x00004000,
    /// <summary>
    /// Represents the no mutex value.
    /// </summary>
    NoMutex = 0x00008000,
    /// <summary>
    /// Represents the full mutex value.
    /// </summary>
    FullMutex = 0x00010000,
    /// <summary>
    /// Represents the shared cache value.
    /// </summary>
    SharedCache = 0x00020000,
    /// <summary>
    /// Represents the private cache value.
    /// </summary>
    PrivateCache = 0x00040000,
    /// <summary>
    /// Represents the wal value.
    /// </summary>
    Wal = 0x00080000,
    /// <summary>
    /// Represents the no follow value.
    /// </summary>
    NoFollow = 0x01000000,
    /// <summary>
    /// Represents the ex res code value.
    /// </summary>
    ExResCode = 0x02000000,
}

internal enum TextEncoding : byte
{
    Utf8 = 1,
    Utf16LE = 2,
    Utf16BE = 3,
    Utf16 = 4,
    Any = 5,
    Utf16Aligned = 8,
}

internal enum JournalMode : int
{
    Delete = 0,
    Persist = 1,
    Memory = 2,
    Wal = 3,
    Off = 4,
    Truncate = 5,
}

/// <summary>
/// Defines the supported lock type values.
/// </summary>
public enum LockType : int
{
    /// <summary>
    /// Represents the none value.
    /// </summary>
    None = 0,
    /// <summary>
    /// Represents the shared value.
    /// </summary>
    Shared = 1,
    /// <summary>
    /// Represents the reserved value.
    /// </summary>
    Reserved = 2,
    /// <summary>
    /// Represents the pending value.
    /// </summary>
    Pending = 3,
    /// <summary>
    /// Represents the exclusive value.
    /// </summary>
    Exclusive = 4,
    /// <summary>
    /// Represents the unknown value.
    /// </summary>
    Unknown = 255,
}

internal enum TransactionType : int
{
    None = 0,
    Deferred = 1,
    Immediate = 2,
    Exclusive = 3,
}

internal enum AuthorizerAction : int
{
    CreateIndex = 1,
    CreateTable = 2,
    CreateTempIndex = 3,
    CreateTempTable = 4,
    CreateTempTrigger = 5,
    CreateTempView = 6,
    CreateTrigger = 7,
    CreateView = 8,
    Delete = 9,
    DropIndex = 10,
    DropTable = 11,
    DropTempIndex = 12,
    DropTempTable = 13,
    DropTempTrigger = 14,
    DropTempView = 15,
    DropTrigger = 16,
    DropView = 17,
    Insert = 18,
    Pragma = 19,
    Read = 20,
    Select = 21,
    Transaction = 22,
    Update = 23,
    Attach = 24,
    Detach = 25,
    AlterTable = 26,
    Reindex = 27,
    Analyze = 28,
    CreateVTable = 29,
    DropVTable = 30,
    Function = 31,
    Savepoint = 32,
    Copy = 0,
    Recursive = 33,
}

internal enum AuthorizerReturn : int
{
    Ok = 0,
    Deny = 1,
    Ignore = 2,
}

[Flags]
internal enum DbFlags : uint
{
    None = 0,
    WriteSchema = 0x00000001,
    LegacyFileFmt = 0x00000002,
    FullColNames = 0x00000004,
    FullFSync = 0x00000008,
    CkptFullFSync = 0x00000010,
    CacheSpill = 0x00000020,
    ShortColNames = 0x00000040,
    TrustedSchema = 0x00000080,
    NullCallback = 0x00000100,
    IgnoreChecks = 0x00000200,
    ReadUncommitted = 0x00000400,
    NoCkptOnClose = 0x00000800,
    ReverseOrder = 0x00001000,
    RecTriggers = 0x00002000,
    ForeignKeys = 0x00004000,
    AutoIndex = 0x00008000,
    LoadExtension = 0x00010000,
    LoadExtFunc = 0x00020000,
    EnableTrigger = 0x00040000,
    DqsDml = 0x00080000,
    DqsDdl = 0x00100000,
    EnableView = 0x00200000,
    Legacy = 0x00400000,
    Expr = 0x00800000,
    SchemaChange = 0x01000000,
    Checkpoint = 0x02000000,
    PreferBuiltin = 0x04000000,
    Trigger = 0x08000000,
}

internal static class SchemaTableNames
{
    public const string Master = "satsavi_master";
    public const string TempMaster = "satsavi_temp_master";
    public const string Schema = "satsavi_schema";
    public const string TempSchema = "satsavi_temp_schema";
    public const string Sequence = "satsavi_sequence";
    public const string StatTable1 = "satsavi_stat1";
    public const string StatTable2 = "satsavi_stat2";
    public const string StatTable3 = "satsavi_stat3";
    public const string StatTable4 = "satsavi_stat4";
}

internal static class InternalColumnNames
{
    public const string Rowid = "rowid";
    public const string Oid = "oid";
    public const string Docid = "docid";
}

internal static class FileFormatVersion
{
    public const int Baseline = 4;
    public const int TriggersAndVirtualTables = 5;
    public const int IntegerPrimaryKeyRowidRule = 6;
    public const int CollatedIndexOrder = 7;
    public const int Current = CollatedIndexOrder;
}

internal static class PageType
{
    public const byte InteriorIndex = 2;
    public const byte InteriorTable = 5;
    public const byte LeafIndex = 10;
    public const byte LeafTable = 13;
}

