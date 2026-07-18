namespace SatsaviDB;

/// <summary>
/// Represents satsavi storage metrics.
/// </summary>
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
    /// <summary>
    /// Gets or sets active connections.
    /// </summary>
    public int ActiveConnections { get; init; }
    /// <summary>
    /// Gets or sets waiting writers.
    /// </summary>
    public int WaitingWriters { get; init; }
    /// <summary>
    /// Gets or sets peak waiting writers.
    /// </summary>
    public int PeakWaitingWriters { get; init; }
    /// <summary>
    /// Gets or sets writer admissions.
    /// </summary>
    public long WriterAdmissions { get; init; }
    /// <summary>
    /// Gets or sets writer queue wait milliseconds.
    /// </summary>
    public long WriterQueueWaitMilliseconds { get; init; }
    internal long WriterQueueWaitMicroseconds { get; init; }
    /// <summary>
    /// Gets or sets background checkpoint requests.
    /// </summary>
    public long BackgroundCheckpointRequests { get; init; }
    /// <summary>
    /// Gets or sets background checkpoint runs.
    /// </summary>
    public long BackgroundCheckpointRuns { get; init; }
    /// <summary>
    /// Gets or sets background checkpoint completions.
    /// </summary>
    public long BackgroundCheckpointCompletions { get; init; }
    /// <summary>
    /// Gets or sets background checkpoint busy.
    /// </summary>
    public long BackgroundCheckpointBusy { get; init; }
    /// <summary>
    /// Gets or sets background checkpoint failures.
    /// </summary>
    public long BackgroundCheckpointFailures { get; init; }
    /// <summary>
    /// Gets or sets group commit submissions.
    /// </summary>
    public long GroupCommitSubmissions { get; init; }
    /// <summary>
    /// Gets or sets group commit batches.
    /// </summary>
    public long GroupCommitBatches { get; init; }
    /// <summary>
    /// Gets or sets group commit direct commits.
    /// </summary>
    public long GroupCommitDirectCommits { get; init; }
    /// <summary>
    /// Gets or sets group commit max batch size.
    /// </summary>
    public int GroupCommitMaxBatchSize { get; init; }
    /// <summary>
    /// Gets or sets group commit barrier milliseconds.
    /// </summary>
    public long GroupCommitBarrierMilliseconds { get; init; }
    /// <summary>
    /// Gets or sets group commit collection wait milliseconds.
    /// </summary>
    public long GroupCommitCollectionWaitMilliseconds { get; init; }
    /// <summary>
    /// Gets or sets full sync calls.
    /// </summary>
    public long FullSyncCalls { get; init; }
    /// <summary>
    /// Gets or sets wal frame write microseconds.
    /// </summary>
    public long WalFrameWriteMicroseconds { get; init; }
    /// <summary>
    /// Gets or sets wal sync microseconds.
    /// </summary>
    public long WalSyncMicroseconds { get; init; }
    /// <summary>
    /// Gets or sets wal stage microseconds.
    /// </summary>
    public long WalStageMicroseconds { get; init; }
    /// <summary>
    /// Gets or sets wal publish microseconds.
    /// </summary>
    public long WalPublishMicroseconds { get; init; }
    /// <summary>
    /// Gets or sets snapshot refresh microseconds.
    /// </summary>
    public long SnapshotRefreshMicroseconds { get; init; }
    internal long WalLockHoldMicroseconds { get; init; }
    internal long CacheHits { get; init; }
    internal long CacheMisses { get; init; }
    internal long CacheEvictions { get; init; }
    internal int DirtyPages { get; init; }
    internal int CachedPages { get; init; }
    internal long BTreeSplits { get; init; }
    internal long CheckpointPages { get; init; }
    /// <summary>
    /// Gets or sets wal backpressure events.
    /// </summary>
    public long WalBackpressureEvents { get; init; }
    /// <summary>
    /// Gets or sets wal backpressure wait milliseconds.
    /// </summary>
    public long WalBackpressureWaitMilliseconds { get; init; }
    /// <summary>
    /// Gets or sets wal backpressure timeouts.
    /// </summary>
    public long WalBackpressureTimeouts { get; init; }
    /// <summary>
    /// Gets group commit average batch size.
    /// </summary>
    public double GroupCommitAverageBatchSize
        => GroupCommitBatches == 0
            ? 0
            : (double)GroupCommitSubmissions / GroupCommitBatches;
}
