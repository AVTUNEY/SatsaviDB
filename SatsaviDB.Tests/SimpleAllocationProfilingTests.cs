using System;
using System.Diagnostics;
using Xunit;
using static SatsaviDB.Tests.AllocationBench;

namespace SatsaviDB.Tests
{
    [Trait("Category", "AllocationProfiling")]
    public class SimpleAllocationProfilingTests
    {
        private string FormatBytes(long bytes)
        {
            if (bytes > 1_000_000) return $"{bytes / 1_000_000.0:F2} MB";
            if (bytes > 1_000) return $"{bytes / 1_000.0:F2} KB";
            return $"{bytes} B";
        }

        [Fact]
        public void Profile_Parameter_Binding()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (id INTEGER PRIMARY KEY, val TEXT, num INT)";
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 Parameter Binding (100 iterations)");
            var result = MeasureAllocations("AddWithValue", 100, _ =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test (id, val, num) VALUES (@id, @val, @num)";
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@id", _);
                cmd.Parameters.AddWithValue("@val", $"value_{_}");
                cmd.Parameters.AddWithValue("@num", _ * 100);
                cmd.ExecuteNonQuery();
            }, verbose: true);

            var perOp = result.AllocatedBytes > 0 ? result.AllocatedBytes / 100.0 : 0;
            Console.WriteLine($"   Average: {perOp:F0} B/operation\n");
        }

        [Fact]
        public void Profile_Command_Creation()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (id INTEGER PRIMARY KEY)";
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 Command Creation (100 iterations)");
            var result = MeasureAllocations("CreateCommand", 100, _ =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM test";
                cmd.ExecuteScalar();
            }, verbose: true);

            var perOp = result.AllocatedBytes > 0 ? result.AllocatedBytes / 100.0 : 0;
            Console.WriteLine($"   Average: {perOp:F0} B/operation\n");
        }

        [Fact]
        public void Profile_SimpleSelect()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (id INTEGER PRIMARY KEY, val TEXT)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 100; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test VALUES (@id, @val)";
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@val", $"value_{i}");
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 SELECT * (100 iterations on 100 rows)");
            var result = MeasureAllocations("SELECT *", 100, _ =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM test WHERE id < 50";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetInt64(0);
                    var val = reader.GetString(1);
                }
            }, verbose: true);

            var perRow = result.AllocatedBytes > 0 ? result.AllocatedBytes / (100.0 * 50) : 0;
            Console.WriteLine($"   Per-row average: {perRow:F0} B/row\n");
        }

        [Fact]
        public void Profile_IndexLookup()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (id INTEGER PRIMARY KEY, val TEXT)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 1000; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test VALUES (@id, @val)";
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@val", $"value_{i:D5}");
                cmd.ExecuteNonQuery();
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE INDEX idx_val ON test(val)";
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 Index Lookup (100 iterations)");
            var result = MeasureAllocations("Index lookup", 100, i =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM test WHERE val = @val";
                cmd.Parameters.AddWithValue("@val", $"value_{i % 1000:D5}");
                using var reader = cmd.ExecuteReader();
                reader.Read();
            }, verbose: true);

            var perOp = result.AllocatedBytes > 0 ? result.AllocatedBytes / 100.0 : 0;
            Console.WriteLine($"   Average: {perOp:F0} B/lookup\n");
        }

        [Fact]
        public void Profile_Reader_Iteration()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (id INT, a TEXT, b TEXT, c TEXT, d TEXT)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 50; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test VALUES (@id, @a, @b, @c, @d)";
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@a", $"a_{i}");
                cmd.Parameters.AddWithValue("@b", $"b_{i}");
                cmd.Parameters.AddWithValue("@c", $"c_{i}");
                cmd.Parameters.AddWithValue("@d", $"d_{i}");
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 DataReader Column Access (100 iterations × 50 rows)");
            var result = MeasureAllocations("Reader column access", 100, _ =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM test";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetInt64(0);
                    var a = reader.GetString(1);
                    var b = reader.GetString(2);
                    var c = reader.GetString(3);
                    var d = reader.GetString(4);
                }
            }, verbose: true);

            var totalRows = 100.0 * 50;
            var perRow = result.AllocatedBytes > 0 ? result.AllocatedBytes / totalRows : 0;
            Console.WriteLine($"   Per-row average: {perRow:F0} B/row\n");
        }

        [Fact]
        public void Profile_Aggregation()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (category TEXT, amount INT)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 500; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test VALUES (@cat, @amt)";
                cmd.Parameters.AddWithValue("@cat", $"cat_{i % 20}");
                cmd.Parameters.AddWithValue("@amt", i * 100);
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 GROUP BY with Aggregates (100 iterations, 500 rows → 20 groups)");
            var result = MeasureAllocations("GROUP BY", 100, _ =>
            {
                using var cmd = conn.CreateCommand();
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
            }, verbose: true);

            var perGroup = result.AllocatedBytes > 0 ? result.AllocatedBytes / (100.0 * 20) : 0;
            Console.WriteLine($"   Per-group average: {perGroup:F0} B/group\n");
        }

        [Fact]
        public void Profile_StringOperations()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (id INT, val TEXT)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 100; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test VALUES (@id, @val)";
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@val", $"test_value_number_{i:D6}");
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 String Functions (100 iterations × 100 rows)");
            var result = MeasureAllocations("String functions", 100, _ =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT 
                        UPPER(val), 
                        LOWER(val), 
                        val || '_suffix'
                    FROM test
                ";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var upper = reader.GetString(0);
                    var lower = reader.GetString(1);
                    var concat = reader.GetString(2);
                }
            }, verbose: true);

            var totalRows = 100.0 * 100;
            var perRow = result.AllocatedBytes > 0 ? result.AllocatedBytes / totalRows : 0;
            Console.WriteLine($"   Per-row average: {perRow:F0} B/row\n");
        }

        [Fact]
        public void Profile_Sorting()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (id INT PRIMARY KEY, score INT, name TEXT)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 1000; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test VALUES (@id, @score, @name)";
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@score", (i * 7) % 100);
                cmd.Parameters.AddWithValue("@name", $"Item_{i:D5}");
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 ORDER BY (100 iterations)");
            var result = MeasureAllocations("ORDER BY + LIMIT", 100, _ =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM test ORDER BY score DESC LIMIT 10";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetInt64(0);
                    var score = reader.GetInt64(1);
                    var name = reader.GetString(2);
                }
            }, verbose: true);

            var perOp = result.AllocatedBytes > 0 ? result.AllocatedBytes / 100.0 : 0;
            Console.WriteLine($"   Average: {perOp:F0} B/operation\n");
        }

        [Fact]
        public void Profile_UpdateOperation()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "CREATE TABLE test (id INTEGER PRIMARY KEY, val INT)";
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 500; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test VALUES (@id, @val)";
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@val", i);
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 UPDATE (100 iterations)");
            var result = MeasureAllocations("UPDATE", 100, i =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE test SET val = val + @inc WHERE id < 250";
                cmd.Parameters.AddWithValue("@inc", i);
                cmd.ExecuteNonQuery();
            }, verbose: true);

            var perOp = result.AllocatedBytes > 0 ? result.AllocatedBytes / 100.0 : 0;
            Console.WriteLine($"   Average: {perOp:F0} B/operation\n");
        }

        [Fact]
        public void Profile_Join_Operation()
        {
            using var conn = new SatsaviConnection(":memory:");
            conn.Open();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
                    CREATE TABLE t1 (id INTEGER PRIMARY KEY, val TEXT);
                    CREATE TABLE t2 (id INTEGER PRIMARY KEY, t1_id INTEGER, data TEXT);
                ";
                foreach (var sql in cmd.CommandText.Split(';'))
                    if (!string.IsNullOrWhiteSpace(sql))
                    {
                        using var c = conn.CreateCommand();
                        c.CommandText = sql;
                        c.ExecuteNonQuery();
                    }
            }

            for (int i = 0; i < 100; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO t1 VALUES (@id, @val)";
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@val", $"t1_{i}");
                cmd.ExecuteNonQuery();
            }

            for (int i = 0; i < 500; i++)
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "INSERT INTO t2 VALUES (@id, @t1_id, @data)";
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@t1_id", i % 100);
                cmd.Parameters.AddWithValue("@data", $"t2_{i}");
                cmd.ExecuteNonQuery();
            }

            Console.WriteLine("\n📊 JOIN (100 iterations, 100 × 500 = 500 result rows)");
            var result = MeasureAllocations("JOIN", 100, _ =>
            {
                using var cmd = conn.CreateCommand();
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
            }, verbose: true);

            var totalRows = 100.0 * 500;
            var perRow = result.AllocatedBytes > 0 ? result.AllocatedBytes / totalRows : 0;
            Console.WriteLine($"   Per-row average: {perRow:F0} B/row\n");
        }
    }
}
