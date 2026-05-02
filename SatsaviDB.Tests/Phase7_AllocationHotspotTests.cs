using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Xunit;
using static SatsaviDB.Tests.AllocationBench;

namespace SatsaviDB.Tests;

[Trait("Category", "Phase7Profiling")]
public class Phase7_AllocationHotspotTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    private string _tempDir;

    public Phase7_AllocationHotspotTests()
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

    private void ProfileOperation(Action setup, Action operation, string label, int iterations = 100)
    {
        setup();
        GC.Collect(2, GCCollectionMode.Forced);
        GC.WaitForPendingFinalizers();

        // Warmup
        for (int i = 0; i < 3; i++)
        {
            try { operation(); } catch { }
        }

        var result = MeasureAllocations(label, iterations, _ =>
        {
            try { operation(); }
            catch { }
        }, verbose: true);

        var verdict = result.BytesPerOp switch
        {
            < 100 => "✅ EXCELLENT",
            < 500 => "🟢 GOOD",
            < 1000 => "🟡 FAIR",
            < 5000 => "🟠 POOR",
            _ => "🔴 CRITICAL"
        };

        Console.WriteLine($"   {verdict} - {result.BytesPerOp:F0} B/op (totals: {result.AllocatedBytes / 1024}KB over {iterations} iterations)\n");
    }

    [Fact]
    public void Phase7_Profile_ParameterBinding()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 PROFILING: Parameter Binding Allocations                  ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        ProfileOperation(
            setup: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INT, val TEXT, amt REAL)";
                cmd.ExecuteNonQuery();
            },
            operation: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "INSERT INTO test (id, val, amt) VALUES (@id, @val, @amt)";
                cmd.Parameters.AddWithValue("@id", 42);
                cmd.Parameters.AddWithValue("@val", "parameter_test_value");
                cmd.Parameters.AddWithValue("@amt", 3.14159);
                cmd.ExecuteNonQuery();
            },
            label: "Parameter Binding (3 params/op)",
            iterations: 100
        );
    }

    [Fact]
    public void Phase7_Profile_SelectWithoutIndex()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 PROFILING: SELECT Full Scan (No Index)                    ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        ProfileOperation(
            setup: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INT, name TEXT)";
                cmd.ExecuteNonQuery();

                for (int i = 0; i < 100; i++)
                {
                    using var ins = _conn.CreateCommand();
                    ins.CommandText = "INSERT INTO test VALUES (@id, @name)";
                    ins.Parameters.AddWithValue("@id", i);
                    ins.Parameters.AddWithValue("@name", $"name_{i:D3}");
                    ins.ExecuteNonQuery();
                }
            },
            operation: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM test WHERE id > 50";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var _ = reader[0]; // Consume row
                }
            },
            label: "SELECT Full Scan (100 rows)",
            iterations: 100
        );
    }

    [Fact]
    public void Phase7_Profile_SelectWithIndex()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 PROFILING: SELECT with Index Lookup                      ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        ProfileOperation(
            setup: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INT PRIMARY KEY, name TEXT)";
                cmd.ExecuteNonQuery();

                for (int i = 0; i < 100; i++)
                {
                    using var ins = _conn.CreateCommand();
                    ins.CommandText = "INSERT INTO test VALUES (@id, @name)";
                    ins.Parameters.AddWithValue("@id", i);
                    ins.Parameters.AddWithValue("@name", $"name_{i:D3}");
                    ins.ExecuteNonQuery();
                }
            },
            operation: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM test WHERE id = @id";
                cmd.Parameters.AddWithValue("@id", 50);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var _ = reader[0]; // Consume row
                }
            },
            label: "SELECT by Primary Key (1 result)",
            iterations: 100
        );
    }

    [Fact]
    public void Phase7_Profile_InsertRepeated()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 PROFILING: Repeated INSERT (Transaction)                 ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        ProfileOperation(
            setup: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INT PRIMARY KEY, val TEXT)";
                cmd.ExecuteNonQuery();
            },
            operation: () =>
            {
                using var txCmd = _conn.CreateCommand();
                txCmd.CommandText = "BEGIN TRANSACTION";
                txCmd.ExecuteNonQuery();

                for (int i = 0; i < 10; i++)
                {
                    using var ins = _conn.CreateCommand();
                    ins.CommandText = "INSERT INTO test VALUES (@id, @val)";
                    ins.Parameters.AddWithValue("@id", i);
                    ins.Parameters.AddWithValue("@val", $"value_{i}");
                    ins.ExecuteNonQuery();
                }

                using var commitCmd = _conn.CreateCommand();
                commitCmd.CommandText = "COMMIT";
                commitCmd.ExecuteNonQuery();
            },
            label: "INSERT Bulk (10 rows/transaction)",
            iterations: 10
        );
    }

    [Fact]
    public void Phase7_Profile_UpdateWithWhere()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 PROFILING: UPDATE with WHERE clause                      ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        ProfileOperation(
            setup: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INT PRIMARY KEY, val TEXT)";
                cmd.ExecuteNonQuery();

                for (int i = 0; i < 100; i++)
                {
                    using var ins = _conn.CreateCommand();
                    ins.CommandText = "INSERT INTO test VALUES (@id, @val)";
                    ins.Parameters.AddWithValue("@id", i);
                    ins.Parameters.AddWithValue("@val", $"value_{i}");
                    ins.ExecuteNonQuery();
                }
            },
            operation: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "UPDATE test SET val = @val WHERE id = @id";
                cmd.Parameters.AddWithValue("@val", "updated_value");
                cmd.Parameters.AddWithValue("@id", 50);
                cmd.ExecuteNonQuery();
            },
            label: "UPDATE with WHERE",
            iterations: 50
        );
    }

    [Fact]
    public void Phase7_Profile_DeleteWithWhere()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 PROFILING: DELETE with WHERE clause                      ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        ProfileOperation(
            setup: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DROP TABLE IF EXISTS test; CREATE TABLE test (id INT PRIMARY KEY, val TEXT)";
                cmd.ExecuteNonQuery();
            },
            operation: () =>
            {
                // Re-populate before each delete to keep consistent state
                for (int i = 0; i < 100; i++)
                {
                    using var ins = _conn.CreateCommand();
                    ins.CommandText = "INSERT INTO test VALUES (@id, @val)";
                    ins.Parameters.AddWithValue("@id", i);
                    ins.Parameters.AddWithValue("@val", $"value_{i}");
                    ins.ExecuteNonQuery();
                }

                using var delCmd = _conn.CreateCommand();
                delCmd.CommandText = "DELETE FROM test WHERE id > @threshold";
                delCmd.Parameters.AddWithValue("@threshold", 50);
                delCmd.ExecuteNonQuery();
            },
            label: "DELETE with WHERE (50 rows)",
            iterations: 20
        );
    }

    [Fact]
    public void Phase7_Profile_ComplexQuery()
    {
        Console.WriteLine("\n╔════════════════════════════════════════════════════════════════════╗");
        Console.WriteLine("║ PHASE 7 PROFILING: Complex Query (JOIN + GROUP BY)                ║");
        Console.WriteLine("╚════════════════════════════════════════════════════════════════════╝\n");

        ProfileOperation(
            setup: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = "DROP TABLE IF EXISTS users; DROP TABLE IF EXISTS orders";
                cmd.ExecuteNonQuery();

                using var cmdU = _conn.CreateCommand();
                cmdU.CommandText = "CREATE TABLE users (id INT PRIMARY KEY, name TEXT)";
                cmdU.ExecuteNonQuery();

                using var cmdO = _conn.CreateCommand();
                cmdO.CommandText = "CREATE TABLE orders (id INT PRIMARY KEY, user_id INT, amount REAL)";
                cmdO.ExecuteNonQuery();

                for (int i = 0; i < 50; i++)
                {
                    using var insU = _conn.CreateCommand();
                    insU.CommandText = "INSERT INTO users VALUES (@id, @name)";
                    insU.Parameters.AddWithValue("@id", i);
                    insU.Parameters.AddWithValue("@name", $"user_{i}");
                    insU.ExecuteNonQuery();

                    for (int j = 0; j < 2; j++)
                    {
                        using var insO = _conn.CreateCommand();
                        insO.CommandText = "INSERT INTO orders VALUES (@id, @user_id, @amount)";
                        insO.Parameters.AddWithValue("@id", i * 10 + j);
                        insO.Parameters.AddWithValue("@user_id", i);
                        insO.Parameters.AddWithValue("@amount", (i + j) * 1.5);
                        insO.ExecuteNonQuery();
                    }
                }
            },
            operation: () =>
            {
                using var cmd = _conn.CreateCommand();
                cmd.CommandText = @"
                    SELECT u.id, u.name, COUNT(o.id) as order_count, SUM(o.amount) as total
                    FROM users u
                    LEFT JOIN orders o ON u.id = o.user_id
                    WHERE u.id > @min_id
                    GROUP BY u.id
                    ORDER BY total DESC
                ";
                cmd.Parameters.AddWithValue("@min_id", 25);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var _ = reader[0];
                }
            },
            label: "Complex Query (JOIN + GROUP BY + ORDER BY)",
            iterations: 10
        );
    }
}
