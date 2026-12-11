using SatsaviDB.Compiler;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;

namespace SatsaviDB;

/// <summary>
/// Represents a reusable SQL command associated with a connection.
/// </summary>
/// <remarks>
/// Commands execute synchronously. A command and any active reader it produces
/// must not be used concurrently. Reusing the command and its typed parameters
/// avoids repeated setup allocations; dispose it to return internal statements
/// and buffers to their owning connection.
/// </remarks>
public sealed class SatsaviCommand : IDisposable
{
    private SatsaviStatement? _compiled;
    private long _compiledPlanGeneration;
    private SatsaviDataReader? _cachedReader;
    private bool _disposed;
    private StatementTraits _traits;
    private Action? _releaseReaderOperationCallback;
    private IDisposable? _readerWriterGate;
    private SatsaviConnection? _readerConnection;
    private int _readerLease;
    private SatsaviConnection? _connection;
    private SatsaviTransaction? _transaction;
    private ParameterSlotMap? _slotMap;
    private SatsaviParameterCollection? _parameters;
    private static readonly List<SatsaviParameter> s_noParameters = [];
    private static readonly Action NoopReleaseOperation = static () => { };
    internal bool BypassOperationLease { get; set; }

    /// <summary>
    /// Initializes a new instance of the satsavi command type.
    /// </summary>
    public SatsaviCommand() { }

    /// <summary>
    /// Initializes a new instance of the satsavi command type.
    /// </summary>
    public SatsaviCommand(string sql)
    {
        CommandText = sql;
    }

    /// <summary>
    /// Initializes a new instance of the satsavi command type.
    /// </summary>
    public SatsaviCommand(string sql, SatsaviConnection connection)
    {
        CommandText = sql;
        Connection = connection;
    }

    /// <summary>
    /// Initializes a new instance of the satsavi command type.
    /// </summary>
    public SatsaviCommand(string sql, SatsaviConnection connection, SatsaviTransaction? transaction)
    {
        CommandText = sql;
        Connection = connection;
        Transaction = transaction;
    }

    private string _commandText = string.Empty;
    /// <summary>
    /// Gets command text.
    /// </summary>
    public string CommandText
    {
        get => _commandText;
        set
        {
            ThrowIfDisposed();
            ArgumentNullException.ThrowIfNull(value);
            if (_commandText != value)
            {
                _commandText = value;
                _slotMap = null;
                _traits = StatementTraits.None;
                ReleaseReader();
                ReleaseCompiled();
            }
        }
    }
    /// <summary>
    /// Gets or sets the connection that owns command execution.
    /// </summary>
    /// <remarks>
    /// Assigning a different connection releases any active reader and prepared
    /// statement so the next execution compiles against the new database.
    /// </remarks>
    public SatsaviConnection? Connection
    {
        get => _connection;
        set
        {
            ThrowIfDisposed();
            if (ReferenceEquals(_connection, value)) return;
            ReleaseReader();
            ReleaseCompiled();
            _connection = value;
        }
    }
    /// <summary>
    /// Gets or sets the transaction associated with this command.
    /// </summary>
    public SatsaviTransaction? Transaction
    {
        get => _transaction;
        set
        {
            ThrowIfDisposed();
            _transaction = value;
        }
    }
    /// <summary>
    /// Gets parameters.
    /// </summary>
    public SatsaviParameterCollection Parameters => _parameters ??= new();

    /// <summary>
    /// Compiles the current SQL text for repeated execution.
    /// </summary>
    public void Prepare()
    {
        ThrowIfDisposed();
        EnsureConnection();
        ReleaseReader();
        ReleaseCompiled();
        _compiled = Connection!.Prepare(CommandText, Traits);
        _compiledPlanGeneration = Connection.PlanGeneration;
    }

    /// <summary>
    /// Executes the command and returns a forward-only streaming reader.
    /// </summary>
    /// <remarks>The caller owns and must dispose the returned reader.</remarks>
    public SatsaviDataReader ExecuteReader()
    {
        ThrowIfDisposed();
        EnsureConnection();
        var connection = Connection!;
        if (!BypassOperationLease) connection.YieldWriterOwnership();
        int lease = BypassOperationLease ? 0 : connection.EnterOperation();
        IDisposable? writerGate = null;
        bool leaseTransferred = false;
        try
        {
            if (!BypassOperationLease && RequiresWriterOwnership())
                writerGate = connection.EnterWriterGate(
                    retainForConnection: !UsesTransientWriterLease,
                    attachSharedStorage: true);
            EnsureCompiled();
            BindParameters(_compiled!);
            Action releaseOperation;
            if (BypassOperationLease)
            {
                releaseOperation = NoopReleaseOperation;
            }
            else
            {
                _readerWriterGate = writerGate;
                _readerLease = lease;
                _readerConnection = connection;
                writerGate = null;
                leaseTransferred = true;
                releaseOperation = _releaseReaderOperationCallback ??= ReleaseReaderOperation;
            }
            if (_cachedReader == null)
                _cachedReader = new SatsaviDataReader(_compiled!,
                    releaseOperation);
            else
                _cachedReader.Rebind(_compiled!,
                    releaseOperation);
            return _cachedReader;
        }
        catch
        {
            writerGate?.Dispose();
            if (leaseTransferred)
                ReleaseReaderOperation();
            else
                connection.ExitOperation(lease);
            throw;
        }
    }

    /// <summary>
    /// Executes the command and returns the number of affected rows.
    /// </summary>
    public int ExecuteNonQuery()
    {
        ThrowIfDisposed();
        EnsureConnection();
        var connection = Connection!;
        int lease = BypassOperationLease ? 0 : connection.EnterOperation();
        IDisposable? writerGate = null;
        try
        {
        if (!BypassOperationLease && RequiresWriterOwnership())
            writerGate = Connection!.EnterWriterGate(
                retainForConnection: !UsesTransientWriterLease && !IsPragma,
                attachSharedStorage: !IsPragma);
        if (_compiled != null)
        {
            _compiled.InternalVdbe.Btree = Connection!.Btree;
            _compiled.InternalVdbe.Db = Connection;
        }
        if (_compiled == null || !WritesData || IsMultiStatement)
        {
            if (TryExecuteTclDirectNonQuery(out int tclChanges))
                return tclChanges;
            if (TryExecutePragmaDirectNonQuery(out int pragmaChanges))
                return pragmaChanges;
            if (TryExecuteScriptNonQuery(out int scriptChanges))
                return scriptChanges;
        }

        EnsureCompiled();
        BindParameters(_compiled!);
        StepResult result;
        do
        {
            result = _compiled!.Step();
        } while (result == StepResult.Row);
        long changes = _compiled.Changes;
        string? errMsg = _compiled.ErrMsg;
        int errorCode = _compiled.ErrorCode;
        int extendedErrorCode = _compiled.ExtendedErrorCode;
        _compiled.Reset();
        if (result == StepResult.Error)
            throw new SatsaviException(
                errMsg ?? "Error executing statement.", errorCode, extendedErrorCode);

        InvalidateCachesAfterExecution(AffectsPlans, WritesData);

        return (int)changes;
        }
        finally
        {
            writerGate?.Dispose();
            connection.ExitOperation(lease);
        }
    }

    private bool TryExecutePragmaDirectNonQuery(out int totalChanges)
    {
        totalChanges = 0;
        if (string.IsNullOrWhiteSpace(_commandText))
            return false;

        var trimmed = _commandText.AsSpan().Trim();
        if (trimmed.Length == 0 || trimmed.IndexOf(';') >= 0)
            return false;

        if (HasParameters)
            return false;

        if (!trimmed.StartsWith("PRAGMA", StringComparison.OrdinalIgnoreCase))
            return false;

        EnsureConnection();

        Statement ast;
        try
        {
            var parser = new Parser(_commandText, limits: Connection!.ResourceLimits);
            ast = parser.ParseOne();
        }
        catch (SatsaviParseException)
        {
            return false;
        }

        if (ast is not PragmaStmt pragma ||
            pragma.Value == null ||
            !string.Equals(pragma.Name, "cache_size", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (pragma.Value.Kind != ExprKind.Lit_Int)
            throw new SatsaviException("PRAGMA cache_size requires an integer value.");

        var requested = pragma.Value.IntVal;
        var pages = requested < 0 ? -requested : requested;
        if (pages > int.MaxValue)
            throw new SatsaviException("PRAGMA cache_size value is too large.");

        Connection!.PageCacheSizePages = Math.Max(1, (int)pages);
        InvalidateCachesAfterExecution(planAffecting: false, dataAffecting: false);
        return true;
    }

    private bool TryExecuteScriptNonQuery(out int totalChanges)
    {
        totalChanges = 0;
        if (string.IsNullOrWhiteSpace(_commandText) || _commandText.IndexOf(';') < 0)
            return false;
        if (_commandText.TrimStart().StartsWith("CREATE TRIGGER", StringComparison.OrdinalIgnoreCase))
            return false;

        EnsureConnection();
        var parser = new Parser(_commandText, limits: Connection!.ResourceLimits);
        var statements = parser.ParseAll();
        if (statements.Count <= 1)
            return false;

        if (HasParameters)
            throw new InvalidOperationException("Parameters are not supported for multi-statement ExecuteNonQuery scripts.");
        RefreshSnapshot(Connection!);

        bool invalidatePlanCaches = false;
        bool invalidateResultCaches = false;
        foreach (var ast in statements)
        {
            using var stmt = SqlStatementCompiler.Compile(
                ast,
                Connection!.Schema,
                caseSensitiveLike: Connection.CaseSensitiveLike);
            stmt.InternalVdbe.ZSql = _commandText;
            stmt.InternalVdbe.Btree = Connection.Btree;
            stmt.InternalVdbe.Db = Connection;

            var result = stmt.Step();
            long changes = stmt.Changes;
            string? errMsg = stmt.ErrMsg;
            int errorCode = stmt.ErrorCode;
            int extendedErrorCode = stmt.ExtendedErrorCode;
            stmt.Reset();

            if (result == StepResult.Error)
                throw new SatsaviException(errMsg ?? "Error executing statement.", errorCode, extendedErrorCode);

            totalChanges += (int)changes;
            StatementTraits traits = StatementClassifier.ClassifyStatement(ast);
            invalidatePlanCaches |= (traits & StatementTraits.PlanAffecting) != 0;
            invalidateResultCaches |= (traits & (StatementTraits.PlanAffecting | StatementTraits.DataWrite)) != 0;
        }

        InvalidateCachesAfterExecution(invalidatePlanCaches, invalidateResultCaches);

        return true;
    }

    private bool TryExecuteTclDirectNonQuery(out int totalChanges)
    {
        totalChanges = 0;
        if (string.IsNullOrWhiteSpace(_commandText))
            return false;

        var trimmed = _commandText.AsSpan().Trim();
        if (trimmed.Length == 0 || trimmed.IndexOf(';') >= 0)
            return false;

        if (HasParameters)
            return false;

        if (!trimmed.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("COMMIT", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("END", StringComparison.OrdinalIgnoreCase) &&
            !trimmed.StartsWith("ROLLBACK", StringComparison.OrdinalIgnoreCase))
            return false;

        EnsureConnection();

        Statement ast;
        try
        {
            var parser = new Parser(_commandText, limits: Connection!.ResourceLimits);
            ast = parser.ParseOne();
        }
        catch (SatsaviParseException)
        {
            return false;
        }

        switch (ast)
        {
            case BeginStmt beg:
                try
                {
                    Connection!.BeginTransactionDirect(beg.Mode switch
                    {
                        TransactionMode.Immediate => TransactionIsolationLevel.Immediate,
                        TransactionMode.Exclusive => TransactionIsolationLevel.Exclusive,
                        _ => TransactionIsolationLevel.Deferred,
                    });
                    return true;
                }
                catch (InvalidOperationException ex)
                {
                    throw TransactionControlError("cannot start a transaction within a transaction", ex);
                }
            case CommitStmt:
                try
                {
                    Connection!.CommitTransactionDirect();
                    return true;
                }
                catch (InvalidOperationException ex)
                {
                    throw TransactionControlError("cannot commit - no transaction is active", ex);
                }
            case RollbackStmt rb when rb.Savepoint == null:
                try
                {
                    Connection!.RollbackTransactionDirect();
                    return true;
                }
                catch (InvalidOperationException ex)
                {
                    throw TransactionControlError("cannot rollback - no transaction is active", ex);
                }
            default:
                return false;
        }
    }

    private static SatsaviException TransactionControlError(string message, InvalidOperationException cause)
        => new(message, (int)ResultCode.Error, (int)ResultCode.Error, cause);

    private static void RefreshSnapshot(SatsaviConnection connection)
    {
        ResultCode rc = connection.RefreshReadSnapshot(out _);
        if (rc != ResultCode.OK)
            throw new SatsaviException($"cannot refresh database snapshot: {rc}", rc);
    }

    private StatementTraits Traits
        => _traits != StatementTraits.None ? _traits : _traits = StatementClassifier.Classify(_commandText);

    private bool AffectsPlans => (Traits & StatementTraits.PlanAffecting) != 0;

    private bool WritesData => (Traits & StatementTraits.DataWrite) != 0;

    private bool HasParameters => _parameters is { Count: > 0 };

    private bool IsPragma => (Traits & StatementTraits.Pragma) != 0;

    private bool IsMultiStatement => (Traits & StatementTraits.MultiStatement) != 0;

    private bool UsesTransientWriterLease => StatementClassifier.UsesTransientWriterLease(Traits);

    private bool RequiresWriterOwnership() => StatementClassifier.RequiresWriter(Traits);

    private void InvalidateCachesAfterExecution(bool planAffecting, bool dataAffecting,
        SatsaviConnection? executionConnection = null)
    {
        if (!planAffecting && !dataAffecting)
            return;

        if (dataAffecting)
        {
            var connection = executionConnection ?? Connection;
            connection?.NoteDataChange();
            connection?.InvalidateFtsCaches();
            QueryResultCache.Invalidate();
        }

        if (planAffecting)
        {
            // The compiler has already applied this connection's DDL to its
            // in-memory schema. Mark the committed cookie as observed so the
            // next statement does not discard and reload that same schema.
            var connection = executionConnection ?? Connection;
            connection?.ObserveOwnSchemaCookie();
            GlobalConfig.Instance.QueryPlanCache.Clear();
            connection?.ClearQueryPlanCache();
            connection?.InvalidateSchemaKey();
        }
    }

    /// <summary>
    /// Executes the command and returns the first column of the first row, or
    /// <see langword="null"/> when no value is produced.
    /// </summary>
    public object? ExecuteScalar()
    {
        ThrowIfDisposed();
        EnsureConnection();
        var connection = Connection!;
        int lease = BypassOperationLease ? 0 : connection.EnterOperation();
        IDisposable? writerGate = null;
        try
        {
            if (!BypassOperationLease && RequiresWriterOwnership())
                writerGate = connection.EnterWriterGate(
                    retainForConnection: !UsesTransientWriterLease,
                    attachSharedStorage: true);
            EnsureCompiled();
            BindParameters(_compiled!);
            object? value = null;
            StepResult result = _compiled!.Step();
            if (result == StepResult.Row)
            {
                value = _compiled.ColumnValue(0);
                if (WritesData)
                {
                    do
                    {
                        result = _compiled.Step();
                    } while (result == StepResult.Row);
                }
            }
            string? errMsg = _compiled.ErrMsg;
            int errorCode = _compiled.ErrorCode;
            int extendedErrorCode = _compiled.ExtendedErrorCode;
            _compiled.Reset();

            if (result == StepResult.Error)
                throw new SatsaviException(
                    errMsg ?? "Error executing statement.", errorCode, extendedErrorCode);

            InvalidateCachesAfterExecution(
                AffectsPlans, WritesData, connection);
            return value;
        }
        finally
        {
            writerGate?.Dispose();
            connection.ExitOperation(lease);
        }
    }

    private void BindParameters(SatsaviStatement stmt)
    {
        ParameterSlotMap slots = _slotMap ??= ParameterSlotMap.Build(_commandText);
        List<SatsaviParameter> list = _parameters?.InternalList ?? s_noParameters;
        int slotCount = slots.SlotCount;
        if (slotCount == 0)
        {
            BindExplicitSlots(stmt, list);
            return;
        }

        Span<bool> bound = slotCount <= 256 ? stackalloc bool[slotCount] : new bool[slotCount];
        bool hasPositional = false;
        for (int i = 0; i < list.Count; i++)
        {
            SatsaviParameter p = list[i];
            int idx = ResolveSlot(slots, p);
            if (idx == ParameterSlotMap.AmbiguousSlot)
                SatsaviApiGuard.ThrowAmbiguousParameterName(p.ParameterName);
            if (idx <= 0)
            {
                hasPositional = true;
                continue;
            }
            BindParameter(stmt, idx, p);
            if (idx <= slotCount)
                bound[idx - 1] = true;
        }

        if (hasPositional)
        {
            for (int i = 0; i < list.Count; i++)
            {
                SatsaviParameter p = list[i];
                int idx = ResolveSlot(slots, p);
                if (idx > 0)
                    continue;
                int slot = NextPositionalSlot(slots, bound, anonymousOnly: idx < 0);
                if (slot < 0)
                    continue;
                BindParameter(stmt, slot + 1, p);
                bound[slot] = true;
            }
        }

        for (int i = 0; i < slotCount; i++)
        {
            if (!bound[i])
                stmt.BindNull(i + 1);
        }
    }

    private static int NextPositionalSlot(ParameterSlotMap slots, Span<bool> bound, bool anonymousOnly)
    {
        for (int slot = 0; slot < bound.Length; slot++)
        {
            if (!bound[slot] && (!anonymousOnly || !slots.IsNamedSlot(slot + 1)))
                return slot;
        }
        return -1;
    }

    private static int ResolveSlot(ParameterSlotMap slots, SatsaviParameter p)
        => p.ParameterIndex > 0 ? p.ParameterIndex : slots.Resolve(p.ParameterName);

    private static void BindExplicitSlots(SatsaviStatement stmt, List<SatsaviParameter> list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            SatsaviParameter p = list[i];
            if (p.ParameterIndex > 0)
                BindParameter(stmt, p.ParameterIndex, p);
        }
    }

    private static void BindParameter(SatsaviStatement stmt, int idx, SatsaviParameter p)
    {
        if (p.HasTypedValue)
            BindTypedValue(stmt, idx, p);
        else
            BindValue(stmt, idx, p.Value);
    }

    private static void BindTypedValue(SatsaviStatement stmt, int idx, SatsaviParameter p)
    {
        switch (p.TypedKind)
        {
            case SatsaviParameter.TypeKind.Null: stmt.BindNull(idx); break;
            case SatsaviParameter.TypeKind.Int64: stmt.BindInt64(idx, p.TypedI64); break;
            case SatsaviParameter.TypeKind.Double: stmt.BindDouble(idx, p.TypedR8); break;
            case SatsaviParameter.TypeKind.Text: stmt.BindText(idx, p.TypedStr); break;
            case SatsaviParameter.TypeKind.Blob: stmt.BindBlob(idx, p.TypedBlob); break;
            default: BindValue(stmt, idx, p.Value); break;
        }
    }

    private static void BindValue(SatsaviStatement stmt, int idx, object? value)
    {
        switch (value)
        {
            case null: stmt.BindNull(idx); break;
            case DBNull: stmt.BindNull(idx); break;
            case bool b: stmt.BindInt64(idx, b ? 1 : 0); break;
            case byte v: stmt.BindInt64(idx, v); break;
            case short v: stmt.BindInt64(idx, v); break;
            case int v: stmt.BindInt64(idx, v); break;
            case long v: stmt.BindInt64(idx, v); break;
            case float v: stmt.BindDouble(idx, v); break;
            case double v: stmt.BindDouble(idx, v); break;
            case decimal v: stmt.BindDouble(idx, (double)v); break;
            case string v: stmt.BindText(idx, v); break;
            case byte[] v: stmt.BindBlob(idx, v); break;
            case DateTime v: stmt.BindText(idx, v.ToString("o")); break;
            case DateTimeOffset v: stmt.BindText(idx, v.ToString("o")); break;
            case Guid v: stmt.BindText(idx, v.ToString()); break;
            default: stmt.BindText(idx, value.ToString()); break;
        }
    }

    private void EnsureConnection()
    {
        ThrowIfDisposed();
        var connection = SatsaviApiGuard.RequireCommandConnection(Connection);
        SatsaviApiGuard.ThrowIfConnectionClosed(connection.IsOpen);
        if (_transaction != null)
            SatsaviApiGuard.ValidateCommandTransaction(_transaction, connection);
    }

    private void ThrowIfDisposed()
    {
        SatsaviApiGuard.ThrowIfDisposed(_disposed, this);
    }

    private void ClearState()
    {
        ReleaseReader();
        ReleaseCompiled();
        _commandText = string.Empty;
        _slotMap = null;
        _traits = StatementTraits.None;
        BypassOperationLease = false;
        _releaseReaderOperationCallback = null;
        _readerWriterGate?.Dispose();
        _readerWriterGate = null;
        _readerConnection = null;
        _readerLease = 0;
        _connection = null;
        _transaction = null;
    }

    private void EnsureCompiled()
    {
        EnsureConnection();
        var snapshotRc = Connection!.RefreshReadSnapshot(out var schemaChanged);
        if (snapshotRc != ResultCode.OK)
            throw new SatsaviException($"cannot refresh database snapshot: {snapshotRc}", snapshotRc);
        if (schemaChanged || _compiledPlanGeneration != Connection.PlanGeneration)
            ReleaseCompiled();
        if (_compiled == null)
            Prepare();
    }

    /// <summary>
    /// Releases the resources used by this instance.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ClearState();
    }

    private void ReleaseReader()
    {
        _cachedReader?.Dispose();
    }

    private void ReleaseReaderOperation()
    {
        var connection = Interlocked.Exchange(ref _readerConnection, null);
        if (connection == null)
            return;
        int lease = _readerLease;
        _readerLease = 0;
        try
        {
            InvalidateCachesAfterExecution(AffectsPlans, WritesData, connection);
        }
        finally
        {
            Interlocked.Exchange(ref _readerWriterGate, null)?.Dispose();
            connection.ExitOperation(lease);
        }
    }

    private void ReleaseCompiled()
    {
        if (_compiled == null)
            return;

        StatementPool.Return(_compiled);
        _compiled = null;
    }
}
