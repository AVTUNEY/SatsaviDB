namespace SatsaviDB;

/// <summary>
/// Represents the active transaction owned by a connection.
/// </summary>
/// <remarks>
/// Only one transaction may be active on a connection. Commit and rollback are
/// synchronous. Disposing an active transaction rolls it back; disposing a
/// completed transaction has no effect.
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
    public void Rollback()
    {
        if (!IsActive) return;
        try { _conn.RollbackTransactionDirect(); }
        catch { }
        Finish();
    }

    /// <summary>
    /// Rolls back the current transaction.
    /// </summary>
    public void Rollback(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"ROLLBACK TO SAVEPOINT \"{savepoint}\"");
    }

    /// <summary>
    /// Performs the save operation.
    /// </summary>
    public void Save(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"SAVEPOINT \"{savepoint}\"");
    }

    /// <summary>
    /// Performs the release operation.
    /// </summary>
    public void Release(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"RELEASE \"{savepoint}\"");
    }

    private void CheckActive()
    {
        if (!IsActive)
            throw new InvalidOperationException("Transaction is no longer active.");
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
        if (IsActive) Rollback();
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
