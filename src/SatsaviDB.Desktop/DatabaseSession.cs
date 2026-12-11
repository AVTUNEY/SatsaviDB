using System;
using System.Threading;
using System.Threading.Tasks;
using SatsaviDB;

namespace SatsaviDB.Desktop;

internal sealed class DatabaseSession : IAsyncDisposable
{
    private readonly SatsaviConnection _connection;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _disposed;

    private DatabaseSession(string path, SatsaviConnection connection)
    {
        Path = path;
        _connection = connection;
    }

    public string Path { get; }

    public static Task<DatabaseSession> OpenAsync(string path) => Task.Run(() =>
    {
        var connection = new SatsaviConnection(path);
        try
        {
            connection.Open();
            return new DatabaseSession(path, connection);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    });

    public async Task<T> RunAsync<T>(Func<SatsaviConnection, CancellationToken, T> work, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return await Task.Run(() => work(_connection, cancellationToken), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Dispose();
        }
        finally
        {
            _gate.Release();
        }
    }
}
