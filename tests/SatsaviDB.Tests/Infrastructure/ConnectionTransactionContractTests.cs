using Xunit;

namespace SatsaviDB.Tests;

public sealed class ConnectionTransactionContractTests
{
    [Fact]
    public void Constructor_RejectsNullConnectionString()
    {
        Assert.Equal("connectionString", Assert.Throws<ArgumentNullException>(
            () => new SatsaviConnection(null!)).ParamName);
    }

    [Fact]
    public void UndefinedTransactionAndCheckpointModesAreRejected()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();

        Assert.Equal("level", Assert.Throws<ArgumentOutOfRangeException>(
            () => connection.BeginTransaction((TransactionIsolationLevel)99)).ParamName);
        Assert.Equal("mode", Assert.Throws<ArgumentOutOfRangeException>(
            () => connection.Checkpoint((SatsaviCheckpointMode)99)).ParamName);
    }

    [Fact]
    public void UndefinedDurabilityModeIsRejectedWithoutChangingConfiguration()
    {
        using var connection = new SatsaviConnection(":memory:");

        Assert.Equal("value", Assert.Throws<ArgumentOutOfRangeException>(
            () => connection.DurabilityMode = (SatsaviDurabilityMode)99).ParamName);
        Assert.Equal(SatsaviDurabilityMode.Full, connection.DurabilityMode);
    }

    [Fact]
    public void SavepointNamesValidateAndEscapeQuotedIdentifiers()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery("CREATE TABLE savepoint_contract(id INTEGER PRIMARY KEY)");
        using var transaction = connection.BeginTransaction();

        Assert.Equal("savepoint", Assert.Throws<ArgumentNullException>(
            () => transaction.Save(null!)).ParamName);
        Assert.Equal("savepoint", Assert.Throws<ArgumentException>(
            () => transaction.Save("   ")).ParamName);

        const string savepoint = "quoted \" savepoint";
        transaction.Save(savepoint);
        connection.ExecuteNonQuery("INSERT INTO savepoint_contract VALUES (1)");
        transaction.Rollback(savepoint);
        transaction.Release(savepoint);
        transaction.Commit();

        Assert.Equal(0L, connection.ExecuteScalar(
            "SELECT COUNT(*) FROM savepoint_contract"));
    }
}
