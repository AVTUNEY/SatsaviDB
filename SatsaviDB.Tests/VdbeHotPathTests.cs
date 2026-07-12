using System;
using System.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class VdbeHotPathTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public VdbeHotPathTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_VdbeHotPath_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _conn = DbHelper.OpenFile(Path.Combine(_tempDir, "test.satsavi"));
        DbHelper.Exec(_conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, category INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (1, 10, 'one')");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (2, 20, 'two')");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (3, 30, 'three')");
    }

    public void Dispose()
    {
        _conn.Dispose();
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public void ReaderReadWithoutColumnAccess_AdvancesEveryResultRow()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id, category, name FROM items ORDER BY id";
        using var reader = cmd.ExecuteReader();

        var count = 0;
        while (reader.Read())
            count++;

        Assert.Equal(3, count);
        Assert.Equal("60", DbHelper.Scalar(_conn, "SELECT SUM(category) FROM items"));
    }

    [Fact]
    public void ReaderColumnCaches_AreInvalidatedBetweenRows()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id, name FROM items ORDER BY id";
        using var reader = cmd.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Equal(1, reader.GetInt64(0));
        Assert.Equal("one", reader.GetString(1));
        Assert.Equal("one", reader.GetString(1));

        Assert.True(reader.Read());
        Assert.Equal(2, reader.GetInt64(0));
        Assert.Equal("two", reader.GetString(1));
    }
}
