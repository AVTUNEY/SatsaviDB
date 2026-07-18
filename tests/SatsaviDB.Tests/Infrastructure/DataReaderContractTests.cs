using Xunit;

namespace SatsaviDB.Tests;

public sealed class DataReaderContractTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly SatsaviConnection _connection;

    public DataReaderContractTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_ReaderContract_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDirectory);
        _connection = DbHelper.OpenFile(Path.Combine(_tempDirectory, "test.satsavi"));
    }

    public void Dispose()
    {
        try { _connection.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDirectory); } catch { }
    }

    [Fact]
    public void DisposedReader_RejectsReadAndValueAccess()
    {
        using var command = _connection.CreateCommand("SELECT 42");
        var reader = command.ExecuteReader();

        reader.Dispose();

        Assert.True(reader.IsClosed);
        Assert.Throws<InvalidOperationException>(() => reader.Read());
        Assert.Throws<InvalidOperationException>(() => reader.GetInt32(0));
    }

    [Fact]
    public void ValueAccess_RequiresCurrentRow()
    {
        using var command = _connection.CreateCommand("SELECT 42");
        using var reader = command.ExecuteReader();

        Assert.Throws<InvalidOperationException>(() => reader.GetInt32(0));
        Assert.True(reader.Read());
        Assert.Equal(42, reader.GetInt32(0));
        Assert.False(reader.Read());
        Assert.Throws<InvalidOperationException>(() => reader.GetInt32(0));
    }

    [Fact]
    public void InvalidOrdinals_UseArgumentOutOfRangeException()
    {
        using var command = _connection.CreateCommand("SELECT 42");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal("ordinal", Assert.Throws<ArgumentOutOfRangeException>(() => reader.GetName(-1)).ParamName);
        Assert.Equal("ordinal", Assert.Throws<ArgumentOutOfRangeException>(() => reader.GetName(reader.FieldCount)).ParamName);
        Assert.Equal("ordinal", Assert.Throws<ArgumentOutOfRangeException>(() => reader.GetInt32(-1)).ParamName);
        Assert.Equal("ordinal", Assert.Throws<ArgumentOutOfRangeException>(() => reader.GetInt32(reader.FieldCount)).ParamName);
        Assert.Equal("ordinal", Assert.Throws<ArgumentOutOfRangeException>(() => reader.GetBytes(reader.FieldCount, Span<byte>.Empty)).ParamName);
    }

    [Fact]
    public void NullLookupAndDestinationArray_UseArgumentNullException()
    {
        using var command = _connection.CreateCommand("SELECT 42");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());

        Assert.Equal("name", Assert.Throws<ArgumentNullException>(() => reader.GetOrdinal(null!)).ParamName);
        Assert.Equal("values", Assert.Throws<ArgumentNullException>(() => reader.GetValues(null!)).ParamName);
    }

    [Fact]
    public void Materializers_RespectReaderLifetime()
    {
        using var command = _connection.CreateCommand("SELECT 42 AS answer");
        var reader = command.ExecuteReader();

        using var schema = reader.GetSchemaTable();
        Assert.Equal("answer", schema.Rows[0]["ColumnName"]);

        reader.Dispose();
        Assert.Throws<InvalidOperationException>(() => reader.GetSchemaTable());
        Assert.Throws<InvalidOperationException>(() => reader.Rows().ToList());
    }
}
