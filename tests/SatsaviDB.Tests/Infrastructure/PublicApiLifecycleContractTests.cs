using Xunit;

namespace SatsaviDB.Tests;

public sealed class PublicApiLifecycleContractTests
{
    [Fact]
    public void Connection_OpenAndDisposeAreIdempotent()
    {
        var connection = new SatsaviConnection(":memory:");

        Assert.False(connection.IsOpen);
        connection.Open();
        connection.Open();
        Assert.True(connection.IsOpen);

        connection.Dispose();
        connection.Dispose();
        Assert.False(connection.IsOpen);
        Assert.Throws<ObjectDisposedException>(connection.Open);
    }

    [Fact]
    public void Command_RequiresAnOpenConnection()
    {
        using var connection = new SatsaviConnection(":memory:");

        var exception = Assert.Throws<InvalidOperationException>(
            () => connection.CreateCommand("SELECT 1"));
        Assert.Equal("Connection is not open.", exception.Message);
    }

    [Fact]
    public void DisposedConnection_PreservesDisposedBeforeClosedOrdering()
    {
        var connection = new SatsaviConnection(":memory:");
        connection.Dispose();

        Assert.Throws<ObjectDisposedException>(connection.Open);
        Assert.Throws<ObjectDisposedException>(() => connection.CreateCommand("SELECT 1"));
        Assert.Throws<ObjectDisposedException>(() => connection.BeginTransaction());
    }

    [Fact]
    public void Command_ValidatesDisposedConnectionAndMissingConnectionInOrder()
    {
        var unbound = new SatsaviCommand("SELECT 1");
        var missing = Assert.Throws<InvalidOperationException>(unbound.ExecuteScalar);
        Assert.Equal("SatsaviCommand has no Connection.", missing.Message);

        unbound.Dispose();
        Assert.Throws<ObjectDisposedException>(unbound.ExecuteScalar);
        Assert.Throws<ObjectDisposedException>(() => unbound.CommandText = "SELECT 2");

        using var closedConnection = new SatsaviConnection(":memory:");
        using var bound = new SatsaviCommand("SELECT 1", closedConnection);
        var closed = Assert.Throws<InvalidOperationException>(bound.ExecuteScalar);
        Assert.Equal("Connection is not open.", closed.Message);
    }

    [Fact]
    public void Reader_CompletionAndDisposeAreStable()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using var command = connection.CreateCommand("SELECT 7 AS value");
        var reader = command.ExecuteReader();

        Assert.True(reader.HasRows);
        Assert.True(reader.Read());
        Assert.Equal(7, reader.GetInt32(0));
        Assert.False(reader.Read());
        Assert.False(reader.Read());

        reader.Dispose();
        reader.Dispose();
        Assert.True(reader.IsClosed);
    }

    [Fact]
    public void Transaction_DisposeRollsBackAndCommitEndsLifetime()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery("CREATE TABLE lifecycle_rows(id INTEGER PRIMARY KEY)");

        using (var transaction = connection.BeginTransaction())
        {
            connection.ExecuteNonQuery("INSERT INTO lifecycle_rows VALUES (1)");
            Assert.True(transaction.IsActive);
        }
        Assert.Equal(0L, connection.ExecuteScalar("SELECT COUNT(*) FROM lifecycle_rows"));

        using var committed = connection.BeginTransaction();
        connection.ExecuteNonQuery("INSERT INTO lifecycle_rows VALUES (2)");
        committed.Commit();

        Assert.False(committed.IsActive);
        Assert.Throws<InvalidOperationException>(committed.Commit);
        committed.Rollback();
        Assert.Equal(1L, connection.ExecuteScalar("SELECT COUNT(*) FROM lifecycle_rows"));
    }

    [Fact]
    public void Transaction_RejectsNestedAndCompletedOperationsConsistently()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using var transaction = connection.BeginTransaction();

        var nested = Assert.Throws<InvalidOperationException>(
            () => connection.BeginTransaction());
        Assert.Equal("A transaction is already active.", nested.Message);

        transaction.Rollback();
        var completed = Assert.Throws<InvalidOperationException>(transaction.Commit);
        Assert.Equal("Transaction is no longer active.", completed.Message);
        completed = Assert.Throws<InvalidOperationException>(() => transaction.Save("after_end"));
        Assert.Equal("Transaction is no longer active.", completed.Message);
    }

    [Fact]
    public void ParameterCollection_PreservesTypedBindingAndLookupContract()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using var command = connection.CreateCommand(
            "SELECT ?1, ?2, ?3, ?4, ?5");
        SatsaviParameter integer = command.Parameters.AddWithValue("?1", null);
        SatsaviParameter real = command.Parameters.AddWithValue("?2", null);
        SatsaviParameter text = command.Parameters.AddWithValue("?3", null);
        SatsaviParameter blob = command.Parameters.AddWithValue("?4", null);
        SatsaviParameter nullValue = command.Parameters.AddWithValue("?5", 1);
        integer.SetInt64(42);
        real.SetDouble(2.5);
        text.SetText("typed");
        blob.SetBlob([1, 2, 3]);
        nullValue.SetNull();

        Assert.Same(integer, command.Parameters["?1"]);
        Assert.True(command.Parameters.Contains("?3"));
        Assert.Equal(5, command.Parameters.Count);

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(42, reader.GetInt64(0));
        Assert.Equal(2.5, reader.GetDouble(1));
        Assert.Equal("typed", reader.GetString(2));
        Assert.Equal([1, 2, 3], reader.GetBlob(3));
        Assert.True(reader.IsDBNull(4));
    }
}
