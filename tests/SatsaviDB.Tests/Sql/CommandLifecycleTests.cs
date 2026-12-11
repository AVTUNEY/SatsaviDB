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

    [Fact]
    public void StaleCommandReference_StaysDisposedAfterNewCommandsAreCreated()
    {
        SatsaviCommand stale = _conn.CreateCommand("SELECT 1");
        stale.Dispose();

        var fresh = new List<SatsaviCommand>();
        try
        {
            for (int i = 0; i < 64; i++)
            {
                SatsaviCommand command = _conn.CreateCommand($"SELECT {i + 100}");
                Assert.NotSame(stale, command);
                fresh.Add(command);
            }

            Assert.Throws<ObjectDisposedException>(() => stale.ExecuteScalar());
            Assert.Throws<ObjectDisposedException>(() => stale.ExecuteNonQuery());
            Assert.Throws<ObjectDisposedException>(() => stale.ExecuteReader());
            Assert.Throws<ObjectDisposedException>(() => stale.CommandText = "SELECT 2");
            Assert.Throws<ObjectDisposedException>(() => stale.Connection = _conn);
            Assert.Throws<ObjectDisposedException>(stale.Prepare);
            stale.Dispose();

            for (int i = 0; i < fresh.Count; i++)
            {
                Assert.Equal($"SELECT {i + 100}", fresh[i].CommandText);
                Assert.Same(_conn, fresh[i].Connection);
                Assert.Equal((long)(i + 100), fresh[i].ExecuteScalar());
            }
        }
        finally
        {
            foreach (SatsaviCommand command in fresh)
                command.Dispose();
        }
    }

    [Fact]
    public void DisposingDirectlyConstructedCommand_DoesNotAffectLaterCommands()
    {
        var direct = new SatsaviCommand("SELECT 1", _conn);
        direct.Parameters.AddWithValue("@unused", 1);
        direct.Dispose();

        using SatsaviCommand next = _conn.CreateCommand("SELECT 7");
        Assert.NotSame(direct, next);
        Assert.Empty(next.Parameters.All);
        direct.Dispose();
        Assert.Equal(7L, next.ExecuteScalar());
        Assert.Throws<ObjectDisposedException>(() => direct.ExecuteScalar());
    }

    [Fact]
    public void FailedReaderReexecution_DoesNotReleaseAnotherReadersLease()
    {
        DbHelper.Exec(_conn, "CREATE TABLE uniq(x INTEGER UNIQUE)");
        using SatsaviCommand failing = _conn.CreateCommand("INSERT INTO uniq(x) VALUES (1)");
        using (SatsaviDataReader first = failing.ExecuteReader())
            Assert.False(first.Read());

        SatsaviException error = Assert.Throws<SatsaviException>(() => failing.ExecuteReader());
        Assert.Contains("UNIQUE", error.Message);

        using SatsaviCommand open = _conn.CreateCommand("SELECT 1 UNION ALL SELECT 2");
        using SatsaviDataReader reader = open.ExecuteReader();
        Assert.True(reader.Read());

        failing.Dispose();

        using SatsaviCommand other = _conn.CreateCommand("SELECT 3");
        InvalidOperationException overlap = Assert.Throws<InvalidOperationException>(() => other.ExecuteScalar());
        Assert.Contains("Concurrent operations", overlap.Message);
        Assert.True(reader.Read());
        Assert.False(reader.Read());
        Assert.Equal(3L, other.ExecuteScalar());
    }

    [Fact]
    public void FailedFirstReaderExecution_ReleasesTheLeaseExactlyOnce()
    {
        DbHelper.Exec(_conn, "CREATE TABLE uniq2(x INTEGER UNIQUE)");
        DbHelper.Exec(_conn, "INSERT INTO uniq2 VALUES (1)");
        using SatsaviCommand failing = _conn.CreateCommand("INSERT INTO uniq2(x) VALUES (1)");
        Assert.Throws<SatsaviException>(() => failing.ExecuteReader());

        using SatsaviCommand open = _conn.CreateCommand("SELECT 1 UNION ALL SELECT 2");
        using SatsaviDataReader reader = open.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Throws<InvalidOperationException>(() => failing.ExecuteReader());
        failing.Dispose();

        using SatsaviCommand other = _conn.CreateCommand("SELECT 3");
        Assert.Throws<InvalidOperationException>(() => other.ExecuteScalar());
    }
}
