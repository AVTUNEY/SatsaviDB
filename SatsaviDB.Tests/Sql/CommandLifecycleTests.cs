using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CommandLifecycleTests : IDisposable
{
    private readonly SatsaviConnection _conn;

    public CommandLifecycleTests()
    {
        _conn = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(_conn, "CREATE TABLE t(id INT PRIMARY KEY, v TEXT)");
    }

    public void Dispose()
    {
        _conn.Dispose();
    }

    [Fact]
    public void DisposedCommand_ThrowsOnReuse()
    {
        var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT 1";
        cmd.Dispose();

        Assert.Throws<ObjectDisposedException>(() => cmd.ExecuteScalar());
        Assert.Throws<ObjectDisposedException>(() => cmd.CommandText = "SELECT 2");
    }

    [Fact]
    public void PooledCommand_CanBeRentedAgainAfterDispose()
    {
        using (var first = _conn.CreateCommand())
        {
            first.CommandText = "INSERT INTO t VALUES (1, 'a')";
            first.ExecuteNonQuery();
        }

        using var second = _conn.CreateCommand();
        second.CommandText = "SELECT COUNT(*) FROM t";

        Assert.Equal(1L, second.ExecuteScalar());
    }
}
