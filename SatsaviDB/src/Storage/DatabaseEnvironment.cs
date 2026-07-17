using System.Collections.Concurrent;
using SatsaviDB.IO;

namespace SatsaviDB.Storage;

internal sealed class DatabaseEnvironment
{
    private static readonly ConcurrentDictionary<string, DatabaseEnvironment> Environments =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object RegistryGate = new();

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

    private DatabaseEnvironment(string path) => Path = path;

    internal string Path { get; }

    internal static DatabaseEnvironment Acquire(string path)
    {
        string key = System.IO.Path.GetFullPath(path);
        lock (RegistryGate)
        {
            var environment = Environments.GetOrAdd(key,
                static normalized => new DatabaseEnvironment(normalized));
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
                    new KeyValuePair<string, DatabaseEnvironment>(Path, this)))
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

    internal ResultCode CoordinateGroupCommit(
        Func<IDisposable> freezeWriters,
        Func<ResultCode> synchronizeAndPromote,
        int collectionWindowMilliseconds = 2,
        int maxBatchSize = 64)
        => _groupCommit.Commit(freezeWriters, synchronizeAndPromote,
            collectionWindowMilliseconds, maxBatchSize);

    internal ResultCode CoordinateGroupCommit<TState>(TState state,
        Func<TState, IDisposable> freezeWriters,
        Func<TState, ResultCode> synchronizeAndPromote,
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

    internal bool Attach(BTree connectionTree)
    {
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

    private sealed class WriterAdmissionQueue
    {
        private readonly object _gate = new();
        private readonly HashSet<long> _abandoned = new();
        private long _nextTicket;
        private long _servingTicket;
        private int _waitingWriters;
        private int _peakWaitingWriters;
        private long _admissions;
        private long _waitTicks;

        internal long Acquire(int timeoutMilliseconds)
        {
            lock (_gate)
            {
                long ticket = _nextTicket++;
                if (ticket == _servingTicket)
                {
                    _admissions++;
                    return ticket;
                }

                long waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                _waitingWriters++;
                _peakWaitingWriters = Math.Max(_peakWaitingWriters, _waitingWriters);
                while (ticket != _servingTicket)
                {
                    int waitMilliseconds;
                    if (timeoutMilliseconds < 0)
                    {
                        waitMilliseconds = Timeout.Infinite;
                    }
                    else
                    {
                        int elapsed = (int)ElapsedMilliseconds(waitStarted);
                        waitMilliseconds = timeoutMilliseconds - elapsed;
                        if (waitMilliseconds <= 0)
                        {
                            _waitingWriters--;
                            _waitTicks += ElapsedTicks(waitStarted);
                            Abandon(ticket);
                            throw new SatsaviException(
                                "another connection owns this database's writer role",
                                ResultCode.Busy);
                        }
                    }

                    Monitor.Wait(_gate, waitMilliseconds);
                }
                _waitingWriters--;
                _admissions++;
                _waitTicks += ElapsedTicks(waitStarted);
                return ticket;
            }
        }

        private static long ElapsedMilliseconds(long startedTimestamp)
            => (long)System.Diagnostics.Stopwatch
                .GetElapsedTime(startedTimestamp).TotalMilliseconds;

        private static long ElapsedTicks(long startedTimestamp)
            => System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp;

        internal WriterQueueMetrics Metrics()
        {
            lock (_gate)
            {
                long waitMicroseconds = (long)(_waitTicks * 1_000_000d /
                    System.Diagnostics.Stopwatch.Frequency);
                return new WriterQueueMetrics(
                    _waitingWriters,
                    _peakWaitingWriters,
                    _admissions,
                    waitMicroseconds / 1000,
                    waitMicroseconds);
            }
        }

        private void Abandon(long ticket)
        {
            _abandoned.Add(ticket);
            AdvancePastAbandoned();
            Monitor.PulseAll(_gate);
        }

        internal void Release(long ticket)
        {
            lock (_gate)
            {
                if (ticket != _servingTicket) return;
                _servingTicket++;
                AdvancePastAbandoned();
                Monitor.PulseAll(_gate);
            }
        }

        private void AdvancePastAbandoned()
        {
            while (_abandoned.Remove(_servingTicket))
                _servingTicket++;
        }

    }

    private sealed class GroupCommitCoordinator
    {
        private readonly object _gate = new();
        private Batch? _collecting;
        private long _submissions;
        private long _batches;
        private long _directCommits;
        private int _maxBatchSize;
        private long _barrierTicks;
        private long _collectionTicks;
        private int _lastBatchSize;

        internal int RecommendedCollectionDelayMicroseconds(int _)
        {
            // The batch leader releases its writer turn before entering the
            // durability barrier. FreezeWriters then takes a new fair-queue
            // ticket behind every writer already waiting, so those writers
            // stage and join the collecting batch before the barrier starts.
            // An additional spin window duplicated that queue wait and added
            // 0.25-2 ms to every batch. Explicit non-adaptive delays remain
            // available through GroupCommitDelayMilliseconds.
            return 0;
        }

        internal ResultCode Commit(Func<IDisposable> freezeWriters,
            Func<ResultCode> synchronizeAndPromote, int collectionWindowMilliseconds,
            int maxBatchSize)
            => Commit((freezeWriters, synchronizeAndPromote),
                static state => state.freezeWriters(),
                static state => state.synchronizeAndPromote(),
                collectionWindowMilliseconds, maxBatchSize);

        internal ResultCode Commit<TState>(TState state,
            Func<TState, IDisposable> freezeWriters,
            Func<TState, ResultCode> synchronizeAndPromote,
            int collectionWindowMilliseconds, int maxBatchSize,
            int adaptiveCollectionWindowMicroseconds = 0)
        {
            Batch batch;
            bool leader;
            maxBatchSize = Math.Max(1, maxBatchSize);
            Interlocked.Increment(ref _submissions);
            lock (_gate)
            {
                if (_collecting == null)
                {
                    batch = _collecting = new Batch
                    {
                        CollectionStarted = System.Diagnostics.Stopwatch.GetTimestamp(),
                    };
                    leader = true;
                    Interlocked.Increment(ref _batches);
                }
                else
                {
                    batch = _collecting;
                    leader = false;
                }
                batch.Participants++;
                UpdateMaximum(ref _maxBatchSize, batch.Participants);
                if (batch.Participants >= maxBatchSize && ReferenceEquals(_collecting, batch))
                    CloseCollectionLocked(batch);
            }

            if (leader)
            {
                int collectionMicroseconds = adaptiveCollectionWindowMicroseconds > 0
                    ? adaptiveCollectionWindowMicroseconds
                    : Math.Max(0, collectionWindowMilliseconds) * 1000;
                CollectArrivals(batch, collectionMicroseconds, maxBatchSize);

                ResultCode result;
                Exception? fatal = null;
                try
                {
                    // Re-entering writer admission closes the batch only after
                    // every writer already ahead of the leader has staged its
                    // frames and released the physical WAL writer role.
                    using var freeze = freezeWriters(state);
                    lock (_gate)
                    {
                        if (ReferenceEquals(_collecting, batch))
                            CloseCollectionLocked(batch);
                    }
                    long barrierStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    try
                    {
                        result = synchronizeAndPromote(state);
                    }
                    finally
                    {
                        Interlocked.Add(ref _barrierTicks,
                            System.Diagnostics.Stopwatch.GetTimestamp() - barrierStarted);
                    }
                }
                catch (SatsaviException ex)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_collecting, batch))
                            CloseCollectionLocked(batch);
                    }
                    result = (ResultCode)ex.SatsaviErrorCode;
                }
                catch (Exception ex)
                {
                    lock (_gate)
                    {
                        if (ReferenceEquals(_collecting, batch))
                            CloseCollectionLocked(batch);
                    }
                    result = ResultCode.IoErr;
                    fatal = ex;
                }

                lock (batch.Gate)
                {
                    batch.Result = result;
                    batch.Completed = true;
                    Monitor.PulseAll(batch.Gate);
                }
                if (fatal != null)
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(fatal).Throw();
            }
            else
            {
                lock (batch.Gate)
                {
                    while (!batch.Completed)
                        Monitor.Wait(batch.Gate);
                }
            }

            return batch.Result;
        }

        private static void CollectArrivals(Batch batch, int microseconds,
            int maxBatchSize)
        {
            if (microseconds <= 0 || Volatile.Read(ref batch.Participants) >= maxBatchSize)
                return;
            long duration = Math.Max(1,
                (long)(microseconds * (double)System.Diagnostics.Stopwatch.Frequency /
                    1_000_000d));
            long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + duration;
            var spinner = new SpinWait();
            while (Volatile.Read(ref batch.Participants) < maxBatchSize &&
                System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
            {
                if (spinner.Count < 8) spinner.SpinOnce();
                else Thread.Yield();
            }
        }

        internal void RecordDirectCommit() => Interlocked.Increment(ref _directCommits);

        internal GroupCommitMetrics Metrics()
        {
            long ticks = Volatile.Read(ref _barrierTicks);
            return new GroupCommitMetrics(
                Volatile.Read(ref _submissions),
                Volatile.Read(ref _batches),
                Volatile.Read(ref _directCommits),
                Volatile.Read(ref _maxBatchSize),
                (long)(ticks * 1000d / System.Diagnostics.Stopwatch.Frequency),
                (long)(Volatile.Read(ref _collectionTicks) * 1000d /
                    System.Diagnostics.Stopwatch.Frequency));
        }

        private void CloseCollectionLocked(Batch batch)
        {
            if (!ReferenceEquals(_collecting, batch)) return;
            _collecting = null;
            Volatile.Write(ref _lastBatchSize, batch.Participants);
            Interlocked.Add(ref _collectionTicks,
                System.Diagnostics.Stopwatch.GetTimestamp() - batch.CollectionStarted);
        }

        private static void UpdateMaximum(ref int target, int value)
        {
            int current = Volatile.Read(ref target);
            while (value > current)
            {
                int observed = Interlocked.CompareExchange(ref target, value, current);
                if (observed == current) return;
                current = observed;
            }
        }

        private sealed class Batch
        {
            internal readonly object Gate = new();
            internal int Participants;
            internal long CollectionStarted;
            internal bool Completed;
            internal ResultCode Result;
        }

        internal readonly record struct GroupCommitMetrics(
            long Submissions,
            long Batches,
            long DirectCommits,
            int MaxBatchSize,
            long BarrierMilliseconds,
            long CollectionWaitMilliseconds);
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

    private readonly record struct WriterQueueMetrics(
        int WaitingWriters,
        int PeakWaitingWriters,
        long Admissions,
        long WaitMilliseconds,
        long WaitMicroseconds);
}
