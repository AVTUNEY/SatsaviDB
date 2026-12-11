using System.Collections.Concurrent;
using SatsaviDB.IO;
using SatsaviDB.Storage.Concurrency;

namespace SatsaviDB.Storage;

internal sealed class DatabaseEnvironment
{
    private static readonly ConcurrentDictionary<string, DatabaseEnvironment> Environments =
        new(StringComparer.Ordinal);
    private static readonly object RegistryGate = new();

    private const int PromotionPollMilliseconds = 1;
    private readonly object _gate = new();
    private readonly WriterAdmissionQueue _writerQueue = new();
    private readonly GroupCommitCoordinator _groupCommit = new();
    private WalIndexFile? _writerIndex;
    private WalProcessRegistration _processRegistration;
    private BTree? _lastWriter;
    private int _references;
    private long _backgroundCheckpointRequests;
    private long _backgroundCheckpointRuns;
    private long _backgroundCheckpointCompletions;
    private long _backgroundCheckpointBusy;
    private long _backgroundCheckpointFailures;
    private long _walBackpressureEvents;
    private long _walBackpressureWaitMilliseconds;
    private long _walBackpressureTimeouts;
    private int _backgroundCheckpointWorker;

    private DatabaseEnvironment(string key, string path)
    {
        _key = key;
        Path = path;
    }

    private readonly string _key;

    internal string Path { get; }

    internal static DatabaseEnvironment Acquire(string path)
    {
        string fullPath = System.IO.Path.GetFullPath(path);
        string key = DatabasePathKey.For(fullPath);
        lock (RegistryGate)
        {
            var environment = Environments.GetOrAdd(key,
                static (registryKey, databasePath) => new DatabaseEnvironment(registryKey, databasePath),
                fullPath);
            lock (environment._gate)
            {
                if (environment._references == 0)
                {
                    environment._writerIndex ??= new WalIndexFile(environment.Path);
                    environment._processRegistration = environment._writerIndex.RegisterProcess();
                }
                environment._references++;
            }
            return environment;
        }
    }

    internal void Release()
    {
        WalIndexFile? closeIndex = null;
        lock (RegistryGate)
        {
            lock (_gate)
            {
                if (_references > 0) _references--;
                if (_references != 0 || !Environments.TryRemove(
                    new KeyValuePair<string, DatabaseEnvironment>(_key, this)))
                    return;

                closeIndex = _writerIndex;
                _writerIndex = null;
                _lastWriter = null;
                _processRegistration.Dispose();
                _processRegistration = default;
            }
        }
        closeIndex?.Dispose();
    }

    internal bool HasOtherConnections
    {
        get
        {
            lock (_gate) return _references > 1;
        }
    }

    internal long AcquireWriterTurn(int timeoutMilliseconds)
        => _writerQueue.Acquire(timeoutMilliseconds);

    internal void ReleaseWriterTurn(long ticket)
        => _writerQueue.Release(ticket);

    internal void AcquireCrossProcessWriter(int timeoutMilliseconds = 0)
    {
        WalIndexFile index;
        lock (_gate)
            index = _writerIndex ??= new WalIndexFile(Path);
        index.AcquirePersistentWriterLock(timeoutMilliseconds, default);
    }

    internal void ReleaseCrossProcessWriter()
    {
        WalIndexFile index;
        lock (_gate)
            index = _writerIndex ??
                throw new SatsaviException("database environment is closed", ResultCode.Misuse);
        index.ReleasePersistentWriterLock();
    }

    internal IDisposable FreezeWriters(int timeoutMilliseconds)
    {
        long writerTicket = _writerQueue.Acquire(timeoutMilliseconds);
        WalIndexFile index;
        lock (_gate)
            index = _writerIndex ??= new WalIndexFile(Path);
        try
        {
            index.AcquirePersistentWriterLock(timeoutMilliseconds, default);
            return new FrozenWriterLease(this, writerTicket);
        }
        catch
        {
            _writerQueue.Release(writerTicket);
            throw;
        }
    }

    internal IDisposable FreezeWritersUnlessPromoted(Wal wal, uint requiredFrame)
    {
        if (!_writerQueue.TryAcquireUnless((Wal: wal, RequiredFrame: requiredFrame),
            static item => item.Wal.PublishedCovers(item.RequiredFrame),
            PromotionPollMilliseconds, out long writerTicket))
            return PromotedByAnotherWriter.Instance;

        WalIndexFile index;
        lock (_gate)
            index = _writerIndex ??= new WalIndexFile(Path);
        try
        {
            index.AcquirePersistentWriterLock(Timeout.Infinite, default);
            return new FrozenWriterLease(this, writerTicket);
        }
        catch
        {
            _writerQueue.Release(writerTicket);
            throw;
        }
    }

    internal ResultCode SynchronizeAndPromoteBatch(Wal wal, IO.SyncFlags flags,
        uint requiredFrame, IDisposable freeze)
    {
        if (freeze is not PromotedByAnotherWriter)
            return wal.SynchronizeAndPromoteLatest(flags, requiredFrame);

        if (!wal.TryGetPendingStagedFrame(out uint stagedFrame))
            return wal.PublishedCovers(requiredFrame) ? ResultCode.OK : ResultCode.Busy;

        using var remaining = FreezeWritersUnlessPromoted(wal, stagedFrame);
        if (remaining is PromotedByAnotherWriter)
            return wal.PublishedCovers(requiredFrame) ? ResultCode.OK : ResultCode.Busy;
        return wal.SynchronizeAndPromoteLatest(flags, requiredFrame);
    }

    internal ResultCode CoordinateGroupCommit(
        Func<IDisposable> freezeWriters,
        Func<ResultCode> synchronizeAndPromote,
        int collectionWindowMilliseconds = 2,
        int maxBatchSize = 64)
        => _groupCommit.Commit(freezeWriters, synchronizeAndPromote,
            collectionWindowMilliseconds, maxBatchSize);

    internal ResultCode CoordinateGroupCommit<TState>(TState state,
        Func<TState, IDisposable> freezeWriters,
        Func<TState, IDisposable, ResultCode> synchronizeAndPromote,
        int collectionWindowMilliseconds = 2,
        int maxBatchSize = 64,
        int adaptiveCollectionWindowMicroseconds = 0)
        => _groupCommit.Commit(state, freezeWriters, synchronizeAndPromote,
            collectionWindowMilliseconds, maxBatchSize,
            adaptiveCollectionWindowMicroseconds);

    internal void RecordDirectWalCommit() => _groupCommit.RecordDirectCommit();
    internal int RecommendedGroupCommitDelayMicroseconds
    {
        get
        {
            int waiting = _writerQueue.Metrics().WaitingWriters;
            return _groupCommit.RecommendedCollectionDelayMicroseconds(waiting);
        }
    }

    internal EnvironmentMetrics Metrics()
    {
        int references;
        lock (_gate) references = _references;
        var queue = _writerQueue.Metrics();
        var groupCommit = _groupCommit.Metrics();
        return new EnvironmentMetrics(
            references,
            queue.WaitingWriters,
            queue.PeakWaitingWriters,
            queue.Admissions,
            queue.WaitMilliseconds,
            queue.WaitMicroseconds,
            Volatile.Read(ref _backgroundCheckpointRequests),
            Volatile.Read(ref _backgroundCheckpointRuns),
            Volatile.Read(ref _backgroundCheckpointCompletions),
            Volatile.Read(ref _backgroundCheckpointBusy),
            Volatile.Read(ref _backgroundCheckpointFailures),
            groupCommit.Submissions,
            groupCommit.Batches,
            groupCommit.DirectCommits,
            groupCommit.MaxBatchSize,
            groupCommit.BarrierMilliseconds,
            groupCommit.CollectionWaitMilliseconds,
            Volatile.Read(ref _walBackpressureEvents),
            Volatile.Read(ref _walBackpressureWaitMilliseconds),
            Volatile.Read(ref _walBackpressureTimeouts));
    }

    internal void RecordWalBackpressure(long waitMilliseconds, bool timedOut)
    {
        Interlocked.Increment(ref _walBackpressureEvents);
        Interlocked.Add(ref _walBackpressureWaitMilliseconds,
            Math.Max(0, waitMilliseconds));
        if (timedOut) Interlocked.Increment(ref _walBackpressureTimeouts);
    }

    internal void ScheduleBackgroundCheckpoint(int busyTimeoutMilliseconds)
    {
        Interlocked.Increment(ref _backgroundCheckpointRequests);
        if (Interlocked.CompareExchange(ref _backgroundCheckpointWorker, 1, 0) != 0)
            return;

        _ = Task.Run(() => RunBackgroundCheckpointWorker(Math.Max(0, busyTimeoutMilliseconds)));
    }

    private async Task RunBackgroundCheckpointWorker(int busyTimeoutMilliseconds)
    {
        long observedRequests = 0;
        int busyRetriesRemaining = Math.Max(1, busyTimeoutMilliseconds / 25);
        try
        {
            while (true)
            {
                // A short window coalesces commit bursts without delaying the
                // committing thread or holding the database writer role.
                await Task.Delay(5).ConfigureAwait(false);
                long currentRequests = Volatile.Read(ref _backgroundCheckpointRequests);
                if (currentRequests != observedRequests)
                    busyRetriesRemaining = Math.Max(1, busyTimeoutMilliseconds / 25);
                observedRequests = currentRequests;
                Interlocked.Increment(ref _backgroundCheckpointRuns);
                bool checkpointBusy = false;
                try
                {
                    using var connection = new global::SatsaviDB.SatsaviConnection(Path)
                    {
                        BusyTimeout = busyTimeoutMilliseconds,
                        BackgroundWalCheckpoint = false,
                    };
                    connection.WalAutoCheckpoint = 0;
                    connection.Open();
                    var result = connection.Checkpoint(
                        global::SatsaviDB.SatsaviCheckpointMode.Truncate);
                    if (result.Busy)
                    {
                        Interlocked.Increment(ref _backgroundCheckpointBusy);
                        checkpointBusy = true;
                    }
                    else
                        Interlocked.Increment(ref _backgroundCheckpointCompletions);
                }
                catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy)
                {
                    Interlocked.Increment(ref _backgroundCheckpointBusy);
                    checkpointBusy = true;
                }
                catch
                {
                    Interlocked.Increment(ref _backgroundCheckpointFailures);
                    // Checkpoint work is best-effort and must never turn an
                    // already committed transaction into an application error.
                }

                if (checkpointBusy && busyRetriesRemaining-- > 0)
                {
                    await Task.Delay(20).ConfigureAwait(false);
                    continue;
                }

                if (observedRequests == Volatile.Read(ref _backgroundCheckpointRequests))
                    break;
            }
        }
        finally
        {
            Volatile.Write(ref _backgroundCheckpointWorker, 0);
            if (observedRequests != Volatile.Read(ref _backgroundCheckpointRequests) &&
                Interlocked.CompareExchange(ref _backgroundCheckpointWorker, 1, 0) == 0)
            {
                _ = Task.Run(() => RunBackgroundCheckpointWorker(busyTimeoutMilliseconds));
            }
        }
    }

    internal void SimulateCrashClose()
    {
        lock (_gate)
        {
            _lastWriter = null;
        }
    }

    internal bool Attach(BTree connectionTree, bool promotePendingCommits = false)
    {
        if (promotePendingCommits)
        {
            var promoteRc = connectionTree.PromotePendingWalCommits();
            if (promoteRc != ResultCode.OK)
                throw new SatsaviException("cannot complete pending commits", promoteRc);
        }

        lock (_gate)
        {
            // Writer admission is already held here. A writer must build on
            // the newest staged commit, not only the published reader head.
            // Otherwise the next writer cannot append while a FULL-sync group
            // is collecting and the group leader deadlocks behind that writer.
            // Readers continue to acquire published snapshots only.
            bool externalWalAdvance = connectionTree.WalSnapshotSequence != 0 &&
                connectionTree.WalPublishedSequence != connectionTree.WalSnapshotSequence;
            var refreshRc = connectionTree.RefreshWriterSnapshot();
            if (refreshRc != ResultCode.OK)
                throw new SatsaviException("cannot refresh writer storage", refreshRc);

            bool requiresLogicalRebase = externalWalAdvance ||
                !ReferenceEquals(_lastWriter, connectionTree);
            _lastWriter = connectionTree;
            connectionTree.PrepareWriterBegin(
                cacheSafe: !requiresLogicalRebase && _references == 1);
            return requiresLogicalRebase;
        }
    }

    private sealed class PromotedByAnotherWriter : IDisposable
    {
        internal static readonly PromotedByAnotherWriter Instance = new();
        public void Dispose() { }
    }

    private sealed class FrozenWriterLease(DatabaseEnvironment environment,
        long writerTicket) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { environment.ReleaseCrossProcessWriter(); }
            finally { environment.ReleaseWriterTurn(writerTicket); }
        }
    }


    internal readonly record struct EnvironmentMetrics(
        int ActiveConnections,
        int WaitingWriters,
        int PeakWaitingWriters,
        long WriterAdmissions,
        long WriterQueueWaitMilliseconds,
        long WriterQueueWaitMicroseconds,
        long BackgroundCheckpointRequests,
        long BackgroundCheckpointRuns,
        long BackgroundCheckpointCompletions,
        long BackgroundCheckpointBusy,
        long BackgroundCheckpointFailures,
        long GroupCommitSubmissions,
        long GroupCommitBatches,
        long GroupCommitDirectCommits,
        int GroupCommitMaxBatchSize,
        long GroupCommitBarrierMilliseconds,
        long GroupCommitCollectionWaitMilliseconds,
        long WalBackpressureEvents,
        long WalBackpressureWaitMilliseconds,
        long WalBackpressureTimeouts);

}
