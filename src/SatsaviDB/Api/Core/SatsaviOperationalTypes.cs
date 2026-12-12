namespace SatsaviDB;

public enum SatsaviDurabilityMode
{
    Off = 0,
    Normal = 1,
    Full = 2,
    Extra = 3,
}

public enum SatsaviCheckpointMode
{
    Passive = 0,
    Full = 1,
    Restart = 2,
    Truncate = 3,
}

public readonly record struct SatsaviCheckpointResult(
    bool Busy,
    int WalFrames,
    int CheckpointedPages,
    SatsaviCheckpointMode Mode);

public readonly record struct SatsaviCheckpointProgress(
    SatsaviCheckpointMode Mode,
    int WalFrames,
    int CheckpointedPages,
    bool Completed);

public enum SatsaviDiagnosticKind
{
    CheckpointStarted,
    CheckpointCompleted,
    CheckpointBusy,
    WalBackpressureStarted,
    WalBackpressureReleased,
    WalBackpressureTimeout,
    OperationFailed,
    ConnectionPoisoned,
    CleanupFailed,
    Recovery,
}

public readonly record struct SatsaviDiagnosticEvent(
    SatsaviDiagnosticKind Kind,
    DateTimeOffset Timestamp,
    string Message,
    int WalFrames = 0,
    long WalBytes = 0)
{
    public ResultCode? ErrorCode { get; init; }
    public int ExtendedErrorCode { get; init; }
    public string? Operation { get; init; }
    public string? DatabasePath { get; init; }
}

public readonly record struct SatsaviDatabaseHealth(
    bool Healthy,
    string Status,
    int WalFrames,
    long WalBytes,
    int WalSoftLimitFrames,
    int WalHardLimitFrames,
    int WaitingWriters,
    long CheckpointBusyCount,
    long RecoveryCount,
    long FullSyncCalls,
    string DurabilityMode);

public readonly record struct SatsaviFileFormatInfo(
    string Magic,
    int PageSize,
    byte WriteVersion,
    byte ReadVersion,
    int SchemaFormat,
    uint ChangeCounter,
    uint DatabasePages,
    uint UserVersion,
    uint ApplicationId,
    uint SatsaviVersion);
