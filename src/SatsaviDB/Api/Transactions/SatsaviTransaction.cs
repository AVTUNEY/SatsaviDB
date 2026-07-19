namespace SatsaviDB;

/// <summary>
/// Represents the active transaction owned by a connection.
/// </summary>
/// <remarks>
/// Only one transaction may be active on a connection. Commit and rollback are
/// synchronous. Disposing an active transaction rolls it back; disposing a
/// completed transaction has no effect. Ending the transaction through SQL on
/// the owning connection also marks this object inactive.
/// </remarks>
public sealed class SatsaviTransaction : IDisposable
{
    private readonly SatsaviConnection _conn;

    /// <summary>
    /// Gets connection.
    /// </summary>
    public SatsaviConnection Connection => _conn;
    /// <summary>
    /// Gets isolation level.
    /// </summary>
    public TransactionIsolationLevel IsolationLevel { get; }

    internal SatsaviTransaction(SatsaviConnection conn, TransactionIsolationLevel level)
    {
        _conn = conn;
        IsolationLevel = level;
        IsActive = true;
    }

    /// <summary>
    /// Gets whether the transaction can still be committed or rolled back.
    /// </summary>
    public bool IsActive { get; private set; }

    /// <summary>
    /// Commits the current transaction.
    /// </summary>
    public void Commit()
    {
        CheckActive();
        _conn.CommitTransactionDirect();
        Finish();
    }

    /// <summary>
    /// Rolls back the current transaction.
    /// </summary>
    /// <remarks>The savepoint name is quoted as an SQL identifier.</remarks>
    public void Rollback()
    {
        if (!IsActive) return;
        _conn.RollbackTransactionDirect();
        Finish();
    }

    /// <summary>
    /// Rolls back the current transaction.
    /// </summary>
    public void Rollback(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"ROLLBACK TO SAVEPOINT {QuoteSavepoint(savepoint)}");
    }

    /// <summary>
    /// Performs the save operation.
    /// </summary>
    /// <remarks>The savepoint name is quoted as an SQL identifier.</remarks>
    public void Save(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"SAVEPOINT {QuoteSavepoint(savepoint)}");
    }

    /// <summary>
    /// Performs the release operation.
    /// </summary>
    /// <remarks>The savepoint name is quoted as an SQL identifier.</remarks>
    public void Release(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"RELEASE {QuoteSavepoint(savepoint)}");
    }

    private static string QuoteSavepoint(string savepoint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(savepoint);
        return $"\"{savepoint.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private void CheckActive()
    {
        SatsaviApiGuard.ThrowIfTransactionInactive(IsActive);
    }

    private void Finish()
    {
        IsActive = false;
        _conn.ClearTransaction();
    }

    internal void CompleteExternally()
    {
        IsActive = false;
    }

    /// <summary>
    /// Releases the resources used by this instance.
    /// </summary>
    public void Dispose()
    {
        if (!IsActive) return;
        try
        {
            Rollback();
        }
        catch (Exception exception) when (!SatsaviErrorHandling.IsCritical(exception))
        {
            IsActive = false;
            _conn.ReportSuppressedCleanupFailure(exception, "transaction-dispose-rollback");
        }
    }
}

/// <summary>
/// Defines the supported transaction isolation level values.
/// </summary>
public enum TransactionIsolationLevel
{
    /// <summary>
    /// Represents the deferred value.
    /// </summary>
    Deferred,
    /// <summary>
    /// Represents the immediate value.
    /// </summary>
    Immediate,
    /// <summary>
    /// Represents the exclusive value.
    /// </summary>
    Exclusive,
}
