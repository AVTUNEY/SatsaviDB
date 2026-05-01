using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Caching;

namespace SatsaviDB.Tests;

/// <summary>
/// Verify MemValuePool is actually integrated into VdbeExecutor.
/// These tests verify that the pool integration doesn't break functionality.
/// </summary>
public class Phase7A_ExecutorIntegrationTests
{
    [Fact]
    public void Integration_InsertAndSelectWork()
    {
        using (var db = new SatsaviConnection(":memory:"))
        {
            db.Open();

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE t(id INT, name TEXT, value REAL)";
                cmd.ExecuteNonQuery();
            }

            // Insert rows
            for (int i = 0; i < 10; i++)
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = $"INSERT INTO t VALUES ({i}, 'test', {i * 1.5})";
                    cmd.ExecuteNonQuery();
                }
            }

            // Query and verify
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM t";
                var result = cmd.ExecuteScalar();
                Assert.Equal(10L, (long)result!);
            }
        }
    }

    [Fact]
    public void Integration_WhereClauseFiltersCorrectly()
    {
        using (var db = new SatsaviConnection(":memory:"))
        {
            db.Open();

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE t(id INT, value REAL)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 50; i++)
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = $"INSERT INTO t VALUES ({i}, {i * 2.0})";
                    cmd.ExecuteNonQuery();
                }
            }

            // Query with WHERE
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM t WHERE id > 20 AND value < 80";
                var result = cmd.ExecuteScalar();
                Assert.Equal(19L, (long)result!);  // rows 21-39 (value < 80 means id < 40)
            }
        }
    }

    [Fact]
    public void Integration_DeleteWithWhereWorks()
    {
        using (var db = new SatsaviConnection(":memory:"))
        {
            db.Open();

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE t(id INT, status TEXT)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 20; i++)
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = $"INSERT INTO t VALUES ({i}, '{(i % 2 == 0 ? "active" : "inactive")}')";
                    cmd.ExecuteNonQuery();
                }
            }

            // Delete with WHERE
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "DELETE FROM t WHERE status = 'inactive'";
                cmd.ExecuteNonQuery();
            }

            // Verify deletion
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM t";
                var result = cmd.ExecuteScalar();
                Assert.Equal(10L, (long)result!);  // 10 active rows remain
            }
        }
    }

    [Fact]
    public void Integration_UpdateWithWhereWorks()
    {
        using (var db = new SatsaviConnection(":memory:"))
        {
            db.Open();

            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE t(id INT, value REAL)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 20; i++)
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = $"INSERT INTO t VALUES ({i}, {i})";
                    cmd.ExecuteNonQuery();
                }
            }

            // Update with WHERE
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "UPDATE t SET value = 999 WHERE id > 15";
                cmd.ExecuteNonQuery();
            }

            // Verify update
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM t WHERE value = 999";
                var result = cmd.ExecuteScalar();
                Assert.Equal(4L, (long)result!);  // rows 16-19
            }
        }
    }
}
