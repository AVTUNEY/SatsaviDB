namespace SatsaviDB.IO;

/// <summary>
/// Represents file control op.
/// </summary>
public static class FileControlOp
{
    /// <summary>
    /// Gets lock state.
    /// </summary>
    public const int LockState = 1;
    /// <summary>
    /// Gets get lock proxy file.
    /// </summary>
    public const int GetLockProxyFile = 2;
    /// <summary>
    /// Gets set lock proxy file.
    /// </summary>
    public const int SetLockProxyFile = 3;
    /// <summary>
    /// Gets last errno.
    /// </summary>
    public const int LastErrno = 4;
    /// <summary>
    /// Gets size hint.
    /// </summary>
    public const int SizeHint = 5;
    /// <summary>
    /// Gets chunk size.
    /// </summary>
    public const int ChunkSize = 6;
    /// <summary>
    /// Gets file pointer.
    /// </summary>
    public const int FilePointer = 7;
    /// <summary>
    /// Gets sync omitted.
    /// </summary>
    public const int SyncOmitted = 8;
    /// <summary>
    /// Gets win32 av.
    /// </summary>
    public const int Win32AV = 9;
    /// <summary>
    /// Gets persist wal.
    /// </summary>
    public const int PersistWal = 10;
    /// <summary>
    /// Gets overwrite.
    /// </summary>
    public const int Overwrite = 11;
    /// <summary>
    /// Gets vfs name.
    /// </summary>
    public const int VfsName = 12;
    /// <summary>
    /// Gets power safe overwrite.
    /// </summary>
    public const int PowerSafeOverwrite = 13;
    /// <summary>
    /// Gets pragma.
    /// </summary>
    public const int Pragma = 14;
    /// <summary>
    /// Gets busy handler.
    /// </summary>
    public const int BusyHandler = 15;
    /// <summary>
    /// Gets temp filename.
    /// </summary>
    public const int TempFilename = 16;
    /// <summary>
    /// Gets mmap size.
    /// </summary>
    public const int MmapSize = 18;
    /// <summary>
    /// Gets trace.
    /// </summary>
    public const int Trace = 19;
    /// <summary>
    /// Gets has moved.
    /// </summary>
    public const int HasMoved = 20;
    /// <summary>
    /// Gets sync error.
    /// </summary>
    public const int SyncError = 21;
    /// <summary>
    /// Gets win32 get handle.
    /// </summary>
    public const int Win32GetHandle = 22;
    /// <summary>
    /// Gets win32 set handle.
    /// </summary>
    public const int Win32SetHandle = 23;
    /// <summary>
    /// Gets wal block.
    /// </summary>
    public const int WalBlock = 24;
    /// <summary>
    /// Gets zip vfs.
    /// </summary>
    public const int ZipVfs = 25;
    /// <summary>
    /// Gets rbu.
    /// </summary>
    public const int Rbu = 26;
    /// <summary>
    /// Gets vfs pointer.
    /// </summary>
    public const int VfsPointer = 27;
    /// <summary>
    /// Gets journal pointer.
    /// </summary>
    public const int JournalPointer = 28;
    /// <summary>
    /// Gets win32 get pointer.
    /// </summary>
    public const int Win32GetPointer = 29;
    /// <summary>
    /// Gets win32 set pointer.
    /// </summary>
    public const int Win32SetPointer = 30;
    /// <summary>
    /// Gets begin atomic write.
    /// </summary>
    public const int BeginAtomicWrite = 31;
    /// <summary>
    /// Gets commit atomic write.
    /// </summary>
    public const int CommitAtomicWrite = 32;
    /// <summary>
    /// Gets rollback atomic write.
    /// </summary>
    public const int RollbackAtomicWrite = 33;
    /// <summary>
    /// Gets lock timeout.
    /// </summary>
    public const int LockTimeout = 34;
    /// <summary>
    /// Gets data version.
    /// </summary>
    public const int DataVersion = 35;
    /// <summary>
    /// Gets size limit.
    /// </summary>
    public const int SizeLimit = 36;
    /// <summary>
    /// Gets ckpt done.
    /// </summary>
    public const int CkptDone = 37;
    /// <summary>
    /// Gets reserve bytes.
    /// </summary>
    public const int ReserveBytes = 38;
    /// <summary>
    /// Gets ckpt start.
    /// </summary>
    public const int CkptStart = 39;
    /// <summary>
    /// Gets external reader.
    /// </summary>
    public const int ExternalReader = 40;
    /// <summary>
    /// Gets cksum vfs enable.
    /// </summary>
    public const int CksumVfsEnable = 41;
    /// <summary>
    /// Gets reset cache.
    /// </summary>
    public const int ResetCache = 42;

    /// <summary>
    /// Gets db unchanged.
    /// </summary>
    public const int DbUnchanged = unchecked((int)0xca093fa0);

    /// <summary>
    /// Performs the no fault inject operation.
    /// </summary>
    public static bool NoFaultInject(int op) =>
        op == CommitAtomicWrite || op == LockTimeout ||
        op == CkptDone || op == CkptStart;
}

/// <summary>
/// Defines the supported device characteristics values.
/// </summary>
[Flags]
public enum DeviceCharacteristics : int
{
    /// <summary>
    /// Represents the none value.
    /// </summary>
    None = 0,
    /// <summary>
    /// Represents the atomic writes value.
    /// </summary>
    AtomicWrites = 0x00000001,
    /// <summary>
    /// Represents the atomic512 value.
    /// </summary>
    Atomic512 = 0x00000002,
    /// <summary>
    /// Represents the atomic1 k value.
    /// </summary>
    Atomic1K = 0x00000004,
    /// <summary>
    /// Represents the atomic2 k value.
    /// </summary>
    Atomic2K = 0x00000008,
    /// <summary>
    /// Represents the atomic4 k value.
    /// </summary>
    Atomic4K = 0x00000010,
    /// <summary>
    /// Represents the atomic8 k value.
    /// </summary>
    Atomic8K = 0x00000020,
    /// <summary>
    /// Represents the atomic16 k value.
    /// </summary>
    Atomic16K = 0x00000040,
    /// <summary>
    /// Represents the atomic32 k value.
    /// </summary>
    Atomic32K = 0x00000080,
    /// <summary>
    /// Represents the atomic64 k value.
    /// </summary>
    Atomic64K = 0x00000100,
    /// <summary>
    /// Represents the sequential value.
    /// </summary>
    Sequential = 0x00000200,
    /// <summary>
    /// Represents the safe append value.
    /// </summary>
    SafeAppend = 0x00000200,
    /// <summary>
    /// Represents the consistent finish on error value.
    /// </summary>
    ConsistentFinishOnError = 0x00000400,
    /// <summary>
    /// Represents the power safe overwrite value.
    /// </summary>
    PowerSafeOverwrite = 0x00001000,
    /// <summary>
    /// Represents the immutable value.
    /// </summary>
    Immutable = 0x00002000,
    /// <summary>
    /// Represents the batch atomic write value.
    /// </summary>
    BatchAtomicWrite = 0x00004000,
}

/// <summary>
/// Defines the supported sync flags values.
/// </summary>
[Flags]
public enum SyncFlags : int
{
    /// <summary>
    /// Represents the normal value.
    /// </summary>
    Normal = 0x00002,
    /// <summary>
    /// Represents the full value.
    /// </summary>
    Full = 0x00003,
    /// <summary>
    /// Represents the data only value.
    /// </summary>
    DataOnly = 0x00010,
}

/// <summary>
/// Defines the supported access type values.
/// </summary>
public enum AccessType : int
{
    /// <summary>
    /// Represents the exists value.
    /// </summary>
    Exists = 0,
    /// <summary>
    /// Represents the read write value.
    /// </summary>
    ReadWrite = 1,
    /// <summary>
    /// Represents the read value.
    /// </summary>
    Read = 2,
}
