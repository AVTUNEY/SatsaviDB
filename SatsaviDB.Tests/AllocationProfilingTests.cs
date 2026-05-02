using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;
using static SatsaviDB.Tests.AllocationBench;

namespace SatsaviDB.Tests
{
    [Trait("Category", "AllocationProfiling")]
    public class AllocationProfilingTests : IDisposable
    {
        private readonly SatsaviConnection _conn;
        private AllocationProfiler _profiler;
        private string _tempDir;

        public AllocationProfilingTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
            Directory.CreateDirectory(_tempDir);
            var dbPath = Path.Combine(_tempDir, "test.db");
            _conn = DbHelper.OpenFile(dbPath);
        }

        public void Dispose()
        {
            _conn?.Dispose();
            try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
            catch { }
        }

        private void Profile(Action setup, Action operation, string operationName, int iterations = 100)
        {
            setup();
            GC.Collect(2, GCCollectionMode.Forced);
            GC.WaitForPendingFinalizers();

            for (int i = 0; i < 3; i++)
            {
                try { operation(); } catch { }
            }

            var result = MeasureAllocations(operationName, iterations, _ =>
            {
                try { operation(); }
                catch {  }
            }, verbose: true);

            var recommendation = result.BytesPerOp switch
            {
                < 100 => "✅ Excellent (< 100 B/op)",
                < 500 => "🟢 Good (< 500 B/op)",
                < 1000 => "🟡 Fair (< 1 KB/op)",
                < 5000 => "🟠 Poor (< 5 KB/op)",
                _ => "🔴 Critical (> 5 KB/op)"
            };

            Console.WriteLine($"   {recommendation}\n");
        }

        [Fact]
        public void Profile_Insert_SingleRow()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INTEGER PRIMARY KEY, val TEXT)";
                    cmd.ExecuteNonQuery();
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "INSERT INTO test (id, val) VALUES (@id, @val)";
                    cmd.Parameters.AddWithValue("@id", 1);
                    cmd.Parameters.AddWithValue("@val", "test value");
                    cmd.ExecuteNonQuery();
                },
                operationName: "INSERT (single row)"
            );
        }

        [Fact]
        public void Profile_Insert_Bulk1000()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INTEGER PRIMARY KEY, val TEXT, num INT)";
                    cmd.ExecuteNonQuery();

                    using var txCmd = _conn.CreateCommand();
                    txCmd.CommandText = "BEGIN TRANSACTION";
                    txCmd.ExecuteNonQuery();

                    for (int i = 0; i < 1000; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO test VALUES (@id, @val, @num)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@val", $"val_{i}");
                        insCmd.Parameters.AddWithValue("@num", i * 10);
                        insCmd.ExecuteNonQuery();
                    }

                    var endCmd = _conn.CreateCommand();
                    endCmd.CommandText = "COMMIT";
                    endCmd.ExecuteNonQuery();
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM test";
                    cmd.ExecuteScalar();
                },
                operationName: "SELECT COUNT (post-1000-insert)"
            );
        }

        [Fact]
        public void Profile_Select_FullScan()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INTEGER PRIMARY KEY, val TEXT)";
                    cmd.ExecuteNonQuery();

                    for (int i = 0; i < 100; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO test VALUES (@id, @val)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@val", $"value_{i:D4}");
                        insCmd.ExecuteNonQuery();
                    }
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "SELECT * FROM test";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var id = reader.GetInt64(0);
                        var val = reader.GetString(1);
                    }
                },
                operationName: "SELECT * (full scan 100 rows)"
            );
        }

        [Fact]
        public void Profile_Select_WithIndex()
        {
            Profile(
                setup: () =>
                {
                    try
                    {
                        using var cmd = _conn.CreateCommand();
                        cmd.CommandText = "DROP TABLE IF EXISTS test";
                        cmd.ExecuteNonQuery();
                    }
                    catch { }

                    using var createCmd = _conn.CreateCommand();
                    createCmd.CommandText = "CREATE TABLE test (id INTEGER PRIMARY KEY, val TEXT)";
                    createCmd.ExecuteNonQuery();

                    using var txCmd = _conn.CreateCommand();
                    txCmd.CommandText = "BEGIN TRANSACTION";
                    txCmd.ExecuteNonQuery();

                    for (int i = 0; i < 1000; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO test VALUES (@id, @val)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@val", $"value_{i:D5}");
                        insCmd.ExecuteNonQuery();
                    }

                    using var commitCmd = _conn.CreateCommand();
                    commitCmd.CommandText = "COMMIT";
                    commitCmd.ExecuteNonQuery();

                    using var idxCmd = _conn.CreateCommand();
                    idxCmd.CommandText = "CREATE INDEX idx_val ON test(val)";
                    idxCmd.ExecuteNonQuery();
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "SELECT * FROM test WHERE val = @val";
                    cmd.Parameters.AddWithValue("@val", "value_00500");
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var id = reader.GetInt64(0);
                    }
                },
                operationName: "SELECT with indexed lookup"
            );
        }

        [Fact]
        public void Profile_Join_TwoTables()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = @"
                        DROP TABLE IF EXISTS t1;
                        DROP TABLE IF EXISTS t2;
                        CREATE TABLE t1 (id INTEGER PRIMARY KEY, val TEXT);
                        CREATE TABLE t2 (id INTEGER PRIMARY KEY, t1_id INTEGER, data TEXT);
                    ";
                    cmd.ExecuteNonQuery();

                    for (int i = 0; i < 100; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO t1 VALUES (@id, @val)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@val", $"t1_{i}");
                        insCmd.ExecuteNonQuery();
                    }

                    for (int i = 0; i < 500; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO t2 VALUES (@id, @t1_id, @data)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@t1_id", i % 100);
                        insCmd.Parameters.AddWithValue("@data", $"t2_{i}");
                        insCmd.ExecuteNonQuery();
                    }
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT t1.id, t1.val, t2.data
                        FROM t1
                        JOIN t2 ON t1.id = t2.t1_id
                    ";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var id = reader.GetInt64(0);
                        var val = reader.GetString(1);
                        var data = reader.GetString(2);
                    }
                },
                operationName: "JOIN 100 × 500 (500 result rows)"
            );
        }

        [Fact]
        public void Profile_GroupBy_Aggregation()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (category TEXT, amount INTEGER)";
                    cmd.ExecuteNonQuery();

                    for (int i = 0; i < 500; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO test VALUES (@cat, @amt)";
                        insCmd.Parameters.AddWithValue("@cat", $"cat_{i % 20}");
                        insCmd.Parameters.AddWithValue("@amt", i * 100);
                        insCmd.ExecuteNonQuery();
                    }
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT category, COUNT(*), SUM(amount), AVG(amount)
                        FROM test
                        GROUP BY category
                    ";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var cat = reader.GetString(0);
                        var cnt = reader.GetInt64(1);
                        var sum = reader.GetInt64(2);
                        var avg = reader.GetDouble(3);
                    }
                },
                operationName: "GROUP BY (500 rows → 20 groups)"
            );
        }

        [Fact]
        public void Profile_StringFunctions()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (val TEXT)";
                    cmd.ExecuteNonQuery();

                    for (int i = 0; i < 200; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO test VALUES (@val)";
                        insCmd.Parameters.AddWithValue("@val", $"test_value_number_{i:D6}");
                        insCmd.ExecuteNonQuery();
                    }
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT
                            UPPER(val),
                            LOWER(val),
                            LENGTH(val),
                            SUBSTR(val, 1, 5),
                            val || '_suffix'
                        FROM test
                    ";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        for (int i = 0; i < 5; i++)
                        {
                            if (i < 3)
                                reader.GetString(i);
                            else if (i == 3)
                                reader.GetInt64(i);
                            else
                                reader.GetString(i);
                        }
                    }
                },
                operationName: "String functions (5 per row × 200 rows)"
            );
        }

        [Fact]
        public void Profile_Update_Bulk()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INTEGER PRIMARY KEY, val TEXT, num INT)";
                    cmd.ExecuteNonQuery();

                    for (int i = 0; i < 500; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO test VALUES (@id, @val, @num)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@val", $"initial_{i}");
                        insCmd.Parameters.AddWithValue("@num", i);
                        insCmd.ExecuteNonQuery();
                    }
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "UPDATE test SET num = num + 1 WHERE num < 250";
                    cmd.ExecuteNonQuery();
                },
                operationName: "UPDATE (250 of 500 rows)"
            );
        }

        [Fact]
        public void Profile_Subquery_Nested()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = @"
                        DROP TABLE IF EXISTS orders;
                        DROP TABLE IF EXISTS customers;
                        CREATE TABLE customers (id INTEGER PRIMARY KEY, name TEXT);
                        CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER, amount REAL);
                    ";
                    cmd.ExecuteNonQuery();

                    for (int i = 0; i < 100; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO customers VALUES (@id, @name)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@name", $"Customer_{i}");
                        insCmd.ExecuteNonQuery();
                    }

                    for (int i = 0; i < 500; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO orders VALUES (@id, @cust_id, @amt)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@cust_id", i % 100);
                        insCmd.Parameters.AddWithValue("@amt", (i % 20 + 1) * 10.5);
                        insCmd.ExecuteNonQuery();
                    }
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT c.name, o.amount
                        FROM customers c
                        WHERE EXISTS (
                            SELECT 1 FROM orders o
                            WHERE o.customer_id = c.id AND o.amount > 100
                        )
                    ";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var name = reader.GetString(0);
                        var amount = reader.GetDouble(1);
                    }
                },
                operationName: "Correlated subquery (EXISTS)"
            );
        }

        [Fact]
        public void Profile_OrderBy_Limit()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INTEGER PRIMARY KEY, score INTEGER, name TEXT)";
                    cmd.ExecuteNonQuery();

                    for (int i = 0; i < 1000; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO test VALUES (@id, @score, @name)";
                        insCmd.Parameters.AddWithValue("@id", i);
                        insCmd.Parameters.AddWithValue("@score", (i * 7) % 100);
                        insCmd.Parameters.AddWithValue("@name", $"Item_{i:D5}");
                        insCmd.ExecuteNonQuery();
                    }
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "SELECT * FROM test ORDER BY score DESC LIMIT 10";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        var id = reader.GetInt64(0);
                        var score = reader.GetInt64(1);
                        var name = reader.GetString(2);
                    }
                },
                operationName: "ORDER BY + LIMIT (1000 rows → 10)"
            );
        }

        [Fact]
        public void Profile_Transaction_Overhead()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INTEGER PRIMARY KEY, val INT)";
                    cmd.ExecuteNonQuery();
                },
                operation: () =>
                {
                    using var txCmd = _conn.CreateCommand();
                    txCmd.CommandText = "BEGIN";
                    txCmd.ExecuteNonQuery();

                    using var insCmd = _conn.CreateCommand();
                    insCmd.CommandText = "INSERT INTO test VALUES (@id, @val)";
                    insCmd.Parameters.AddWithValue("@id", 1);
                    insCmd.Parameters.AddWithValue("@val", 100);
                    insCmd.ExecuteNonQuery();

                    using var commitCmd = _conn.CreateCommand();
                    commitCmd.CommandText = "COMMIT";
                    commitCmd.ExecuteNonQuery();
                },
                operationName: "BEGIN + INSERT + COMMIT"
            );
        }

        [Fact]
        public void Profile_DistinctAggregation()
        {
            Profile(
                setup: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (category TEXT, value INT)";
                    cmd.ExecuteNonQuery();

                    for (int i = 0; i < 1000; i++)
                    {
                        using var insCmd = _conn.CreateCommand();
                        insCmd.CommandText = "INSERT INTO test VALUES (@cat, @val)";
                        insCmd.Parameters.AddWithValue("@cat", $"cat_{i % 50}");
                        insCmd.Parameters.AddWithValue("@val", i);
                        insCmd.ExecuteNonQuery();
                    }
                },
                operation: () =>
                {
                    using var cmd = _conn.CreateCommand();
                    cmd.CommandText = @"
                        SELECT COUNT(DISTINCT category) FROM test
                    ";
                    var result = cmd.ExecuteScalar();
                },
                operationName: "COUNT(DISTINCT) (1000 rows, 50 distinct)"
            );
        }
    }
}

