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
    internal long WalBytesAppended { get; init; }
    public int ActiveConnections { get; init; }
    public int WaitingWriters { get; init; }
    public int PeakWaitingWriters { get; init; }
    public long WriterAdmissions { get; init; }
    public long WriterQueueWaitMilliseconds { get; init; }
    internal long WriterQueueWaitMicroseconds { get; init; }
    public long BackgroundCheckpointRequests { get; init; }
    public long BackgroundCheckpointRuns { get; init; }
    public long BackgroundCheckpointCompletions { get; init; }
    public long BackgroundCheckpointBusy { get; init; }
    public long BackgroundCheckpointFailures { get; init; }
    public long GroupCommitSubmissions { get; init; }
    public long GroupCommitBatches { get; init; }
    public long GroupCommitDirectCommits { get; init; }
    public int GroupCommitMaxBatchSize { get; init; }
    public long GroupCommitBarrierMilliseconds { get; init; }
    public long GroupCommitCollectionWaitMilliseconds { get; init; }
    public long FullSyncCalls { get; init; }
    public long WalFrameWriteMicroseconds { get; init; }
    public long WalSyncMicroseconds { get; init; }
    public long WalStageMicroseconds { get; init; }
    public long WalPublishMicroseconds { get; init; }
    public long SnapshotRefreshMicroseconds { get; init; }
    internal long WalLockHoldMicroseconds { get; init; }
    internal long CacheHits { get; init; }
    internal long CacheMisses { get; init; }
    internal long CacheEvictions { get; init; }
    internal int DirtyPages { get; init; }
    internal int CachedPages { get; init; }
    internal long BTreeSplits { get; init; }
    internal long CheckpointPages { get; init; }
    public long WalBackpressureEvents { get; init; }
    public long WalBackpressureWaitMilliseconds { get; init; }
    public long WalBackpressureTimeouts { get; init; }
    public double GroupCommitAverageBatchSize
        => GroupCommitBatches == 0
            ? 0
            : (double)GroupCommitSubmissions / GroupCommitBatches;
}
