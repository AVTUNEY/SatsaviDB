namespace SatsaviDB;

public readonly record struct SatsaviStorageMetrics(
    int WalFrames,
    long WalBytes,
    long CheckpointAttempts,
    long CheckpointCompletions,
    long CheckpointBusy,
    long Recoveries,
    long LockContentions,
    long LockWaitMilliseconds,
    long ReadCalls,
    long WriteCalls,
    long SyncCalls,
    long BytesRead,
    long BytesWritten);
