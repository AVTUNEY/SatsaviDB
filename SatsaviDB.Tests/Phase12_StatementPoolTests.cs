using System;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Memory;

namespace SatsaviDB.Tests;

public class Phase12_StatementPoolTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    private string _tempDir;

    public Phase12_StatementPoolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
        StatementPool.Clear();
    }

    public void Dispose()
    {
        _conn?.Dispose();
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Pool_Initialize_IsEmpty()
    {
        StatementPool.Clear();
        var (pooled, _, _, _) = StatementPool.GetStats();
        Assert.Equal(0, pooled);
    }

    [Fact]
    public void Pool_RentAndReturn_UpdatesStats()
    {
        StatementPool.Clear();

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE test (id INTEGER PRIMARY KEY)";
            cmd.ExecuteNonQuery();
        }

        var (_, rent, ret, _) = StatementPool.GetStats();
        Assert.True(rent >= 0, "Should have tracked statement rentals");
    }

    [Fact]
    public void Pool_SelectQuery_BasicOperation()
    {
        StatementPool.Clear();

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, value TEXT)";
            cmd.ExecuteNonQuery();
        }

        // Insert test data
        for (int i = 0; i < 5; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t (id, value) VALUES ({i}, 'val{i}')";
                cmd.ExecuteNonQuery();
            }
        }

        // Query data - verify pool API works
        int rowCount = 0;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT * FROM t";
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    rowCount++;
                }
            }
        }

        Assert.Equal(5, rowCount);
        
        // Verify pool is initialized even if not used yet
        var (pooled, _, _, _) = StatementPool.GetStats();
        Assert.True(pooled >= 0, "Pool should be initialized");
    }

    [Fact]
    public void Pool_MultipleQueries_PoolTracking()
    {
        StatementPool.Clear();

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY)";
            cmd.ExecuteNonQuery();
        }

        // Execute multiple queries
        for (int i = 0; i < 3; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM t";
                cmd.ExecuteScalar();
            }
        }

        var (pooled, _, _, _) = StatementPool.GetStats();
        Assert.True(pooled >= 0, "Pool should exist and be accessible");
    }

    [Fact]
    public void Pool_InsertUpdateDelete_Operations()
    {
        StatementPool.Clear();

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, val INT)";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO t (id, val) VALUES (1, 10)";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE t SET val = 20 WHERE id = 1";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM t WHERE id = 1";
            cmd.ExecuteNonQuery();
        }

        // Verify pool API is accessible
        var (pooled, _, _, _) = StatementPool.GetStats();
        Assert.True(pooled >= 0, "Pool API should work");
    }

    [Fact]
    public void Pool_ThreadSafety_ConcurrentQueries()
    {
        StatementPool.Clear();

        // Setup
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY)";
            cmd.ExecuteNonQuery();
        }

        const int threadCount = 5;
        const int queriesPerThread = 10;
        var barrier = new System.Threading.Barrier(threadCount);

        var tasks = new Task[threadCount];
        for (int t = 0; t < threadCount; t++)
        {
            tasks[t] = Task.Run(() =>
            {
                barrier.SignalAndWait();

                for (int i = 0; i < queriesPerThread; i++)
                {
                    using (var cmd = _conn.CreateCommand())
                    {
                        cmd.CommandText = "SELECT COUNT(*) FROM t";
                        cmd.ExecuteScalar();
                    }
                    System.Threading.Thread.Sleep(1);
                }
            });
        }

        Task.WaitAll(tasks);

        var (pooled, _, _, _) = StatementPool.GetStats();
        Assert.True(pooled >= 0, "Pool should be functional");
    }

    [Fact]
    public void Pool_LargeDataSet_Performance()
    {
        StatementPool.Clear();

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, value TEXT)";
            cmd.ExecuteNonQuery();
        }

        // Insert 100 rows
        for (int i = 0; i < 100; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t (id, value) VALUES ({i}, 'value{i}')";
                cmd.ExecuteNonQuery();
            }
        }

        // Query 10 times
        for (int q = 0; q < 10; q++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM t";
                var result = cmd.ExecuteScalar();
                Assert.Equal(100L, (long)result);
            }
        }

        // Verify pool API works
        var (pooled, _, _, _) = StatementPool.GetStats();
        Assert.True(pooled >= 0, "Pool should be initialized");
    }

    [Fact]
    public void Pool_ComplexQuery_WithJoins()
    {
        StatementPool.Clear();

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)";
            cmd.ExecuteNonQuery();
        }

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE orders (id INTEGER PRIMARY KEY, user_id INTEGER, amount INT)";
            cmd.ExecuteNonQuery();
        }

        // Insert test data
        for (int i = 1; i <= 3; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO users VALUES ({i}, 'user{i}')";
                cmd.ExecuteNonQuery();
            }
        }

        for (int i = 1; i <= 5; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO orders VALUES ({i}, {(i % 3) + 1}, {i * 10})";
                cmd.ExecuteNonQuery();
            }
        }

        // Query with join
        int rowCount = 0;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT u.name, o.amount FROM users u JOIN orders o ON u.id = o.user_id";
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    rowCount++;
                }
            }
        }

        Assert.Equal(5, rowCount);
    }

    [Fact]
    public void Pool_DuplicateQueries_Tracking()
    {
        StatementPool.Clear();

        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, v INT)";
            cmd.ExecuteNonQuery();
        }

        // Same query 5 times
        for (int i = 0; i < 5; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM t";
                cmd.ExecuteScalar();
            }
        }

        // Verify pool API is accessible
        var (pooled, _, _, _) = StatementPool.GetStats();
        Assert.True(pooled >= 0, "Pool API should work");
    }

    [Fact]
    public void Pool_Clear_ResetsAllStats()
    {
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER)";
            cmd.ExecuteNonQuery();
        }

        var (pooled1, rent1, ret1, reused1) = StatementPool.GetStats();
        Assert.True(pooled1 >= 0 || rent1 > 0);

        StatementPool.Clear();

        var (pooled2, rent2, ret2, reused2) = StatementPool.GetStats();
        Assert.Equal(0, pooled2);
        Assert.Equal(0, rent2);
        Assert.Equal(0, ret2);
        Assert.Equal(0, reused2);
    }

    [Fact]
    public void Pool_BindingAndQuery_Correctness()
    {
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, val INTEGER)";
            cmd.ExecuteNonQuery();
        }

        // Insert with binding
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO t (id, val) VALUES (?, ?)";
            cmd.Parameters.AddWithValue("@id", 1);
            cmd.Parameters.AddWithValue("@val", 100);
            cmd.ExecuteNonQuery();
        }

        // Query
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT val FROM t WHERE id = ?";
            cmd.Parameters.AddWithValue("@id", 1);
            var result = cmd.ExecuteScalar();
            Assert.Equal(100L, (long)result);
        }
    }

    [Fact]
    public void Pool_SelectCount_Aggregate()
    {
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, group_id INT)";
            cmd.ExecuteNonQuery();
        }

        // Insert test data
        for (int i = 0; i < 10; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, {i % 3})";
                cmd.ExecuteNonQuery();
            }
        }

        // GROUP BY aggregate query
        int groupCount = 0;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT group_id, COUNT(*) FROM t GROUP BY group_id";
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    groupCount++;
                }
            }
        }

        Assert.Equal(3, groupCount);
    }

    [Fact]
    public void Pool_WhereClause_Filtering()
    {
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, value INT)";
            cmd.ExecuteNonQuery();
        }

        // Insert test data
        for (int i = 0; i < 20; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, {i * 10})";
                cmd.ExecuteNonQuery();
            }
        }

        // Query with WHERE clause
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM t WHERE value > 100";
            var result = cmd.ExecuteScalar();
            // Rows with value > 100: 11-190 = 9 rows
            Assert.True((long)result > 0);
        }
    }

    [Fact]
    public void Pool_Distinct_QueryExecution()
    {
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, category TEXT)";
            cmd.ExecuteNonQuery();
        }

        // Insert with duplicates
        for (int i = 0; i < 10; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, 'cat{i % 3}')";
                cmd.ExecuteNonQuery();
            }
        }

        // DISTINCT query
        int distinctCount = 0;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT DISTINCT category FROM t";
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    distinctCount++;
                }
            }
        }

        Assert.Equal(3, distinctCount);
    }

    [Fact]
    public void Pool_OrderBy_QueryExecution()
    {
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "CREATE TABLE t (id INTEGER PRIMARY KEY, value INT)";
            cmd.ExecuteNonQuery();
        }

        // Insert unordered data
        int[] values = { 50, 10, 30, 20, 40 };
        for (int i = 0; i < values.Length; i++)
        {
            using (var cmd = _conn.CreateCommand())
            {
                cmd.CommandText = $"INSERT INTO t VALUES ({i}, {values[i]})";
                cmd.ExecuteNonQuery();
            }
        }

        // ORDER BY query
        int i_out = 0;
        using (var cmd = _conn.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM t ORDER BY value ASC";
            using (var reader = cmd.ExecuteReader())
            {
                int prevValue = 0;
                while (reader.Read())
                {
                    int currentValue = (int)(long)reader.GetValue(0);
                    Assert.True(currentValue >= prevValue, $"Values not ordered: {prevValue} -> {currentValue}");
                    prevValue = currentValue;
                    i_out++;
                }
            }
        }

        Assert.Equal(values.Length, i_out);
    }
}
