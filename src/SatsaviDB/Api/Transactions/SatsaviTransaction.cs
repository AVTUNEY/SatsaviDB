namespace SatsaviDB;

public sealed class SatsaviTransaction : IDisposable
{
    private readonly SatsaviConnection _conn;

    public SatsaviConnection Connection => _conn;
    public TransactionIsolationLevel IsolationLevel { get; }

    internal SatsaviTransaction(SatsaviConnection conn, TransactionIsolationLevel level)
    {
        _conn = conn;
        IsolationLevel = level;
        IsActive = true;
    }

    public bool IsActive { get; private set; }

    public void Commit()
    {
        CheckActive();
        _conn.CommitTransactionDirect();
        Finish();
    }

    public void Rollback()
    {
        if (!IsActive) return;
        _conn.RollbackTransactionDirect();
        Finish();
    }

    public void Rollback(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"ROLLBACK TO SAVEPOINT {QuoteSavepoint(savepoint)}");
    }

    public void Save(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"SAVEPOINT {QuoteSavepoint(savepoint)}");
    }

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

public enum TransactionIsolationLevel
{
    Deferred,
    Immediate,
    Exclusive,
}
