using SatsaviDB.IO;
using SatsaviDB.Storage;
using SatsaviDB.Infrastructure.Memory;

namespace SatsaviDB;

public sealed partial class SatsaviConnection
{
    /// <summary>
    /// Initializes a new instance of the satsavi connection type.
    /// </summary>
    /// <remarks>
    /// Construction does not perform I/O. Configure integrity verification,
    /// resource limits, cache sizing, durability, and lock timing before
    /// calling <see cref="Open"/> when they must govern database opening.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="connectionString"/> is null.</exception>
    public SatsaviConnection(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        ConnectionString = connectionString;
        ResourceLimits = new SatsaviResourceLimits(ClearQueryPlanCache);
        _executionMemory = new ExecutionMemoryBudget(ResourceLimits);
        Schema.TempSchemaOwner = this;
        SatsaviDB.Compiler.DatabaseSchema.TempSchemaFactory ??= CreateTempDatabaseFor;
    }

    private string ConnectionString { get; set; } = string.Empty;

    /// <summary>
    /// Gets is open.
    /// </summary>
    public bool IsOpen => _open && !_disposed;

    /// <summary>
    /// Gets whether an ambiguous storage failure made this connection unsafe
    /// for further database operations. Dispose and reopen a new connection.
    /// </summary>
    public bool IsPoisoned => _poisonCause != null;
    internal BTree? Btree => _btree;

    /// <summary>
    /// Opens the requested resource.
    /// </summary>
    /// <remarks>This synchronous method is idempotent but cannot reopen a disposed connection.</remarks>
    public void Open()
    {
        SatsaviApiGuard.ThrowIfDisposed(_disposed, this);
        if (_open) return;

        string dataSource = ParseDataSource();
        _openedDataSource = dataSource;
        try
        {
            OpenStorage(dataSource);
            Schema.MainFile = dataSource == ":memory:" ? "" : CanonicalFilePath.Resolve(dataSource);

            _btree?.SetCacheSize(_pageCacheSizePages);
            _open = true;
            if (dataSource != ":memory:")
            {
                _databaseEnvironment = DatabaseEnvironment.Acquire(dataSource);
                _btree?.ConfigureWalGroupCommit(CommitWalGroup);
                _btree?.ConfigureLocalConnectionProbe(SharesDatabaseWithOtherConnections);
                _btree?.ConfigureWalOpenProbes(() => HoldsWriterLease,
                    () => _databaseEnvironment?.HasGroupCommitInFlight == true);
            }
            _btree?.Bt?.Pager?.SetBusyTimeout(_busyTimeout);
            ValidateAndInitializeStorage(dataSource);
            if (_btree?.ReadSchemaCookie(out _observedSchemaCookie) != ResultCode.OK)
                _observedSchemaCookie = 0;
            LoadSchemaAndStatistics();
            ReportOpenRecovery();
            if (VerifyIntegrityOnOpen &&
                !string.Equals(ExecuteScalar("PRAGMA integrity_check")?.ToString(), "ok",
                    StringComparison.OrdinalIgnoreCase))
            {
                throw new SatsaviException(
                    "Database integrity check failed while opening.",
                    (int)ResultCode.Corrupt, 0, null, "integrity-check-open",
                    dataSource, _openedVfs?.GetLastError() ?? 0);
            }
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            int nativeErrorCode = _openedVfs?.GetLastError() ?? 0;
            CleanupFailedOpen();
            if (exception is SatsaviException)
                throw;
            throw new SatsaviException(
                $"An unexpected failure occurred while opening database '{dataSource}'.",
                (int)ResultCode.IoErr, 0, exception, "open", dataSource,
                nativeErrorCode);
        }
    }

    private void CleanupFailedOpen()
    {
        try
        {
            if (_open)
            {
                Close();
                return;
            }

            _btree?.Close();
            _btree = null;
            _openedVfs = null;
            _databaseEnvironment?.Release();
            _databaseEnvironment = null;
        }
        catch (Exception cleanupException) when (!SatsaviErrorHandling.IsCritical(cleanupException))
        {
            ReportSuppressedCleanupFailure(cleanupException, "failed-open-cleanup");
        }
    }

    private bool SharesDatabaseWithOtherConnections()
        => _databaseEnvironment?.HasOtherConnections == true;

    private void OpenStorage(string dataSource)
    {
        if (dataSource == ":memory:")
        {
            var memoryVfs = VirtualFileSystemFactory?.Invoke(":memory:") ?? MemoryVfs.Instance;
            _openedVfs = memoryVfs;
            VfsRegistry.Register(memoryVfs, makeDefault: true);
            var rc = BTree.Open(memoryVfs, ":memory:", this, out _btree,
                flags: BTreeConstants.Memory,
                vfsFlags: (int)(OpenFlags.Memory | OpenFlags.ReadWrite | OpenFlags.Create));
            if (rc != ResultCode.OK)
                throw new SatsaviException("Cannot create in-memory database.",
                    (int)rc, 0, null, "open", ":memory:",
                    memoryVfs.GetLastError());
            return;
        }

        var configuredVfs = VirtualFileSystemFactory?.Invoke(dataSource);
        IVirtualFileSystem fileVfs;
        if (configuredVfs == null)
        {
            _storageIoMetrics = new CountingVfsMetrics();
            fileVfs = new CountingVfs(new DefaultVfs(), _storageIoMetrics);
        }
        else
        {
            fileVfs = configuredVfs;
        }
        VfsRegistry.Register(fileVfs, makeDefault: true);
        _openedVfs = fileVfs;
        var openRc = BTree.Open(fileVfs, dataSource, this, out _btree,
            flags: 0,
            vfsFlags: (int)(OpenFlags.ReadWrite | OpenFlags.Create));
        if (openRc != ResultCode.OK)
            throw new SatsaviException($"Cannot open database '{dataSource}'.",
                (int)openRc, 0, null, "open", dataSource,
                fileVfs.GetLastError());
    }

    private void ValidateAndInitializeStorage(string dataSource)
    {
        if (!TakeValidationLock(dataSource) || _btree == null)
            return;
        if (dataSource == ":memory:")
        {
            InitializeEmptyStorage(dataSource);
            return;
        }

        _btree.ReleaseIdleReadSnapshot();
        using IDisposable writerGate = AcquireWriterGate(dataSource);
        if (TakeValidationLock(dataSource))
            InitializeEmptyStorage(dataSource);
    }

    private bool TakeValidationLock(string dataSource)
    {
        var headerRc = _btree?.Bt?.Pager?.SharedLock() ?? ResultCode.OK;
        if (headerRc != ResultCode.OK)
        {
            Close();
            throw new SatsaviException(
                $"Cannot validate database '{dataSource}': {headerRc}.",
                (int)headerRc, 0, null, "validate-open", dataSource,
                _openedVfs?.GetLastError() ?? 0);
        }
        int openedPageCount = 0;
        _btree?.Bt?.Pager?.PageCount(out openedPageCount);
        return openedPageCount == 0;
    }

    private void InitializeEmptyStorage(string dataSource)
    {
        var initializeRc = _btree!.BeginTrans(1, out _);
        if (initializeRc == ResultCode.OK)
            initializeRc = _btree.Commit();
        if (initializeRc != ResultCode.OK)
        {
            Close();
            throw new SatsaviException(
                $"Cannot initialize database '{dataSource}'.",
                (int)initializeRc, 0, null, "initialize", dataSource,
                _openedVfs?.GetLastError() ?? 0);
        }
    }

    private string ParseDataSource()
    {
        var dataSource = ConnectionString.Trim();
        if (dataSource.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase))
            dataSource = dataSource["Data Source=".Length..].Trim();
        if (dataSource.StartsWith("DataSource=", StringComparison.OrdinalIgnoreCase))
            dataSource = dataSource["DataSource=".Length..].Trim();
        if (dataSource.Length >= 2 && dataSource[0] == '"' && dataSource[^1] == '"')
            dataSource = dataSource[1..^1];
        return string.IsNullOrWhiteSpace(dataSource) ? "database.satsavi" : dataSource;
    }

    private void Close()
    {
        if (!_open) return;
        InvalidateFtsCaches();
        _currentTransaction?.Dispose();
        CloseAttachedDatabases(simulateCrash: false);
        try
        {
            _writerOwnership?.Dispose();
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            ReportSuppressedCleanupFailure(exception, "writer-lease-dispose");
        }
        _writerOwnership = null;
        try
        {
            _btree?.Close();
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            ReportSuppressedCleanupFailure(exception, "storage-close");
        }
        _btree = null;
        _open = false;
        try
        {
            _databaseEnvironment?.Release();
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            ReportSuppressedCleanupFailure(exception, "environment-release");
        }
        _databaseEnvironment = null;
        _openedVfs = null;
    }

    internal void SimulateCrashCloseForTests()
    {
        if (!_open) return;
        InvalidateFtsCaches();
        CloseAttachedDatabases(simulateCrash: true);
        _databaseEnvironment?.SimulateCrashClose();
        _writerOwnership?.Dispose();
        _writerOwnership = null;
        _btree?.SimulateCrashCloseForTests();
        _btree = null;
        _currentTransaction = null;
        InExplicitTransaction = false;
        _open = false;
        _databaseEnvironment?.Release();
        _databaseEnvironment = null;
    }

    /// <summary>
    /// Releases the resources used by this instance.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        DisposeJsonCache();
        Close();
        _queryPlanCache.Dispose();
        _disposed = true;
        if (DeleteFilesOnDispose && _openedDataSource is { } path && path != ":memory:")
            DeleteDatabaseArtifacts(path);
    }

    private void DisposeJsonCache()
    {
        _lastJsonDocument?.Dispose();
        _lastJsonDocument = null;
        _lastJsonText = null;
        if (_lastJsonUtf8 == null) return;
        System.Buffers.ArrayPool<byte>.Shared.Return(_lastJsonUtf8);
        _lastJsonUtf8 = null;
        _lastJsonUtf8Length = 0;
    }

    private static void DeleteDatabaseArtifacts(string path)
    {
        foreach (var suffix in new[]
                 { "", "-journal", "-wal", ".lock", ".lock.writer", ".lock.pending", ".writer-owner" })
        {
            try { File.Delete(path + suffix); }
            catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception)) { }
        }
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.Delete(directory);
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception)) { }
    }

    private void ReportOpenRecovery()
    {
        long recoveries = _btree?.Bt?.Pager?.OperationalMetrics().Recoveries ?? 0;
        if (recoveries > 0)
            ReportDiagnostic(SatsaviDiagnosticKind.Recovery,
                $"Rolled back {recoveries} interrupted transaction(s) from a hot journal while opening.",
                operation: "open");
    }
}
