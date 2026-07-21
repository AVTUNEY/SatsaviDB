using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class DataReaderTypeTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public DataReaderTypeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _conn = DbHelper.OpenFile(Path.Combine(_tempDir, "test.satsavi"));
    }

    public void Dispose()
    {
        try { _conn.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); } catch { }
    }

    [Fact]
    public void RealValues_ReportFloatTypeAndMaterializeAsDouble()
    {
        DbHelper.Exec(_conn, "CREATE TABLE real_values(id INTEGER, amount REAL)");
        DbHelper.Exec(_conn, "INSERT INTO real_values VALUES (1, 12.5)");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT amount FROM real_values";
        using var reader = cmd.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Equal(ColumnType.Float, reader.GetColumnType(0));
        Assert.Equal("REAL", reader.GetDataTypeName(0));
        Assert.Equal(12.5, reader.GetDouble(0));
        Assert.IsType<double>(reader.GetValue(0));
    }

    [Fact]
    public void GetValue_ReusesCommonIntegerBoxesAndRepeatedShortText()
    {
        DbHelper.Exec(_conn, "CREATE TABLE repeated_values(id INTEGER PRIMARY KEY, value INTEGER, label TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO repeated_values VALUES (1, 42, 'shared'), (2, 42, 'shared'), (3, 42, 'shared')");

        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT value, label FROM repeated_values ORDER BY id";
        using var reader = cmd.ExecuteReader();

        Assert.True(reader.Read());
        object firstInteger = reader.GetValue(0)!;
        _ = reader.GetValue(1);

        Assert.True(reader.Read());
        object secondInteger = reader.GetValue(0)!;
        object secondText = reader.GetValue(1)!;

        Assert.True(reader.Read());
        object thirdInteger = reader.GetValue(0)!;
        object thirdText = reader.GetValue(1)!;

        Assert.Same(firstInteger, secondInteger);
        Assert.Same(secondInteger, thirdInteger);
        Assert.Same(secondText, thirdText);
    }
}
