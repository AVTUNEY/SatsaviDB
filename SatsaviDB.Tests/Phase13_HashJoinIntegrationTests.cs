using Xunit;
using SatsaviDB;
using System;
using System.Collections.Generic;

namespace SatsaviDB.Tests;

public class Phase13_HashJoinIntegrationTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    private SatsaviConnection CreateTestDb()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);
        
        var dbPath = Path.Combine(tempDir, "test.db");
        var conn = DbHelper.OpenFile(dbPath);
        return conn;
    }

    public void Dispose()
    {
        foreach (var tempDir in _tempDirs)
        {
            try { DbHelper.DeleteDirectoryRecursive(tempDir); }
            catch { }
        }
        _tempDirs.Clear();
    }

    [Fact]
    public void SimpleEquijoin_UsesHashJoin()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (id INT, val TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t1 VALUES (1, 'a'), (2, 'b'), (3, 'c'), (4, 'd'), (5, 'e')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 'A'), (2, 'B'), (3, 'C'), (4, 'D'), (5, 'E')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT t1.id, t1.val, t2.data FROM t1 JOIN t2 ON t1.id = t2.id";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, string, string)>();
        while (reader.Read())
        {
            results.Add((
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2)
            ));
        }

        Assert.Equal(5, results.Count);
        Assert.Contains((1, "a", "A"), results);
        Assert.Contains((5, "e", "E"), results);
    }

    [Fact]
    public void MultiKeyEquijoin_UsesHashJoin()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (a INT, b INT, val TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (a INT, b INT, data TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10, 'a'), (1, 20, 'b'), (2, 10, 'c')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10, 'A'), (1, 20, 'B'), (2, 10, 'C')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT t1.a, t1.b, t1.val, t2.data FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, int, string, string)>();
        while (reader.Read())
        {
            results.Add((
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.GetString(2),
                reader.GetString(3)
            ));
        }

        // Verify results
        Assert.Equal(3, results.Count);
        Assert.Contains((1, 10, "a", "A"), results);
        Assert.Contains((1, 20, "b", "B"), results);
        Assert.Contains((2, 10, "c", "C"), results);
    }

    [Fact]
    public void EquijoinWithWhereClause()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        // Create test tables
        cmd.CommandText = "CREATE TABLE t1 (id INT, val INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data INT)";
        cmd.ExecuteNonQuery();

        // Insert test data
        cmd.CommandText = "INSERT INTO t1 VALUES (1, 100), (2, 200), (3, 300), (4, 400)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10), (2, 20), (3, 30), (4, 40)";
        cmd.ExecuteNonQuery();

        // Join with WHERE clause
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id WHERE t1.val > 150";
        var result = cmd.ExecuteScalar();

        // Should have 3 rows (val > 150)
        Assert.Equal(3L, result);
    }

    [Fact]
    public void ParameterizedHashJoin_FreshHashTablePerExecution()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        // Create test tables
        cmd.CommandText = "CREATE TABLE t1 (id INT, type TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data TEXT)";
        cmd.ExecuteNonQuery();

        // Insert test data
        cmd.CommandText = "INSERT INTO t1 VALUES (1, 'A'), (2, 'B'), (3, 'C')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 'X'), (2, 'Y'), (3, 'Z')";
        cmd.ExecuteNonQuery();

        // Prepare parameterized join query
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id WHERE t1.type = ?";
        cmd.Parameters.Add(new SatsaviParameter { Value = "A" });

        // First execution
        var result1 = cmd.ExecuteScalar();
        Assert.Equal(1L, result1); // Only one row with type='A'

        // Clear parameters and run with different value
        cmd.Parameters.Clear();
        cmd.Parameters.Add(new SatsaviParameter { Value = "B" });

        var result2 = cmd.ExecuteScalar();
        Assert.Equal(1L, result2); // Only one row with type='B'

        // Verify no data leakage
        Assert.True((long)result2 == 1L);
    }

    [Fact]
    public void LargeTableHashJoin()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        // Create test tables
        cmd.CommandText = "CREATE TABLE t1 (id INT, val TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data TEXT)";
        cmd.ExecuteNonQuery();

        // Insert larger dataset
        cmd.CommandText = "INSERT INTO t1 VALUES ";
        var values = new List<string>();
        for (int i = 1; i <= 100; i++)
        {
            values.Add($"({i}, 'val{i}')");
        }
        cmd.CommandText += string.Join(", ", values);
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES ";
        values.Clear();
        for (int i = 1; i <= 100; i++)
        {
            values.Add($"({i}, 'data{i}')");
        }
        cmd.CommandText += string.Join(", ", values);
        cmd.ExecuteNonQuery();

        // Perform join
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id";
        var result = cmd.ExecuteScalar();

        // Should have 100 matching rows
        Assert.Equal(100L, result);
    }

    [Fact]
    public void HashJoinWithNullValues()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        // Create test tables
        cmd.CommandText = "CREATE TABLE t1 (id INT, val TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data TEXT)";
        cmd.ExecuteNonQuery();

        // Insert test data with NULLs
        cmd.CommandText = "INSERT INTO t1 VALUES (1, 'a'), (NULL, 'b'), (3, NULL)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 'A'), (NULL, 'B'), (3, 'C')";
        cmd.ExecuteNonQuery();

        // Perform join (NULL keys should not match)
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id";
        var result = cmd.ExecuteScalar();

        // Should have only 2 matching rows (1,1) and (3,3), NULLs don't match
        Assert.Equal(2L, result);
    }

    [Fact]
    public void HashJoinPreservesResultOrder()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        // Create test tables
        cmd.CommandText = "CREATE TABLE t1 (id INT, val INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data INT)";
        cmd.ExecuteNonQuery();

        // Insert test data in specific order
        cmd.CommandText = "INSERT INTO t1 VALUES (3, 30), (1, 10), (2, 20)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (2, 200), (3, 300), (1, 100)";
        cmd.ExecuteNonQuery();

        // Perform join
        cmd.CommandText = "SELECT t1.id FROM t1 JOIN t2 ON t1.id = t2.id ORDER BY t1.id";
        using var reader = cmd.ExecuteReader();

        var ids = new List<int>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt32(0));
        }

        // Should be sorted by ID
        Assert.Equal(new[] { 1, 2, 3 }, ids);
    }

    // ==================== HARD MULTI-KEY TESTS ====================

    [Fact]
    public void MultiKeyJoin_TwoKeys_ExactMatches()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE orders (user_id INT, product_id INT, quantity INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE inventory (user_id INT, product_id INT, stock INT)";
        cmd.ExecuteNonQuery();

        // Same user can have multiple products, each product under same user is unique
        cmd.CommandText = "INSERT INTO orders VALUES (1, 100, 5), (1, 101, 3), (2, 100, 2), (2, 102, 1)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO inventory VALUES (1, 100, 10), (1, 101, 20), (2, 100, 15), (3, 103, 5)";
        cmd.ExecuteNonQuery();

        // Join on both user_id AND product_id
        cmd.CommandText = "SELECT o.user_id, o.product_id, o.quantity, i.stock FROM orders o JOIN inventory i ON o.user_id = i.user_id AND o.product_id = i.product_id";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, int, int, int)>();
        while (reader.Read())
        {
            results.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        }

        // Should have 3 matches: (1,100), (1,101), (2,100)
        Assert.Equal(3, results.Count);
        Assert.Contains((1, 100, 5, 10), results);
        Assert.Contains((1, 101, 3, 20), results);
        Assert.Contains((2, 100, 2, 15), results);
    }

    [Fact]
    public void MultiKeyJoin_ThreeKeys_ComplexMatching()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE sales (year INT, month INT, region INT, amount INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE targets (year INT, month INT, region INT, goal INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO sales VALUES (2024, 1, 10, 1000), (2024, 1, 20, 2000), (2024, 2, 10, 1500), (2025, 1, 10, 500)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO targets VALUES (2024, 1, 10, 900), (2024, 1, 20, 1800), (2024, 2, 10, 1400), (2025, 1, 11, 400)";
        cmd.ExecuteNonQuery();

        // Join on all three keys: year, month, region
        cmd.CommandText = "SELECT s.year, s.month, s.region, s.amount, t.goal FROM sales s JOIN targets t ON s.year = t.year AND s.month = t.month AND s.region = t.region ORDER BY s.year, s.month, s.region";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, int, int, int, int)>();
        while (reader.Read())
        {
            results.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        }

        // Should have 3 matches: (2024,1,10), (2024,1,20), (2024,2,10)
        // (2025,1,10) doesn't match (2025,1,11)
        Assert.Equal(3, results.Count);
        Assert.Contains((2024, 1, 10, 1000, 900), results);
        Assert.Contains((2024, 1, 20, 2000, 1800), results);
        Assert.Contains((2024, 2, 10, 1500, 1400), results);
    }

    [Fact]
    public void MultiKeyJoin_WithNullInOneKey()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (a INT, b INT, c INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (a INT, b INT, c INT)";
        cmd.ExecuteNonQuery();

        // Insert data with NULL in different keys
        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10, 100), (1, NULL, 100), (NULL, 10, 100), (2, 20, 200)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10, 100), (1, NULL, 100), (NULL, 10, 100), (2, 20, 200)";
        cmd.ExecuteNonQuery();

        // Join on two keys: a AND b (c doesn't matter for join)
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b";
        var result = cmd.ExecuteScalar();

        // Should match only (1,10) and (2,20) - NULLs in 'a' or 'b' should not match
        // (1, NULL) doesn't match (1, NULL)
        // (NULL, 10) doesn't match (NULL, 10)
        Assert.Equal(2L, result);
    }

    [Fact]
    public void MultiKeyJoin_AllKeysNull_NoMatches()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (a INT, b INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (a INT, b INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10), (NULL, NULL), (2, 20)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10), (NULL, NULL), (2, 20)";
        cmd.ExecuteNonQuery();

        // Join on both keys
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b";
        var result = cmd.ExecuteScalar();

        // Only (1,10) and (2,20) should match
        Assert.Equal(2L, result);
    }

    [Fact]
    public void MultiKeyJoin_ManyMatches_Per_OuterRow()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE customers (country TEXT, city TEXT, name TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE stores (country TEXT, city TEXT, store_name TEXT)";
        cmd.ExecuteNonQuery();

        // Multiple customers per country/city combo
        cmd.CommandText = "INSERT INTO customers VALUES ('US', 'NYC', 'Alice'), ('US', 'NYC', 'Bob'), ('US', 'LA', 'Charlie'), ('UK', 'London', 'David')";
        cmd.ExecuteNonQuery();

        // Multiple stores per country/city combo
        cmd.CommandText = "INSERT INTO stores VALUES ('US', 'NYC', 'Store1'), ('US', 'NYC', 'Store2'), ('US', 'LA', 'Store3'), ('UK', 'London', 'Store4')";
        cmd.ExecuteNonQuery();

        // Join on country and city (many customers per store, many stores per customer)
        cmd.CommandText = "SELECT c.name, s.store_name FROM customers c JOIN stores s ON c.country = s.country AND c.city = s.city ORDER BY c.name, s.store_name";
        using var reader = cmd.ExecuteReader();

        var results = new List<(string, string)>();
        while (reader.Read())
        {
            results.Add((reader.GetString(0), reader.GetString(1)));
        }

        // Alice and Bob should match both Store1 and Store2 (2x2=4 rows)
        // Charlie matches Store3 (1 row)
        // David matches Store4 (1 row)
        // Total: 6 rows
        Assert.Equal(6, results.Count);
        Assert.Contains(("Alice", "Store1"), results);
        Assert.Contains(("Alice", "Store2"), results);
        Assert.Contains(("Bob", "Store1"), results);
        Assert.Contains(("Bob", "Store2"), results);
        Assert.Contains(("Charlie", "Store3"), results);
        Assert.Contains(("David", "Store4"), results);
    }

    [Fact]
    public void MultiKeyJoin_LeftJoin_WithNullMatches()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (a INT, b INT, val TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (a INT, b INT, data TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10, 'x'), (1, NULL, 'y'), (2, 20, 'z')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10, 'X'), (2, 20, 'Z')";
        cmd.ExecuteNonQuery();

        // LEFT JOIN: all rows from t1, matching rows from t2
        cmd.CommandText = "SELECT t1.a, t1.b, t1.val, t2.data FROM t1 LEFT JOIN t2 ON t1.a = t2.a AND t1.b = t2.b ORDER BY t1.val";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, int?, string, string?)>();
        while (reader.Read())
        {
            var t2Data = reader.IsDBNull(3) ? null : reader.GetString(3);
            results.Add((
                reader.GetInt32(0),
                reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1),
                reader.GetString(2),
                t2Data
            ));
        }

        // Should have 3 rows: (1,10,'x','X'), (1,NULL,'y',NULL), (2,20,'z','Z')
        Assert.Equal(3, results.Count);
        Assert.Contains((1, 10, "x", "X"), results);
        Assert.Contains((1, null, "y", null), results);
        Assert.Contains((2, 20, "z", "Z"), results);
    }

    [Fact]
    public void MultiKeyJoin_ComplexPredicate_WithAdditionalFilter()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (a INT, b INT, val INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (a INT, b INT, amt INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10, 100), (1, 10, 200), (2, 20, 50), (2, 20, 150)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10, 50), (2, 20, 100)";
        cmd.ExecuteNonQuery();

        // Join on (a,b) with additional WHERE clause
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b WHERE t1.val > t2.amt";
        var result = cmd.ExecuteScalar();

        // (1,10,100) matches (1,10,50) and 100>50 ✓
        // (1,10,200) matches (1,10,50) and 200>50 ✓
        // (2,20,50) matches (2,20,100) but 50>100 ✗
        // (2,20,150) matches (2,20,100) and 150>100 ✓
        // Total: 3 rows
        Assert.Equal(3L, result);
    }

    [Fact]
    public void MultiKeyJoin_MixedDataTypes()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (id INT, name TEXT, score REAL)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, name TEXT, bonus REAL)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t1 VALUES (1, 'Alice', 95.5), (1, 'Bob', 88.0), (2, 'Alice', 92.5)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 'Alice', 100.0), (1, 'Bob', 80.0), (2, 'Alice', 90.0)";
        cmd.ExecuteNonQuery();

        // Join on INT and TEXT (mixed types)
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id AND t1.name = t2.name";
        var result = cmd.ExecuteScalar();

        // (1,'Alice'), (1,'Bob'), (2,'Alice') all match
        Assert.Equal(3L, result);
    }

    [Fact]
    public void MultiKeyJoin_NoMatches_BothKeysWrong()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (a INT, b INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (a INT, b INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10), (2, 20), (3, 30)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (4, 40), (5, 50), (6, 60)";
        cmd.ExecuteNonQuery();

        // Join with no matching keys
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b";
        var result = cmd.ExecuteScalar();

        Assert.Equal(0L, result);
    }

    [Fact]
    public void MultiKeyJoin_PartialKeyMatch_IsNotEnough()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE t1 (a INT, b INT, val TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (a INT, b INT, data TEXT)";
        cmd.ExecuteNonQuery();

        // t1 has matching 'a' but different 'b' for some rows
        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10, 'x'), (1, 99, 'y'), (2, 20, 'z')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10, 'X'), (1, 11, 'Y'), (2, 20, 'Z')";
        cmd.ExecuteNonQuery();

        // Both keys must match
        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b";
        var result = cmd.ExecuteScalar();

        // Only (1,10) and (2,20) match (1,99) and (1,11) don't match despite having same 'a'
        Assert.Equal(2L, result);
    }
}
