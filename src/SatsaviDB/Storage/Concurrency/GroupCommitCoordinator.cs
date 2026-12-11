namespace SatsaviDB.Storage.Concurrency;

internal sealed class GroupCommitCoordinator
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

    internal int RecommendedCollectionDelayMicroseconds(int waitingWriters)
        => waitingWriters switch
        {
            >= 8 => 500,
            >= 2 => 100,
            _ => 0,
        };

    internal ResultCode Commit(Func<IDisposable> freezeWriters,
        Func<ResultCode> synchronizeAndPromote, int collectionWindowMilliseconds,
        int maxBatchSize)
        => Commit((freezeWriters, synchronizeAndPromote),
            static state => state.freezeWriters(),
            static (state, _) => state.synchronizeAndPromote(),
            collectionWindowMilliseconds, maxBatchSize);

    internal ResultCode Commit<TState>(TState state,
        Func<TState, IDisposable> freezeWriters,
        Func<TState, IDisposable, ResultCode> synchronizeAndPromote,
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
                // Re-enter writer admission only after queued writers have had
                // the opportunity to stage and join this batch.
                using var freeze = freezeWriters(state);
                lock (_gate)
                {
                    if (ReferenceEquals(_collecting, batch))
                        CloseCollectionLocked(batch);
                }
                long barrierStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    result = synchronizeAndPromote(state, freeze);
                }
                finally
                {
                    Interlocked.Add(ref _barrierTicks,
                        System.Diagnostics.Stopwatch.GetTimestamp() - barrierStarted);
                }
            }
            catch (SatsaviException ex)
            {
                CloseCollectionIfCurrent(batch);
                result = (ResultCode)ex.SatsaviErrorCode;
            }
            catch (Exception ex)
            {
                CloseCollectionIfCurrent(batch);
                result = ResultCode.IoErr;
                fatal = ex;
            }

            CompleteBatch(batch, result);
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

    private void CloseCollectionIfCurrent(Batch batch)
    {
        lock (_gate)
        {
            if (ReferenceEquals(_collecting, batch))
                CloseCollectionLocked(batch);
        }
    }

    private static void CompleteBatch(Batch batch, ResultCode result)
    {
        lock (batch.Gate)
        {
            batch.Result = result;
            batch.Completed = true;
            Monitor.PulseAll(batch.Gate);
        }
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
}

internal readonly record struct GroupCommitMetrics(
    long Submissions,
    long Batches,
    long DirectCommits,
    int MaxBatchSize,
    long BarrierMilliseconds,
    long CollectionWaitMilliseconds);
