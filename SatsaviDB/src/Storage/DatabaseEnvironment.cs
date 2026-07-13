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
    private WalIndexFile? _writerIndex;
    private BTree? _lastWriter;
    private int _references;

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
                environment._references++;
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
            }
        }
        closeIndex?.Dispose();
    }

    internal IDisposable AcquireWriterTurn(int timeoutMilliseconds)
        => _writerQueue.Acquire(timeoutMilliseconds);

    internal IDisposable AcquireCrossProcessWriter()
    {
        WalIndexFile index;
        lock (_gate)
            index = _writerIndex ??= new WalIndexFile(Path);
        return index.AcquireWriter(0, default);
    }

    internal EnvironmentMetrics Metrics()
    {
        int references;
        lock (_gate) references = _references;
        var queue = _writerQueue.Metrics();
        return new EnvironmentMetrics(
            references,
            queue.WaitingWriters,
            queue.PeakWaitingWriters,
            queue.Admissions,
            queue.WaitMilliseconds);
    }

    internal void SimulateCrashClose()
    {
        lock (_gate)
        {
            _lastWriter = null;
        }
    }

    internal Attachment Attach(BTree connectionTree)
    {
        lock (_gate)
        {
            // Writer admission is already held here. Refresh the connection's
            // own stable pager to the published head instead of temporarily
            // replacing its BtShared with a process-global writer B-tree.
            bool externalWalAdvance = connectionTree.WalSnapshotSequence != 0 &&
                connectionTree.WalPublishedSequence != connectionTree.WalSnapshotSequence;
            var refreshRc = connectionTree.RefreshReadSnapshot(forceCacheReload: true);
            if (refreshRc != ResultCode.OK)
                throw new SatsaviException("cannot refresh writer storage", refreshRc);

            bool requiresLogicalRebase = externalWalAdvance ||
                !ReferenceEquals(_lastWriter, connectionTree);
            _lastWriter = connectionTree;
            return new Attachment(requiresLogicalRebase);
        }
    }

    internal sealed class Attachment(bool requiresLogicalRebase) : IDisposable
    {
        internal bool RequiresLogicalRebase { get; } = requiresLogicalRebase;
        public void Dispose() { }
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
        private long _waitMilliseconds;

        internal IDisposable Acquire(int timeoutMilliseconds)
        {
            lock (_gate)
            {
                long ticket = _nextTicket++;
                if (ticket == _servingTicket)
                {
                    _admissions++;
                    return new WriterTurn(this, ticket);
                }

                var timer = System.Diagnostics.Stopwatch.StartNew();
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
                        int elapsed = (int)timer.ElapsedMilliseconds;
                        waitMilliseconds = timeoutMilliseconds - elapsed;
                        if (waitMilliseconds <= 0)
                        {
                            _waitingWriters--;
                            _waitMilliseconds += timer.ElapsedMilliseconds;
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
                _waitMilliseconds += timer.ElapsedMilliseconds;
                return new WriterTurn(this, ticket);
            }
        }

        internal WriterQueueMetrics Metrics()
        {
            lock (_gate)
                return new WriterQueueMetrics(
                    _waitingWriters,
                    _peakWaitingWriters,
                    _admissions,
                    _waitMilliseconds);
        }

        private void Abandon(long ticket)
        {
            _abandoned.Add(ticket);
            AdvancePastAbandoned();
            Monitor.PulseAll(_gate);
        }

        private void Release(long ticket)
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

        private sealed class WriterTurn(WriterAdmissionQueue owner, long ticket) : IDisposable
        {
            private int _disposed;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    owner.Release(ticket);
            }
        }
    }

    internal readonly record struct EnvironmentMetrics(
        int ActiveConnections,
        int WaitingWriters,
        int PeakWaitingWriters,
        long WriterAdmissions,
        long WriterQueueWaitMilliseconds);

    private readonly record struct WriterQueueMetrics(
        int WaitingWriters,
        int PeakWaitingWriters,
        long Admissions,
        long WaitMilliseconds);
}
