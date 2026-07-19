namespace SatsaviDB;

/// <summary>
/// Defines the supported satsavi durability mode values.
/// </summary>
public enum SatsaviDurabilityMode
{
    /// <summary>
    /// Represents the off value.
    /// </summary>
    Off = 0,
    /// <summary>
    /// Represents the normal value.
    /// </summary>
    Normal = 1,
    /// <summary>
    /// Represents the full value.
    /// </summary>
    Full = 2,
    /// <summary>
    /// Represents the extra value.
    /// </summary>
    Extra = 3,
}

/// <summary>
/// Defines the supported satsavi checkpoint mode values.
/// </summary>
public enum SatsaviCheckpointMode
{
    /// <summary>
    /// Represents the passive value.
    /// </summary>
    Passive = 0,
    /// <summary>
    /// Represents the full value.
    /// </summary>
    Full = 1,
    /// <summary>
    /// Represents the restart value.
    /// </summary>
    Restart = 2,
    /// <summary>
    /// Represents the truncate value.
    /// </summary>
    Truncate = 3,
}

/// <summary>
/// Represents satsavi checkpoint result.
/// </summary>
public readonly record struct SatsaviCheckpointResult(
    bool Busy,
    int WalFrames,
    int CheckpointedPages,
    SatsaviCheckpointMode Mode);

/// <summary>
/// Represents satsavi checkpoint progress.
/// </summary>
public readonly record struct SatsaviCheckpointProgress(
    SatsaviCheckpointMode Mode,
    int WalFrames,
    int CheckpointedPages,
    bool Completed);

/// <summary>
/// Defines the supported satsavi diagnostic kind values.
/// </summary>
public enum SatsaviDiagnosticKind
{
    /// <summary>
    /// Represents the checkpoint started value.
    /// </summary>
    CheckpointStarted,
    /// <summary>
    /// Represents the checkpoint completed value.
    /// </summary>
    CheckpointCompleted,
    /// <summary>
    /// Represents the checkpoint busy value.
    /// </summary>
    CheckpointBusy,
    /// <summary>
    /// Represents the wal backpressure started value.
    /// </summary>
    WalBackpressureStarted,
    /// <summary>
    /// Represents the wal backpressure released value.
    /// </summary>
    WalBackpressureReleased,
    /// <summary>
    /// Represents the wal backpressure timeout value.
    /// </summary>
    WalBackpressureTimeout,
    /// <summary>Represents a database operation failure.</summary>
    OperationFailed,
    /// <summary>Represents a connection entering an unusable state.</summary>
    ConnectionPoisoned,
    /// <summary>Represents a suppressed best-effort cleanup failure.</summary>
    CleanupFailed,
    /// <summary>
    /// Represents the recovery value.
    /// </summary>
    Recovery,
}

/// <summary>
/// Represents satsavi diagnostic event.
/// </summary>
public readonly record struct SatsaviDiagnosticEvent(
    SatsaviDiagnosticKind Kind,
    DateTimeOffset Timestamp,
    string Message,
    int WalFrames = 0,
    long WalBytes = 0)
{
    /// <summary>Gets the primary result code associated with the event.</summary>
    public ResultCode? ErrorCode { get; init; }
    /// <summary>Gets the extended result code associated with the event.</summary>
    public int ExtendedErrorCode { get; init; }
    /// <summary>Gets the operation associated with the event.</summary>
    public string? Operation { get; init; }
    /// <summary>Gets the database path associated with the event.</summary>
    public string? DatabasePath { get; init; }
}

/// <summary>
/// Represents satsavi database health.
/// </summary>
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

/// <summary>Stable metadata read directly from a Satsavi database header.</summary>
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
