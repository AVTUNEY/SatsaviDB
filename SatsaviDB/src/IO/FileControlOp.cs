namespace SatsaviDB.IO;


public static class FileControlOp
{
    public const int LockState = 1;
    public const int GetLockProxyFile = 2;
    public const int SetLockProxyFile = 3;
    public const int LastErrno = 4;
    public const int SizeHint = 5;
    public const int ChunkSize = 6;
    public const int FilePointer = 7;
    public const int SyncOmitted = 8;
    public const int Win32AV = 9;
    public const int PersistWal = 10;
    public const int Overwrite = 11;
    public const int VfsName = 12;
    public const int PowerSafeOverwrite = 13;
    public const int Pragma = 14;
    public const int BusyHandler = 15;
    public const int TempFilename = 16;
    public const int MmapSize = 18;
    public const int Trace = 19;
    public const int HasMoved = 20;
    public const int SyncError = 21;
    public const int Win32GetHandle = 22;
    public const int Win32SetHandle = 23;
    public const int WalBlock = 24;
    public const int ZipVfs = 25;
    public const int Rbu = 26;
    public const int VfsPointer = 27;
    public const int JournalPointer = 28;
    public const int Win32GetPointer = 29;
    public const int Win32SetPointer = 30;
    public const int BeginAtomicWrite = 31;
    public const int CommitAtomicWrite = 32;
    public const int RollbackAtomicWrite = 33;
    public const int LockTimeout = 34;
    public const int DataVersion = 35;
    public const int SizeLimit = 36;
    public const int CkptDone = 37;
    public const int ReserveBytes = 38;
    public const int CkptStart = 39;
    public const int ExternalReader = 40;
    public const int CksumVfsEnable = 41;
    public const int ResetCache = 42;

    public const int DbUnchanged = unchecked((int)0xca093fa0);


    public static bool NoFaultInject(int op) =>
        op == CommitAtomicWrite || op == LockTimeout ||
        op == CkptDone || op == CkptStart;
}


[Flags]
public enum DeviceCharacteristics : int
{
    None = 0,
    AtomicWrites = 0x00000001,
    Atomic512 = 0x00000002,
    Atomic1K = 0x00000004,
    Atomic2K = 0x00000008,
    Atomic4K = 0x00000010,
    Atomic8K = 0x00000020,
    Atomic16K = 0x00000040,
    Atomic32K = 0x00000080,
    Atomic64K = 0x00000100,
    Sequential = 0x00000200,
    SafeAppend = 0x00000200,
    ConsistentFinishOnError = 0x00000400,
    PowerSafeOverwrite = 0x00001000,
    Immutable = 0x00002000,
    BatchAtomicWrite = 0x00004000,
}


[Flags]
public enum SyncFlags : int
{
    Normal = 0x00002,
    Full = 0x00003,
    DataOnly = 0x00010,
}


public enum AccessType : int
{
    Exists = 0,
    ReadWrite = 1,
    Read = 2,
}
