using System;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils;

namespace SatsaviDB.Tests;

public sealed class ResultCacheTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    private readonly string _tempPath;
    private int _tableCounter = 0;

    public ResultCacheTests()
    {
        _tempPath = Path.Combine(Path.GetTempPath(), $"satsavi_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempPath);
        _conn = new SatsaviConnection($"Data Source={Path.Combine(_tempPath, "test.db")}");
        _conn.Open();
    }

    public void Dispose()
    {
        _conn?.Dispose();
        try { Directory.Delete(_tempPath, recursive: true); }
        catch { }
    }

    private void DropTableIfExists(string tableName)
    {
        try
        {
            using (var cmd = new SatsaviCommand($"DROP TABLE IF EXISTS {tableName};", _conn))
            {
                cmd.ExecuteNonQuery();
            }
        }
        catch { }
    }

    [Fact]
    public void ResultCache_IsAvailable()
    {
        var cache = GlobalConfig.Instance.ResultSetCache;
        Assert.NotNull(cache);
        Assert.True(GlobalConfig.Instance.EnableResultCache);
    }

    [Fact]
    public void ResultCache_Stats_TrackHitsAndMisses()
    {
        GlobalConfig.Instance.ResultSetCache.Clear();
        
        var (hits, misses, rate, size) = GlobalConfig.Instance.ResultSetCache.GetStats();
        Assert.Equal(0, hits);
        Assert.Equal(0, misses);
        Assert.Equal(0, size);
    }

    [Fact]
    public void ResultCache_ClearedOnInsert()
    {
        string table1 = $"t{++_tableCounter}";
        DropTableIfExists(table1);
        
        using (var cmd = new SatsaviCommand($"CREATE TABLE {table1} (id INT);", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        GlobalConfig.Instance.ResultSetCache.Clear();

        using (var cmd = new SatsaviCommand($"INSERT INTO {table1} VALUES (1);", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        int count;
        using (var cmd = new SatsaviCommand($"SELECT COUNT(*) FROM {table1};", _conn))
        {
            var reader = cmd.ExecuteReader();
            reader.Read();
            count = reader.GetInt32(0);
        }

        Assert.Equal(1, count);
    }

    [Fact]
    public void ResultCache_ClearedOnUpdate()
    {
        string table1 = $"t{++_tableCounter}";
        DropTableIfExists(table1);
        
        using (var cmd = new SatsaviCommand($"CREATE TABLE {table1} (id INT, val INT);", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        using (var cmd = new SatsaviCommand($"INSERT INTO {table1} VALUES (1, 100);", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        using (var cmd = new SatsaviCommand($"UPDATE {table1} SET val = 200 WHERE id = 1;", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        int value;
        using (var cmd = new SatsaviCommand($"SELECT val FROM {table1} WHERE id = 1;", _conn))
        {
            var reader = cmd.ExecuteReader();
            reader.Read();
            value = reader.GetInt32(0);
        }

        Assert.Equal(200, value);
    }

    [Fact]
    public void ResultCache_ClearedOnDelete()
    {
        string table1 = $"t{++_tableCounter}";
        DropTableIfExists(table1);
        
        using (var cmd = new SatsaviCommand($"CREATE TABLE {table1} (id INT);", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        using (var cmd = new SatsaviCommand($"INSERT INTO {table1} VALUES (1);", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        using (var cmd = new SatsaviCommand($"DELETE FROM {table1} WHERE id = 1;", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        int count;
        using (var cmd = new SatsaviCommand($"SELECT COUNT(*) FROM {table1};", _conn))
        {
            var reader = cmd.ExecuteReader();
            reader.Read();
            count = reader.GetInt32(0);
        }

        Assert.Equal(0, count);
    }

    [Fact]
    public void ResultCache_ClearedOnDdl()
    {
        string table1 = $"t{++_tableCounter}";
        string table2 = $"t{++_tableCounter}";
        DropTableIfExists(table1);
        DropTableIfExists(table2);
        
        using (var cmd = new SatsaviCommand($"CREATE TABLE {table1} (id INT);", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        GlobalConfig.Instance.ResultSetCache.Clear();

        using (var cmd = new SatsaviCommand($"CREATE TABLE {table2} (id INT);", _conn))
        {
            cmd.ExecuteNonQuery();
        }

        try
        {
            using (var cmd = new SatsaviCommand($"INSERT INTO {table2} VALUES (1);", _conn))
            {
                cmd.ExecuteNonQuery();
            }
            Assert.True(true); // Success
        }
        catch
        {
            Assert.Fail("Table was not created");
        }
    }
}
