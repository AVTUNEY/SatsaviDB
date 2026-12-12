using SatsaviDB.Storage;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    internal void AutoCheckpointWalIfNeeded()
    {
        if (_btree == null || WalAutoCheckpoint <= 0 ||
            _btree.WalFrameCount < WalAutoCheckpoint)
            return;

        if (BackgroundWalCheckpoint && _databaseEnvironment != null)
        {
            _databaseEnvironment.ScheduleBackgroundCheckpoint(_busyTimeout);
            return;
        }
        ResultCode rc = _btree.Checkpoint(0, out _, out _);
        if (rc != ResultCode.OK && rc != ResultCode.Busy)
            ReportDiagnostic(SatsaviDiagnosticKind.OperationFailed,
                $"Automatic WAL checkpoint failed: {rc}.", rc,
                operation: "automatic-checkpoint");
    }

    internal bool OwnsWriterRole
        => _writerOwnership != null || Volatile.Read(ref _heldWriterLeases) > 0;

    internal void YieldWriterOwnership()
    {
        if (InExplicitTransaction)
            return;
        ReleaseWriterOwnership();
    }

    internal IDisposable EnterWriterGate(bool attachSharedStorage = true)
    {
        if (_openedDataSource is not { } path || path == ":memory:")
            return NoopDisposable.Instance;
        if (_writerOwnership != null)
            return InExplicitTransaction
                ? NoopDisposable.Instance
                : new ReleaseWriterOnDispose(this);
        var lease = AcquireWriterGate(path);
        bool attachedSharedStorage = false;
        bool retainsLease = InExplicitTransaction;
        try
        {
            bool requiresLogicalRebase = true;
            if (attachSharedStorage && _openedVfs != null && _btree != null &&
                _databaseEnvironment is { } environment)
            {
                requiresLogicalRebase = environment.Attach(_btree,
                    promotePendingCommits: retainsLease);
                attachedSharedStorage = true;
            }
            ReloadStorageForWriter(path,
                refreshStorage: !attachedSharedStorage,
                rebaseLogicalState: requiresLogicalRebase,
                refreshCacheForBegin: attachedSharedStorage && !retainsLease);
        }
        catch
        {
            _btree?.EndWriterTurn();
            lease.Dispose();
            throw;
        }
        if (retainsLease)
        {
            _writerOwnership = lease;
            return NoopDisposable.Instance;
        }
        var transient = new TransientWriterLease(this, lease);
        _activeTransientWriterLease = transient;
        return transient;
    }

    private void RetainWriterGate()
    {
        if (_writerOwnership != null || _openedDataSource is not { } path || path == ":memory:")
            return;
        var lease = AcquireWriterGate(path);
        try
        {
            bool attachedSharedStorage = false;
            bool requiresLogicalRebase = true;
            if (_openedVfs != null && _btree != null &&
                _databaseEnvironment is { } environment)
            {
                requiresLogicalRebase = environment.Attach(_btree,
                    promotePendingCommits: true);
                attachedSharedStorage = true;
            }
            ReloadStorageForWriter(path,
                refreshStorage: !attachedSharedStorage,
                rebaseLogicalState: requiresLogicalRebase);
            _writerOwnership = lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private void ReloadStorageForWriter(
        string path,
        bool refreshStorage = true,
        bool rebaseLogicalState = true,
        bool refreshCacheForBegin = false)
    {
        if (_openedVfs == null || _btree == null)
            throw new SatsaviException("database storage is not open", ResultCode.Misuse);

        _btree.SetSynchronous(_synchronous);
        if (refreshStorage)
        {
            _btree.PrepareWriterBegin(cacheSafe: false);
            var rc = _btree.RefreshReadSnapshot(forceCacheReload: true);
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot refresh database '{path}' for writing.", rc);
        }
        else if (refreshCacheForBegin)
        {
            var rc = _btree.RefreshWriterCacheBeforeBegin();
            if (rc != ResultCode.OK)
                throw new SatsaviException($"Cannot refresh database '{path}' for writing.", rc);
        }
        _observedWalVersion = _btree.WalSnapshotVersion;
        _observedWalSequence = _btree.WalSnapshotSequence;
        var schemaRc = ReloadSchemaForWriter(out bool schemaChanged);
        if (schemaRc != ResultCode.OK)
            throw new SatsaviException($"Cannot read the schema of '{path}' for writing.", schemaRc);
        if (rebaseLogicalState || schemaChanged)
            RebaseLogicalStorageState();
    }

    private IDisposable AcquireWriterGate(string path)
    {
        var environment = _databaseEnvironment ??
            throw new SatsaviException("database environment is not open", ResultCode.Misuse);
        long writerTicket = -1;
        long waitStarted = _busyTimeout > 0
            ? System.Diagnostics.Stopwatch.GetTimestamp()
            : 0;
        try
        {
            try
            {
                writerTicket = environment.AcquireWriterTurn(_busyTimeout);
            }
            catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy)
            {
                _btree?.Bt?.Pager?.RecordExternalLockContention(
                    ElapsedMilliseconds(waitStarted));
                throw;
            }
            AcquireCrossProcessWriter(environment, waitStarted);
            try
            {
                ApplyWalBackpressure(waitStarted);
                var result = new WalWriterLease(this, environment, writerTicket);
                writerTicket = -1;
                return result;
            }
            catch
            {
                environment.ReleaseCrossProcessWriter();
                throw;
            }
        }
        finally
        {
            if (writerTicket >= 0)
                environment.ReleaseWriterTurn(writerTicket);
        }
    }

    private void AcquireCrossProcessWriter(DatabaseEnvironment environment, long waitStarted)
    {
        while (true)
        {
            try
            {
                environment.AcquireCrossProcessWriter();
                return;
            }
            catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy &&
                waitStarted != 0 && ElapsedMilliseconds(waitStarted) < _busyTimeout)
            {
                int remaining = _busyTimeout - (int)ElapsedMilliseconds(waitStarted);
                Thread.Sleep(Math.Min(5, Math.Max(1, remaining)));
            }
            catch (SatsaviException ex) when (ex.SatsaviErrorCode == (int)ResultCode.Busy)
            {
                _btree?.Bt?.Pager?.RecordExternalLockContention(
                    ElapsedMilliseconds(waitStarted));
                throw new SatsaviException(
                    "another process owns this database's writer role",
                    ResultCode.Busy);
            }
        }
    }

    private void ApplyWalBackpressure(long writerWaitStarted)
    {
        int hardLimit = WalMaxFrames;
        if (hardLimit <= 0 || _btree == null || _btree.WalFrameCount < hardLimit)
            return;

        var started = System.Diagnostics.Stopwatch.StartNew();
        ReportDiagnostic(SatsaviDiagnosticKind.WalBackpressureStarted,
            $"WAL reached the hard limit of {hardLimit} frames.");
        while (_btree.WalFrameCount >= hardLimit)
        {
            var rc = _btree.CheckpointWithOwnedWriter(
                (int)SatsaviCheckpointMode.Truncate, out _, out _);
            if (rc == ResultCode.OK && _btree.WalFrameCount < hardLimit)
            {
                _databaseEnvironment?.RecordWalBackpressure(
                    started.ElapsedMilliseconds, timedOut: false);
                ReportDiagnostic(SatsaviDiagnosticKind.WalBackpressureReleased,
                    "WAL backpressure checkpoint completed.");
                return;
            }

            long totalWait = ElapsedMilliseconds(writerWaitStarted) +
                started.ElapsedMilliseconds;
            if (_busyTimeout <= 0 || totalWait >= _busyTimeout)
            {
                _databaseEnvironment?.RecordWalBackpressure(
                    started.ElapsedMilliseconds, timedOut: true);
                ReportDiagnostic(SatsaviDiagnosticKind.WalBackpressureTimeout,
                    "WAL hard limit remains blocked by an active snapshot.");
                throw new SatsaviException(
                    "WAL hard limit reached while checkpoint is blocked by an active reader",
                    ResultCode.Busy);
            }
            Thread.Sleep(Math.Min(5, Math.Max(1,
                _busyTimeout - (int)totalWait)));
        }
    }

    private static long ElapsedMilliseconds(long startedTimestamp)
        => startedTimestamp == 0
            ? 0
            : (long)System.Diagnostics.Stopwatch
                .GetElapsedTime(startedTimestamp).TotalMilliseconds;

    private void ReleaseWriterOwnership()
    {
        _writerOwnership?.Dispose();
        _writerOwnership = null;
    }

    private ResultCode CommitWalGroup(Wal wal, IO.SyncFlags flags)
    {
        var environment = _databaseEnvironment;
        if (environment == null) return ResultCode.Misuse;
        if (wal.HasLiveForeignProcess)
        {
            var result = wal.SynchronizeAndPromoteOwn(flags);
            environment.RecordDirectWalCommit();
            if (result != ResultCode.OK) wal.ForgetUnpublishedCommit();
            return result;
        }

        environment.EnterGroupCommit();
        try
        {
            var rc = CommitWalGroupBatch(environment, wal, flags);
            if (rc != ResultCode.OK) wal.ForgetUnpublishedCommit();
            return rc;
        }
        finally
        {
            environment.ExitGroupCommit();
        }
    }

    private ResultCode CommitWalGroupBatch(DatabaseEnvironment environment, Wal wal,
        IO.SyncFlags flags)
    {
        uint requiredFrame = wal.StagedCommitFrame;
        ReleaseWriterForGroupCommit();
        var state = (Environment: environment, Wal: wal, Flags: flags,
            RequiredFrame: requiredFrame);
        bool adaptiveCollection = GroupCommitDelayMilliseconds < 0;
        int collectionDelay = adaptiveCollection
            ? 0
            : Math.Clamp(GroupCommitDelayMilliseconds, 0, 100);
        int adaptiveDelayMicroseconds = adaptiveCollection
            ? environment.RecommendedGroupCommitDelayMicroseconds
            : 0;
        var rc = environment.CoordinateGroupCommit(state,
            static item => item.Environment.FreezeWritersUnlessPromoted(
                item.Wal, item.RequiredFrame),
            static (item, freeze) => item.Environment.SynchronizeAndPromoteBatch(
                item.Wal, item.Flags, item.RequiredFrame, freeze),
            collectionWindowMilliseconds: collectionDelay,
            maxBatchSize: Math.Clamp(GroupCommitMaxBatchSize, 1, 4096),
            adaptiveCollectionWindowMicroseconds: adaptiveDelayMicroseconds);
        if (rc != ResultCode.OK)
            return rc;

        rc = wal.ObservePromotedBatch(requiredFrame, out bool includesLaterFrames);
        if (rc == ResultCode.OK && includesLaterFrames)
            _btree?.RequireSnapshotCacheRefresh();
        return rc;
    }

    private void ReleaseWriterForGroupCommit()
    {
        var transient = Interlocked.Exchange(ref _activeTransientWriterLease, null);
        transient?.Dispose();
        ReleaseWriterOwnership();
    }

    private sealed class ConnectionStorageProbe(SatsaviConnection connection) : StorageConnectionProbe
    {
        internal override bool SharedWithLocalConnections
            => connection.SharesDatabaseWithOtherConnections();

        internal override bool HoldsWriterRole => connection.OwnsWriterRole;

        internal override bool ProcessCommitInFlight
            => connection._databaseEnvironment?.HasGroupCommitInFlight == true;
    }

    private void TransientWriterDisposed(TransientWriterLease lease)
        => Interlocked.CompareExchange(ref _activeTransientWriterLease, null, lease);

    private sealed class NoopDisposable : IDisposable
    {
        internal static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class WalWriterLease : IDisposable
    {
        private readonly SatsaviConnection _connection;
        private readonly DatabaseEnvironment _environment;
        private readonly long _writerTicket;
        private int _disposed;

        internal WalWriterLease(SatsaviConnection connection, DatabaseEnvironment environment,
            long writerTicket)
        {
            _connection = connection;
            _environment = environment;
            _writerTicket = writerTicket;
            Interlocked.Increment(ref connection._heldWriterLeases);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Interlocked.Decrement(ref _connection._heldWriterLeases);
            try { _environment.ReleaseCrossProcessWriter(); }
            finally { _environment.ReleaseWriterTurn(_writerTicket); }
        }
    }

    private sealed class ReleaseWriterOnDispose(SatsaviConnection connection) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
                connection.ReleaseWriterOwnership();
        }
    }

    private sealed class TransientWriterLease : IDisposable
    {
        private readonly SatsaviConnection _connection;
        private IDisposable? _lease;

        internal TransientWriterLease(SatsaviConnection connection, IDisposable lease)
        {
            _connection = connection;
            _lease = lease;
        }

        public void Dispose()
        {
            var lease = Interlocked.Exchange(ref _lease, null);
            if (lease == null) return;
            _connection._btree?.EndWriterTurn();
            try { lease.Dispose(); }
            finally
            {
                _connection.TransientWriterDisposed(this);
            }
        }
    }
}
