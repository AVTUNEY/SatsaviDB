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
}
