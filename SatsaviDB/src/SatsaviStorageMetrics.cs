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
    long BytesWritten)
{
    public int ActiveConnections { get; init; }
    public int WaitingWriters { get; init; }
    public int PeakWaitingWriters { get; init; }
    public long WriterAdmissions { get; init; }
    public long WriterQueueWaitMilliseconds { get; init; }
}
