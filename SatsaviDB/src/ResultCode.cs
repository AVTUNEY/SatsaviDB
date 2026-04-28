namespace SatsaviDB;


public enum ResultCode : int
{
    OK = 0,
    Error = 1,
    Internal = 2,
    Perm = 3,
    Abort = 4,
    Busy = 5,
    Locked = 6,
    NoMem = 7,
    ReadOnly = 8,
    Interrupt = 9,
    IoErr = 10,
    Corrupt = 11,
    NotFound = 12,
    Full = 13,
    CantOpen = 14,
    Protocol = 15,
    Empty = 16,
    Schema = 17,
    TooBig = 18,
    Constraint = 19,
    Mismatch = 20,
    Misuse = 21,
    NoLfs = 22,
    Auth = 23,
    Format = 24,
    Range = 25,
    NotADb = 26,
    Notice = 27,
    Warning = 28,
    Row = 100,
    Done = 101,
}


public static class ExtendedResultCode
{

    public const int ErrorMissingCollSeq = (int)ResultCode.Error | (1 << 8);
    public const int ErrorRetry = (int)ResultCode.Error | (2 << 8);
    public const int ErrorSnapshot = (int)ResultCode.Error | (3 << 8);


    public const int IoErrRead = (int)ResultCode.IoErr | (1 << 8);
    public const int IoErrShortRead = (int)ResultCode.IoErr | (2 << 8);
    public const int IoErrWrite = (int)ResultCode.IoErr | (3 << 8);
    public const int IoErrFsync = (int)ResultCode.IoErr | (4 << 8);
    public const int IoErrDirFsync = (int)ResultCode.IoErr | (5 << 8);
    public const int IoErrTruncate = (int)ResultCode.IoErr | (6 << 8);
    public const int IoErrFstat = (int)ResultCode.IoErr | (7 << 8);
    public const int IoErrUnlock = (int)ResultCode.IoErr | (8 << 8);
    public const int IoErrRdLock = (int)ResultCode.IoErr | (9 << 8);
    public const int IoErrDelete = (int)ResultCode.IoErr | (10 << 8);
    public const int IoErrBlocked = (int)ResultCode.IoErr | (11 << 8);
    public const int IoErrNoMem = (int)ResultCode.IoErr | (12 << 8);
    public const int IoErrAccess = (int)ResultCode.IoErr | (13 << 8);
    public const int IoErrCheckReservedLock = (int)ResultCode.IoErr | (14 << 8);
    public const int IoErrLock = (int)ResultCode.IoErr | (15 << 8);
    public const int IoErrClose = (int)ResultCode.IoErr | (16 << 8);
    public const int IoErrDirClose = (int)ResultCode.IoErr | (17 << 8);
    public const int IoErrShmOpen = (int)ResultCode.IoErr | (18 << 8);
    public const int IoErrShmSize = (int)ResultCode.IoErr | (19 << 8);
    public const int IoErrShmLock = (int)ResultCode.IoErr | (20 << 8);
    public const int IoErrShmMap = (int)ResultCode.IoErr | (21 << 8);
    public const int IoErrSeek = (int)ResultCode.IoErr | (22 << 8);
    public const int IoErrDeleteNoEnt = (int)ResultCode.IoErr | (23 << 8);
    public const int IoErrMmap = (int)ResultCode.IoErr | (24 << 8);
    public const int IoErrGetTempPath = (int)ResultCode.IoErr | (25 << 8);
    public const int IoErrConvPath = (int)ResultCode.IoErr | (26 << 8);
    public const int IoErrVnode = (int)ResultCode.IoErr | (27 << 8);
    public const int IoErrAuth = (int)ResultCode.IoErr | (28 << 8);
    public const int IoErrBeginAtomic = (int)ResultCode.IoErr | (29 << 8);
    public const int IoErrCommitAtomic = (int)ResultCode.IoErr | (30 << 8);
    public const int IoErrRollbackAtomic = (int)ResultCode.IoErr | (31 << 8);
    public const int IoErrData = (int)ResultCode.IoErr | (32 << 8);
    public const int IoErrCorruptFs = (int)ResultCode.IoErr | (33 << 8);
    public const int IoErrInPage = (int)ResultCode.IoErr | (34 << 8);


    public const int LockedSharedCache = (int)ResultCode.Locked | (1 << 8);
    public const int LockedVtab = (int)ResultCode.Locked | (2 << 8);


    public const int BusyRecovery = (int)ResultCode.Busy | (1 << 8);
    public const int BusySnapshot = (int)ResultCode.Busy | (2 << 8);
    public const int BusyTimeout = (int)ResultCode.Busy | (3 << 8);


    public const int CantOpenNoTempDir = (int)ResultCode.CantOpen | (1 << 8);
    public const int CantOpenIsDir = (int)ResultCode.CantOpen | (2 << 8);
    public const int CantOpenFullPath = (int)ResultCode.CantOpen | (3 << 8);
    public const int CantOpenConvPath = (int)ResultCode.CantOpen | (4 << 8);
    public const int CantOpenSymlink = (int)ResultCode.CantOpen | (6 << 8);


    public const int CorruptVtab = (int)ResultCode.Corrupt | (1 << 8);
    public const int CorruptSequence = (int)ResultCode.Corrupt | (2 << 8);
    public const int CorruptIndex = (int)ResultCode.Corrupt | (3 << 8);


    public const int ReadOnlyRecovery = (int)ResultCode.ReadOnly | (1 << 8);
    public const int ReadOnlyCantLock = (int)ResultCode.ReadOnly | (2 << 8);
    public const int ReadOnlyRollback = (int)ResultCode.ReadOnly | (3 << 8);
    public const int ReadOnlyDbMoved = (int)ResultCode.ReadOnly | (4 << 8);
    public const int ReadOnlyCantInit = (int)ResultCode.ReadOnly | (5 << 8);
    public const int ReadOnlyDirectory = (int)ResultCode.ReadOnly | (6 << 8);


    public const int AbortRollback = (int)ResultCode.Abort | (2 << 8);


    public const int ConstraintCheck = (int)ResultCode.Constraint | (1 << 8);
    public const int ConstraintCommitHook = (int)ResultCode.Constraint | (2 << 8);
    public const int ConstraintForeignKey = (int)ResultCode.Constraint | (3 << 8);
    public const int ConstraintFunction = (int)ResultCode.Constraint | (4 << 8);
    public const int ConstraintNotNull = (int)ResultCode.Constraint | (5 << 8);
    public const int ConstraintPrimaryKey = (int)ResultCode.Constraint | (6 << 8);
    public const int ConstraintTrigger = (int)ResultCode.Constraint | (7 << 8);
    public const int ConstraintUnique = (int)ResultCode.Constraint | (8 << 8);
    public const int ConstraintVtab = (int)ResultCode.Constraint | (9 << 8);
    public const int ConstraintRowId = (int)ResultCode.Constraint | (10 << 8);
    public const int ConstraintPinned = (int)ResultCode.Constraint | (11 << 8);
    public const int ConstraintDataType = (int)ResultCode.Constraint | (12 << 8);


    public const int NoticeRecoverWal = (int)ResultCode.Notice | (1 << 8);
    public const int NoticeRecoverRollback = (int)ResultCode.Notice | (2 << 8);
    public const int NoticeRbu = (int)ResultCode.Notice | (3 << 8);


    public const int WarningAutoIndex = (int)ResultCode.Warning | (1 << 8);


    public const int AuthUser = (int)ResultCode.Auth | (1 << 8);


    public const int OkLoadPermanently = (int)ResultCode.OK | (1 << 8);


    public static ResultCode Primary(int extendedCode) => (ResultCode)(extendedCode & 0xFF);
}
