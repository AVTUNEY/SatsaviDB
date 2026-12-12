using Xunit;

namespace SatsaviDB.Tests;

public sealed class JsonStreamingCursorTests
{
    [Fact]
    public void PreparedStatement_RebindsDocumentWithoutRetainingPriorRows()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM json_each(?1)";
        var parameter = command.Parameters.AddWithValue("?1", "[1,2,3]");
        command.Prepare();

        Assert.Equal(new[] { 1L, 2L, 3L }, ReadInt64(command));

        parameter.Value = "[10,20]";
        Assert.Equal(new[] { 10L, 20L }, ReadInt64(command));
    }

    [Fact]
    public void EarlyReaderDispose_AllowsPreparedStatementReuse()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM json_each(?1)";
        var parameter = command.Parameters.AddWithValue("?1", "[1,2,3,4]");
        command.Prepare();

        using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.Equal(1, reader.GetInt32(0));
        }

        parameter.Value = "[7,8]";
        Assert.Equal(new[] { 7L, 8L }, ReadInt64(command));
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("[1] [2]")]
    public void MalformedInput_FailsWithMalformedJson(string json)
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM json_each(?1)";
        command.Parameters.AddWithValue("?1", json);

        var error = Assert.Throws<SatsaviException>(() =>
        {
            using var reader = command.ExecuteReader();
            reader.Read();
        });
        Assert.Equal("malformed JSON", error.Message);
    }

    [Theory]
    [InlineData("42", "42")]
    [InlineData("null", null)]
    public void ScalarInput_ProducesOneRow(string json, string? expected)
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value, key, fullkey FROM json_each(?1)";
        command.Parameters.AddWithValue("?1", json);

        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(expected, reader.IsDBNull(0) ? null : reader.GetValue(0)?.ToString());
        Assert.True(reader.IsDBNull(1));
        Assert.Equal("$", reader.GetString(2));
        Assert.False(reader.Read());
    }

    [Fact]
    public void Limit_DoesNotChangeSubsequentCursorTraversal()
    {
        using var connection = new SatsaviConnection(":memory:");
        connection.Open();

        Assert.Equal(new[] { 0L }, ReadInt64(connection,
            "SELECT key FROM json_each('[0,1,2,3,4]') LIMIT 1"));
        Assert.Equal(new[] { 0L, 1L, 2L, 3L, 4L }, ReadInt64(connection,
            "SELECT key FROM json_each('[0,1,2,3,4]')"));
    }

    private static long[] ReadInt64(SatsaviCommand command)
    {
        var values = new List<long>();
        using var reader = command.ExecuteReader();
        while (reader.Read()) values.Add(reader.GetInt64(0));
        return values.ToArray();
    }

    private static long[] ReadInt64(SatsaviConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return ReadInt64(command);
    }
}
