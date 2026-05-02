using System;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Caching;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class Phase7A_ExecutorIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase7A_ExecutorIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _db = OpenFile(Path.Combine(_tempDir, "test.db"));
    }

    public void Dispose()
    {
        try { _db?.Dispose(); } catch { }
        try { DeleteDirectoryRecursive(_tempDir); } catch { }
    }
    [Fact]
    public void Integration_InsertAndSelectWork()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t(id INT, name TEXT, value REAL)";
            cmd.ExecuteNonQuery();
        }

        // Insert rows
        for (int i = 0; i < 10; i++)
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, 'test', {i * 1.5})";
                cmd.ExecuteNonQuery();
            }
        }

        // Query and verify
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM t";
            var result = cmd.ExecuteScalar();
            Assert.Equal(10L, (long)result!);
        }
    }

    [Fact]
    public void Integration_WhereClauseFiltersCorrectly()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t(id INT, value REAL)";
            cmd.ExecuteNonQuery();
        }

        for (int i = 0; i < 50; i++)
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, {i * 2.0})";
                cmd.ExecuteNonQuery();
            }
        }

        // Query with WHERE
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM t WHERE id > 20 AND value < 80";
            var result = cmd.ExecuteScalar();
            Assert.Equal(19L, (long)result!);
        }
    }

    [Fact]
    public void Integration_DeleteWithWhereWorks()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t(id INT, status TEXT)";
            cmd.ExecuteNonQuery();
        }

        for (int i = 0; i < 20; i++)
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, '{(i % 2 == 0 ? "active" : "inactive")}')";
                cmd.ExecuteNonQuery();
            }
        }

        // Delete with WHERE
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM t WHERE status = 'inactive'";
            cmd.ExecuteNonQuery();
        }

        // Verify deletion
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM t";
            var result = cmd.ExecuteScalar();
            Assert.Equal(10L, (long)result!);
        }
    }

    [Fact]
    public void Integration_UpdateWithWhereWorks()
    {
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t(id INT, value REAL)";
            cmd.ExecuteNonQuery();
        }

        for (int i = 0; i < 20; i++)
        {
            using (var cmd = _db.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, {i})";
                cmd.ExecuteNonQuery();
            }
        }

        // Update with WHERE
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "UPDATE t SET value = 999 WHERE id > 15";
            cmd.ExecuteNonQuery();
        }

        // Verify update
        using (var cmd = _db.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM t WHERE value = 999";
            var result = cmd.ExecuteScalar();
            Assert.Equal(4L, (long)result!);
        }
    }
}
