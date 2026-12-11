using Xunit;

namespace SatsaviDB.Tests;

public sealed class CommandParameterContractTests
{
    [Fact]
    public void Clear_DoesNotMutateOrRecycleReturnedParameter()
    {
        var parameters = new SatsaviParameterCollection();
        SatsaviParameter original = parameters.AddWithValue("@value", 42L);

        parameters.Clear();
        SatsaviParameter replacement = parameters.AddWithValue("@other", 7L);

        Assert.NotSame(original, replacement);
        Assert.Equal("@value", original.ParameterName);
        Assert.Equal(42L, original.Value);
        Assert.Equal("@other", replacement.ParameterName);
        Assert.Equal(7L, replacement.Value);
    }

    [Fact]
    public void ConnectionReassignment_UsesTheNewConnectionAfterPreparation()
    {
        using var first = OpenWithValue(1);
        using var second = OpenWithValue(2);
        using var command = first.CreateCommand("SELECT value FROM command_owner");
        command.Prepare();

        Assert.Equal(1L, command.ExecuteScalar());
        command.Connection = second;
        Assert.Equal(2L, command.ExecuteScalar());
    }

    [Fact]
    public void CommandAndParameterNullArgumentsUseStandardExceptions()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();

        Assert.Throws<ArgumentNullException>(() => connection.CreateCommand(null!));
        using var command = connection.CreateCommand();
        Assert.Throws<ArgumentNullException>(() => command.CommandText = null!);

        var parameters = new SatsaviParameterCollection();
        Assert.Throws<ArgumentNullException>(() => parameters.Add(null!));
        Assert.Throws<ArgumentNullException>(() => parameters.AddWithValue(null!, 1));
    }

    [Fact]
    public void ParameterLookup_IsCaseInsensitiveAndPreservesInsertionOrder()
    {
        var parameters = new SatsaviParameterCollection();
        SatsaviParameter first = parameters.AddWithValue("@Value", 1);
        parameters.AddWithValue("@value", 2);

        Assert.Same(first, parameters["@VALUE"]);
        Assert.True(parameters.Contains("@vAlUe"));
        Assert.Equal(2, parameters.Count);
    }

    [Fact]
    public void ValueSetter_PreservesTypedPrimitiveStorage()
    {
        var p = new SatsaviParameter();

        p.Value = 42;
        Assert.True(p.HasTypedValue);
        Assert.Equal(SatsaviParameter.TypeKind.Int64, p.TypedKind);
        Assert.Equal(42L, p.TypedI64);

        p.Value = 3.5;
        Assert.Equal(SatsaviParameter.TypeKind.Double, p.TypedKind);
        Assert.Equal(3.5, p.TypedR8);

        p.Value = "hello";
        Assert.Equal(SatsaviParameter.TypeKind.Text, p.TypedKind);
        Assert.Equal("hello", p.TypedStr);

        p.Value = null;
        Assert.True(p.HasTypedValue);
        Assert.Equal(SatsaviParameter.TypeKind.Null, p.TypedKind);
    }

    private static SatsaviConnection OpenWithValue(long value)
    {
        var connection = new SatsaviConnection(":memory:");
        connection.Open();
        connection.ExecuteNonQuery("CREATE TABLE command_owner(value INTEGER)");
        connection.ExecuteNonQuery($"INSERT INTO command_owner VALUES ({value})");
        return connection;
    }
}
