namespace SatsaviDB;

/// <summary>
/// Defines the supported result code values.
/// </summary>
public enum ResultCode : int
{
    /// <summary>
    /// Represents the ok value.
    /// </summary>
    OK = 0,
    /// <summary>
    /// Represents the error value.
    /// </summary>
    Error = 1,
    /// <summary>
    /// Represents the internal value.
    /// </summary>
    Internal = 2,
    /// <summary>
    /// Represents the perm value.
    /// </summary>
    Perm = 3,
    /// <summary>
    /// Represents the abort value.
    /// </summary>
    Abort = 4,
    /// <summary>
    /// Represents the busy value.
    /// </summary>
    Busy = 5,
    /// <summary>
    /// Represents the locked value.
    /// </summary>
    Locked = 6,
    /// <summary>
    /// Represents the no mem value.
    /// </summary>
    NoMem = 7,
    /// <summary>
    /// Represents the read only value.
    /// </summary>
    ReadOnly = 8,
    /// <summary>
    /// Represents the interrupt value.
    /// </summary>
    Interrupt = 9,
    /// <summary>
    /// Represents the io err value.
    /// </summary>
    IoErr = 10,
    /// <summary>
    /// Represents the corrupt value.
    /// </summary>
    Corrupt = 11,
    /// <summary>
    /// Represents the not found value.
    /// </summary>
    NotFound = 12,
    /// <summary>
    /// Represents the full value.
    /// </summary>
    Full = 13,
    /// <summary>
    /// Represents the cant open value.
    /// </summary>
    CantOpen = 14,
    /// <summary>
    /// Represents the protocol value.
    /// </summary>
    Protocol = 15,
    /// <summary>
    /// Represents the empty value.
    /// </summary>
    Empty = 16,
    /// <summary>
    /// Represents the schema value.
    /// </summary>
    Schema = 17,
    /// <summary>
    /// Represents the too big value.
    /// </summary>
    TooBig = 18,
    /// <summary>
    /// Represents the constraint value.
    /// </summary>
    Constraint = 19,
    /// <summary>
    /// Represents the mismatch value.
    /// </summary>
    Mismatch = 20,
    /// <summary>
    /// Represents the misuse value.
    /// </summary>
    Misuse = 21,
    /// <summary>
    /// Represents the no lfs value.
    /// </summary>
    NoLfs = 22,
    /// <summary>
    /// Represents the auth value.
    /// </summary>
    Auth = 23,
    /// <summary>
    /// Represents the format value.
    /// </summary>
    Format = 24,
    /// <summary>
    /// Represents the range value.
    /// </summary>
    Range = 25,
    /// <summary>
    /// Represents the not adb value.
    /// </summary>
    NotADb = 26,
    /// <summary>
    /// Represents the notice value.
    /// </summary>
    Notice = 27,
    /// <summary>
    /// Represents the warning value.
    /// </summary>
    Warning = 28,
    /// <summary>
    /// Represents the row value.
    /// </summary>
    Row = 100,
    /// <summary>
    /// Represents the done value.
    /// </summary>
    Done = 101,
}

/// <summary>
/// Represents extended result code.
/// </summary>
public static class ExtendedResultCode
{

    /// <summary>
    /// Gets error missing coll seq.
    /// </summary>
    public const int ErrorMissingCollSeq = (int)ResultCode.Error | (1 << 8);
    /// <summary>
    /// Gets error retry.
    /// </summary>
    public const int ErrorRetry = (int)ResultCode.Error | (2 << 8);
    /// <summary>
    /// Gets error snapshot.
    /// </summary>
    public const int ErrorSnapshot = (int)ResultCode.Error | (3 << 8);

    /// <summary>
    /// Gets io err read.
    /// </summary>
    public const int IoErrRead = (int)ResultCode.IoErr | (1 << 8);
    /// <summary>
    /// Gets io err short read.
    /// </summary>
    public const int IoErrShortRead = (int)ResultCode.IoErr | (2 << 8);
    /// <summary>
    /// Gets io err write.
    /// </summary>
    public const int IoErrWrite = (int)ResultCode.IoErr | (3 << 8);
    /// <summary>
    /// Gets io err fsync.
    /// </summary>
    public const int IoErrFsync = (int)ResultCode.IoErr | (4 << 8);
    /// <summary>
    /// Gets io err dir fsync.
    /// </summary>
    public const int IoErrDirFsync = (int)ResultCode.IoErr | (5 << 8);
    /// <summary>
    /// Gets io err truncate.
    /// </summary>
    public const int IoErrTruncate = (int)ResultCode.IoErr | (6 << 8);
    /// <summary>
    /// Gets io err fstat.
    /// </summary>
    public const int IoErrFstat = (int)ResultCode.IoErr | (7 << 8);
    /// <summary>
    /// Gets io err unlock.
    /// </summary>
    public const int IoErrUnlock = (int)ResultCode.IoErr | (8 << 8);
    /// <summary>
    /// Gets io err rd lock.
    /// </summary>
    public const int IoErrRdLock = (int)ResultCode.IoErr | (9 << 8);
    /// <summary>
    /// Gets io err delete.
    /// </summary>
    public const int IoErrDelete = (int)ResultCode.IoErr | (10 << 8);
    /// <summary>
    /// Gets io err blocked.
    /// </summary>
    public const int IoErrBlocked = (int)ResultCode.IoErr | (11 << 8);
    /// <summary>
    /// Gets io err no mem.
    /// </summary>
    public const int IoErrNoMem = (int)ResultCode.IoErr | (12 << 8);
    /// <summary>
    /// Gets io err access.
    /// </summary>
    public const int IoErrAccess = (int)ResultCode.IoErr | (13 << 8);
    /// <summary>
    /// Gets io err check reserved lock.
    /// </summary>
    public const int IoErrCheckReservedLock = (int)ResultCode.IoErr | (14 << 8);
    /// <summary>
    /// Gets io err lock.
    /// </summary>
    public const int IoErrLock = (int)ResultCode.IoErr | (15 << 8);
    /// <summary>
    /// Gets io err close.
    /// </summary>
    public const int IoErrClose = (int)ResultCode.IoErr | (16 << 8);
    /// <summary>
    /// Gets io err dir close.
    /// </summary>
    public const int IoErrDirClose = (int)ResultCode.IoErr | (17 << 8);
    /// <summary>
    /// Gets io err shm open.
    /// </summary>
    public const int IoErrShmOpen = (int)ResultCode.IoErr | (18 << 8);
    /// <summary>
    /// Gets io err shm size.
    /// </summary>
    public const int IoErrShmSize = (int)ResultCode.IoErr | (19 << 8);
    /// <summary>
    /// Gets io err shm lock.
    /// </summary>
    public const int IoErrShmLock = (int)ResultCode.IoErr | (20 << 8);
    /// <summary>
    /// Gets io err shm map.
    /// </summary>
    public const int IoErrShmMap = (int)ResultCode.IoErr | (21 << 8);
    /// <summary>
    /// Gets io err seek.
    /// </summary>
    public const int IoErrSeek = (int)ResultCode.IoErr | (22 << 8);
    /// <summary>
    /// Gets io err delete no ent.
    /// </summary>
    public const int IoErrDeleteNoEnt = (int)ResultCode.IoErr | (23 << 8);
    /// <summary>
    /// Gets io err mmap.
    /// </summary>
    public const int IoErrMmap = (int)ResultCode.IoErr | (24 << 8);
    /// <summary>
    /// Gets io err get temp path.
    /// </summary>
    public const int IoErrGetTempPath = (int)ResultCode.IoErr | (25 << 8);
    /// <summary>
    /// Gets io err conv path.
    /// </summary>
    public const int IoErrConvPath = (int)ResultCode.IoErr | (26 << 8);
    /// <summary>
    /// Gets io err vnode.
    /// </summary>
    public const int IoErrVnode = (int)ResultCode.IoErr | (27 << 8);
    /// <summary>
    /// Gets io err auth.
    /// </summary>
    public const int IoErrAuth = (int)ResultCode.IoErr | (28 << 8);
    /// <summary>
    /// Gets io err begin atomic.
    /// </summary>
    public const int IoErrBeginAtomic = (int)ResultCode.IoErr | (29 << 8);
    /// <summary>
    /// Gets io err commit atomic.
    /// </summary>
    public const int IoErrCommitAtomic = (int)ResultCode.IoErr | (30 << 8);
    /// <summary>
    /// Gets io err rollback atomic.
    /// </summary>
    public const int IoErrRollbackAtomic = (int)ResultCode.IoErr | (31 << 8);
    /// <summary>
    /// Gets io err data.
    /// </summary>
    public const int IoErrData = (int)ResultCode.IoErr | (32 << 8);
    /// <summary>
    /// Gets io err corrupt fs.
    /// </summary>
    public const int IoErrCorruptFs = (int)ResultCode.IoErr | (33 << 8);
    /// <summary>
    /// Gets io err in page.
    /// </summary>
    public const int IoErrInPage = (int)ResultCode.IoErr | (34 << 8);

    /// <summary>
    /// Gets locked shared cache.
    /// </summary>
    public const int LockedSharedCache = (int)ResultCode.Locked | (1 << 8);
    /// <summary>
    /// Gets locked vtab.
    /// </summary>
    public const int LockedVtab = (int)ResultCode.Locked | (2 << 8);

    /// <summary>
    /// Gets busy recovery.
    /// </summary>
    public const int BusyRecovery = (int)ResultCode.Busy | (1 << 8);
    /// <summary>
    /// Gets busy snapshot.
    /// </summary>
    public const int BusySnapshot = (int)ResultCode.Busy | (2 << 8);
    /// <summary>
    /// Gets busy timeout.
    /// </summary>
    public const int BusyTimeout = (int)ResultCode.Busy | (3 << 8);

    /// <summary>
    /// Gets cant open no temp dir.
    /// </summary>
    public const int CantOpenNoTempDir = (int)ResultCode.CantOpen | (1 << 8);
    /// <summary>
    /// Gets cant open is dir.
    /// </summary>
    public const int CantOpenIsDir = (int)ResultCode.CantOpen | (2 << 8);
    /// <summary>
    /// Gets cant open full path.
    /// </summary>
    public const int CantOpenFullPath = (int)ResultCode.CantOpen | (3 << 8);
    /// <summary>
    /// Gets cant open conv path.
    /// </summary>
    public const int CantOpenConvPath = (int)ResultCode.CantOpen | (4 << 8);
    /// <summary>
    /// Gets cant open symlink.
    /// </summary>
    public const int CantOpenSymlink = (int)ResultCode.CantOpen | (6 << 8);

    /// <summary>
    /// Gets corrupt vtab.
    /// </summary>
    public const int CorruptVtab = (int)ResultCode.Corrupt | (1 << 8);
    /// <summary>
    /// Gets corrupt sequence.
    /// </summary>
    public const int CorruptSequence = (int)ResultCode.Corrupt | (2 << 8);
    /// <summary>
    /// Gets corrupt index.
    /// </summary>
    public const int CorruptIndex = (int)ResultCode.Corrupt | (3 << 8);

    /// <summary>
    /// Gets read only recovery.
    /// </summary>
    public const int ReadOnlyRecovery = (int)ResultCode.ReadOnly | (1 << 8);
    /// <summary>
    /// Gets read only cant lock.
    /// </summary>
    public const int ReadOnlyCantLock = (int)ResultCode.ReadOnly | (2 << 8);
    /// <summary>
    /// Gets read only rollback.
    /// </summary>
    public const int ReadOnlyRollback = (int)ResultCode.ReadOnly | (3 << 8);
    /// <summary>
    /// Gets read only db moved.
    /// </summary>
    public const int ReadOnlyDbMoved = (int)ResultCode.ReadOnly | (4 << 8);
    /// <summary>
    /// Gets read only cant init.
    /// </summary>
    public const int ReadOnlyCantInit = (int)ResultCode.ReadOnly | (5 << 8);
    /// <summary>
    /// Gets read only directory.
    /// </summary>
    public const int ReadOnlyDirectory = (int)ResultCode.ReadOnly | (6 << 8);

    /// <summary>
    /// Gets abort rollback.
    /// </summary>
    public const int AbortRollback = (int)ResultCode.Abort | (2 << 8);

    /// <summary>
    /// Gets constraint check.
    /// </summary>
    public const int ConstraintCheck = (int)ResultCode.Constraint | (1 << 8);
    /// <summary>
    /// Gets constraint commit hook.
    /// </summary>
    public const int ConstraintCommitHook = (int)ResultCode.Constraint | (2 << 8);
    /// <summary>
    /// Gets constraint foreign key.
    /// </summary>
    public const int ConstraintForeignKey = (int)ResultCode.Constraint | (3 << 8);
    /// <summary>
    /// Gets constraint function.
    /// </summary>
    public const int ConstraintFunction = (int)ResultCode.Constraint | (4 << 8);
    /// <summary>
    /// Gets constraint not null.
    /// </summary>
    public const int ConstraintNotNull = (int)ResultCode.Constraint | (5 << 8);
    /// <summary>
    /// Gets constraint primary key.
    /// </summary>
    public const int ConstraintPrimaryKey = (int)ResultCode.Constraint | (6 << 8);
    /// <summary>
    /// Gets constraint trigger.
    /// </summary>
    public const int ConstraintTrigger = (int)ResultCode.Constraint | (7 << 8);
    /// <summary>
    /// Gets constraint unique.
    /// </summary>
    public const int ConstraintUnique = (int)ResultCode.Constraint | (8 << 8);
    /// <summary>
    /// Gets constraint vtab.
    /// </summary>
    public const int ConstraintVtab = (int)ResultCode.Constraint | (9 << 8);
    /// <summary>
    /// Gets constraint row id.
    /// </summary>
    public const int ConstraintRowId = (int)ResultCode.Constraint | (10 << 8);
    /// <summary>
    /// Gets constraint pinned.
    /// </summary>
    public const int ConstraintPinned = (int)ResultCode.Constraint | (11 << 8);
    /// <summary>
    /// Gets constraint data type.
    /// </summary>
    public const int ConstraintDataType = (int)ResultCode.Constraint | (12 << 8);

    /// <summary>
    /// Gets notice recover wal.
    /// </summary>
    public const int NoticeRecoverWal = (int)ResultCode.Notice | (1 << 8);
    /// <summary>
    /// Gets notice recover rollback.
    /// </summary>
    public const int NoticeRecoverRollback = (int)ResultCode.Notice | (2 << 8);
    /// <summary>
    /// Gets notice rbu.
    /// </summary>
    public const int NoticeRbu = (int)ResultCode.Notice | (3 << 8);

    /// <summary>
    /// Gets warning auto index.
    /// </summary>
    public const int WarningAutoIndex = (int)ResultCode.Warning | (1 << 8);

    /// <summary>
    /// Gets auth user.
    /// </summary>
    public const int AuthUser = (int)ResultCode.Auth | (1 << 8);

    /// <summary>
    /// Gets ok load permanently.
    /// </summary>
    public const int OkLoadPermanently = (int)ResultCode.OK | (1 << 8);

    /// <summary>
    /// Performs the primary operation.
    /// </summary>
    public static ResultCode Primary(int extendedCode) => (ResultCode)(extendedCode & 0xFF);
}

