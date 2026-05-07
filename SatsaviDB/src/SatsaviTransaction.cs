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
        _conn.ExecuteNonQuery("COMMIT");
        Finish();
    }

    public void Rollback()
    {
        if (!IsActive) return;
        try { _conn.ExecuteNonQuery("ROLLBACK"); }
        catch { }
        Finish();
    }

    public void Rollback(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"ROLLBACK TO SAVEPOINT \"{savepoint}\"");
    }

    public void Save(string savepoint)
    {
        CheckActive();
        _conn.ExecuteNonQuery($"SAVEPOINT \"{savepoint}\"");
    }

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

    public void Dispose()
    {
        if (IsActive) Rollback();
    }
}

public enum TransactionIsolationLevel
{
    Deferred,
    Immediate,
    Exclusive,
}
