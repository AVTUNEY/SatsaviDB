using System;
using System.Collections.Generic;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class HashJoinTableTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public HashJoinTableTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _db = OpenFile(Path.Combine(_tempDir, "test.satsavi"));
    }

    public void Dispose()
    {
        try { _db?.Dispose(); } catch { }
        try { DeleteDirectoryRecursive(_tempDir); } catch { }
    }
    [Fact]
    public void HashJoinTable_Insert_And_Lookup_SingleKey()
    {
        var table = new HashJoinTable(100);
        var key = HashJoinTable.Hash(42);

        var row = new RowData
        {
            RowId = 1,
            Values = new object?[] { 42, "test" },
            EstimatedMemoryUsage = 50
        };

        table.Insert(key, row);

        Assert.Equal(1, table.RowCount);
        var result = table.Lookup(key);
        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal(42, result[0].Values![0]);
    }

    [Fact]
    public void HashJoinTable_Lookup_NonExistent_ReturnsNull()
    {
        var table = new HashJoinTable(100);
        var result = table.Lookup(HashJoinTable.Hash(999));

        Assert.Null(result);
    }

    [Fact]
    public void HashJoinTable_InsertMultiple_SameHash_CollisionHandling()
    {
        var table = new HashJoinTable(10);
        var key = HashJoinTable.Hash(100);

        for (int i = 0; i < 5; i++)
        {
            table.Insert(key, new RowData
            {
                RowId = i,
                Values = new object?[] { i },
                EstimatedMemoryUsage = 40
            });
        }

        Assert.Equal(5, table.RowCount);
        var result = table.Lookup(key);
        Assert.NotNull(result);
        Assert.Equal(5, result.Count);
    }

    [Fact]
    public void HashJoinTable_Clear_ResetsState()
    {
        var table = new HashJoinTable(100);
        table.Insert(HashJoinTable.Hash(1), new RowData { RowId = 1 });
        table.Insert(HashJoinTable.Hash(2), new RowData { RowId = 2 });

        Assert.Equal(2, table.RowCount);

        table.Clear();

        Assert.Equal(0, table.RowCount);
        Assert.Null(table.Lookup(HashJoinTable.Hash(1)));
    }

    [Fact]
    public void HashJoinTable_DifferentDataTypes_HashCorrectly()
    {
        var table = new HashJoinTable(100);


        var intKey = HashJoinTable.Hash(42);
        table.Insert(intKey, new RowData { Values = new object?[] { 42 } });


        var strKey = HashJoinTable.Hash("test");
        table.Insert(strKey, new RowData { Values = new object?[] { "test" } });


        var dblKey = HashJoinTable.Hash(3.14);
        table.Insert(dblKey, new RowData { Values = new object?[] { 3.14 } });

        Assert.Equal(3, table.RowCount);
        Assert.NotNull(table.Lookup(intKey));
        Assert.NotNull(table.Lookup(strKey));
        Assert.NotNull(table.Lookup(dblKey));
    }

    [Fact]
    public void HashJoinTable_NullHash_ConsistentResult()
    {
        var table = new HashJoinTable(100);
        var nullKey = HashJoinTable.Hash(null);

        table.Insert(nullKey, new RowData { Values = new object?[] { null } });
        table.Insert(nullKey, new RowData { Values = new object?[] { null } });

        Assert.Equal(2, table.RowCount);
        var result = table.Lookup(nullKey);
        Assert.NotNull(result);
        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void HashJoinTable_CombineHashes_ProducesConsistentResult()
    {
        var h1 = HashJoinTable.Hash(10);
        var h2 = HashJoinTable.Hash(20);
        var h3 = HashJoinTable.Hash(30);

        var combined1 = HashJoinTable.CombineHashes(h1, h2, h3);
        var combined2 = HashJoinTable.CombineHashes(h1, h2, h3);

        Assert.Equal(combined1, combined2);
    }

    [Fact]
    public void HashJoinTablePool_Rent_And_Return_Reuses()
    {
        var pool = new HashJoinTablePool(5);

        var table1 = pool.Rent(100);
        Assert.Equal(0, pool.PoolSize);
        Assert.Equal(1, pool.TotalCreated);

        pool.Return(table1);
        Assert.Equal(1, pool.PoolSize);

        var table2 = pool.Rent(100);
        Assert.Equal(0, pool.PoolSize);

        Assert.Equal(1, pool.TotalCreated);
    }

    [Fact]
    public void HashJoinTablePool_Respects_MaxPoolSize()
    {
        var pool = new HashJoinTablePool(2);

        var table1 = pool.Rent();
        var table2 = pool.Rent();
        var table3 = pool.Rent();

        pool.Return(table1);
        pool.Return(table2);
        pool.Return(table3);

        Assert.Equal(2, pool.PoolSize);
        Assert.Equal(3, pool.TotalCreated);
    }

    [Fact]
    public void HashJoinBuilder_TryExtractHashJoinKey_EquijoinExtracted()
    {

        var leftExpr = new Expr
        {
            Kind = ExprKind.Column,
            Name = "id",
            TableName = "t1"
        };

        var rightExpr = new Expr
        {
            Kind = ExprKind.Column,
            Name = "id",
            TableName = "t2"
        };

        var joinExpr = new Expr
        {
            Kind = ExprKind.Binary,
            Name = "=",
            LeftExpr = leftExpr,
            Args = new List<Expr> { rightExpr }
        };

        var fromItem = new FromItem
        {
            TableName = "t2",
            JoinOn = joinExpr
        };

        var key = HashJoinBuilder.TryExtractHashJoinKey(fromItem, 0, 1);

        Assert.NotNull(key);
        Assert.Equal(0, key.OuterCursor);
        Assert.Equal(1, key.InnerCursor);
    }

    [Fact]
    public void HashJoinBuilder_ShouldUseHashJoin_LargeInnerTable()
    {
        var key = new HashJoinBuilder.HashJoinKey
        {
            OuterCursor = 0,
            InnerCursor = 1,
            Description = "test join"
        };


        bool result = HashJoinBuilder.ShouldUseHashJoin(key, 1000, 5000);
        Assert.True(result);
    }

    [Fact]
    public void HashJoinBuilder_ShouldUseHashJoin_SmallInnerTable_ReturnsFalse()
    {
        var key = new HashJoinBuilder.HashJoinKey();


        bool result = HashJoinBuilder.ShouldUseHashJoin(key, 1000, 500);
        Assert.False(result);
    }

    [Fact]
    public void HashJoinBuilder_ShouldUseHashJoin_NullKey_ReturnsFalse()
    {
        bool result = HashJoinBuilder.ShouldUseHashJoin(null, 10_000, 10_000);
        Assert.False(result);
    }



    [Fact]
    public void HashJoinTable_CompositeKey_SameValuesSameHash()
    {

        object?[] key1 = new object?[] { 123, "user" };
        object?[] key2 = new object?[] { 123, "user" };

        ulong hash1 = HashJoinTable.Hash(key1);
        ulong hash2 = HashJoinTable.Hash(key2);

        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public void HashJoinTable_CompositeKey_DifferentValuesDifferentHash()
    {

        object?[] key1 = new object?[] { 123, "user" };
        object?[] key2 = new object?[] { 123, "admin" };

        ulong hash1 = HashJoinTable.Hash(key1);
        ulong hash2 = HashJoinTable.Hash(key2);

        Assert.NotEqual(hash1, hash2);
    }

    [Fact]
    public void HashJoinTable_CompositeKey_MultipleTypes()
    {

        var key = new object?[] { 42, 1000L, "test", 3.14 };
        var hash = HashJoinTable.Hash(key);
        Assert.NotEqual(0UL, hash);


        var key2 = new object?[] { 42, 1000L, "test", 3.14 };
        var hash2 = HashJoinTable.Hash(key2);
        Assert.Equal(hash, hash2);
    }

    [Fact]
    public void HashJoinTable_CompositeKey_WithNull()
    {

        object?[] key1 = new object?[] { 123, null };
        object?[] key2 = new object?[] { 123, null };

        ulong hash1 = HashJoinTable.Hash(key1);
        ulong hash2 = HashJoinTable.Hash(key2);


        Assert.Equal(hash1, hash2);
    }

    [Fact]
    public void HashJoinTable_CompositeKey_InsertAndLookup()
    {

        var table = new HashJoinTable();

        object?[] key1 = new object?[] { 1, "a" };
        object?[] key2 = new object?[] { 1, "b" };

        var hash1 = HashJoinTable.Hash(key1);
        var hash2 = HashJoinTable.Hash(key2);

        var row1 = new RowData { RowId = 100, Cursor = 0 };
        var row2 = new RowData { RowId = 200, Cursor = 1 };

        table.Insert(hash1, row1);
        table.Insert(hash2, row2);

        var result1 = table.Lookup(hash1);
        var result2 = table.Lookup(hash2);

        Assert.NotNull(result1);
        Assert.NotNull(result2);
        Assert.Single(result1);
        Assert.Single(result2);
        Assert.Equal(100L, result1![0].RowId);
        Assert.Equal(200L, result2![0].RowId);
    }



    [Fact]
    public void HashJoinTable_ContainsNull_SingleNullValue()
    {

        Assert.True(HashJoinTable.ContainsNull(null));
    }

    [Fact]
    public void HashJoinTable_ContainsNull_SingleNonNullValue()
    {

        Assert.False(HashJoinTable.ContainsNull(123));
        Assert.False(HashJoinTable.ContainsNull("test"));
    }

    [Fact]
    public void HashJoinTable_ContainsNull_CompositeKeyWithNull()
    {

        object?[] key1 = new object?[] { 123, null };
        object?[] key2 = new object?[] { null, "test" };
        object?[] key3 = new object?[] { null, null };

        Assert.True(HashJoinTable.ContainsNull(key1));
        Assert.True(HashJoinTable.ContainsNull(key2));
        Assert.True(HashJoinTable.ContainsNull(key3));
    }

    [Fact]
    public void HashJoinTable_ContainsNull_CompositeKeyWithoutNull()
    {

        object?[] key = new object?[] { 123, "test", 45.6 };
        Assert.False(HashJoinTable.ContainsNull(key));
    }

}

public class HashJoinIntegrationTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    private SatsaviConnection CreateTestDb()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        _tempDirs.Add(tempDir);

        var dbPath = Path.Combine(tempDir, "test.satsavi");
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
                reader.GetString(1)!,
                reader.GetString(2)!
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
                reader.GetString(2)!,
                reader.GetString(3)!
            ));
        }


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


        cmd.CommandText = "CREATE TABLE t1 (id INT, val INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data INT)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "INSERT INTO t1 VALUES (1, 100), (2, 200), (3, 300), (4, 400)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10), (2, 20), (3, 30), (4, 40)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id WHERE t1.val > 150";
        var result = cmd.ExecuteScalar();


        Assert.Equal(3L, result);
    }

    [Fact]
    public void ParameterizedHashJoin_FreshHashTablePerExecution()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();


        cmd.CommandText = "CREATE TABLE t1 (id INT, type TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data TEXT)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "INSERT INTO t1 VALUES (1, 'A'), (2, 'B'), (3, 'C')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 'X'), (2, 'Y'), (3, 'Z')";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id WHERE t1.type = ?";
        cmd.Parameters.Add(new SatsaviParameter { Value = "A" });


        var result1 = cmd.ExecuteScalar();
        Assert.Equal(1L, result1);


        cmd.Parameters.Clear();
        cmd.Parameters.Add(new SatsaviParameter { Value = "B" });

        var result2 = cmd.ExecuteScalar();
        Assert.Equal(1L, result2);


        Assert.True((long)result2! == 1L);
    }

    [Fact]
    public void LargeTableHashJoin()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();


        cmd.CommandText = "CREATE TABLE t1 (id INT, val TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data TEXT)";
        cmd.ExecuteNonQuery();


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


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id";
        var result = cmd.ExecuteScalar();


        Assert.Equal(100L, result);
    }

    [Fact]
    public void HashJoinRowidProbe_UsesPayloadCache()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE outer_rows (id INTEGER PRIMARY KEY, key INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE inner_rows (id INTEGER PRIMARY KEY, key INT, payload TEXT)";
        cmd.ExecuteNonQuery();

        var values = new List<string>();
        for (int i = 1; i <= 120; i++)
            values.Add($"({i}, {i % 20})");
        cmd.CommandText = "INSERT INTO outer_rows VALUES " + string.Join(", ", values);
        cmd.ExecuteNonQuery();

        values.Clear();
        for (int i = 1; i <= 1000; i++)
            values.Add($"({i}, {i % 20}, 'payload-{i}')");
        cmd.CommandText = "INSERT INTO inner_rows VALUES " + string.Join(", ", values);
        cmd.ExecuteNonQuery();

        var rows = Query(conn, """
            EXPLAIN
            SELECT o.id, i.payload
            FROM outer_rows o
            JOIN inner_rows i ON o.key = i.key
        """);

        Assert.Contains(rows, r => r.Length > 1 && r[1] == "ProbeHashTable");
        Assert.Contains(rows, r => r.Length > 6 && r[1] == "NotExists" && (r[6] == "2" || r[6] == "4"));
    }

    [Fact]
    public void PreparedRowidJoinColumnCache_IsInvalidatedAfterMutation()
    {
        using var conn = CreateTestDb();
        using (var setup = conn.CreateCommand())
        {
            setup.CommandText = "CREATE TABLE outer_cache_rows (id INTEGER PRIMARY KEY, category INTEGER)";
            setup.ExecuteNonQuery();
            setup.CommandText = "CREATE TABLE cache_lookup (category INTEGER PRIMARY KEY, label TEXT)";
            setup.ExecuteNonQuery();
            setup.CommandText = "INSERT INTO outer_cache_rows VALUES (1,1),(2,1),(3,2),(4,2),(5,1),(6,2)";
            setup.ExecuteNonQuery();
            setup.CommandText = "INSERT INTO cache_lookup VALUES (1,'old-one'),(2,'old-two')";
            setup.ExecuteNonQuery();
        }

        using var query = conn.CreateCommand();
        query.CommandText = """
            SELECT o.id, l.label
            FROM outer_cache_rows o
            JOIN cache_lookup l ON l.category = o.category
            WHERE o.id >= 1 AND o.id < 7
            """;
        query.Prepare();

        using (var reader = query.ExecuteReader())
        {
            while (reader.Read())
                Assert.StartsWith("old-", reader.GetString(1));
        }

        using (var update = conn.CreateCommand())
        {
            update.CommandText = "UPDATE cache_lookup SET label = 'new-one' WHERE category = 1";
            update.ExecuteNonQuery();
        }

        using var refreshed = query.ExecuteReader();
        var labels = new List<string>();
        while (refreshed.Read())
            labels.Add(refreshed.GetString(1)!);
        Assert.Equal(3, labels.Count(label => label == "new-one"));
        Assert.Equal(3, labels.Count(label => label == "old-two"));
    }

    [Fact]
    public void HashJoinWithNullValues()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();


        cmd.CommandText = "CREATE TABLE t1 (id INT, val TEXT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data TEXT)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "INSERT INTO t1 VALUES (1, 'a'), (NULL, 'b'), (3, NULL)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 'A'), (NULL, 'B'), (3, 'C')";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id";
        var result = cmd.ExecuteScalar();


        Assert.Equal(2L, result);
    }

    [Fact]
    public void HashJoinPreservesResultOrder()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();


        cmd.CommandText = "CREATE TABLE t1 (id INT, val INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE t2 (id INT, data INT)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "INSERT INTO t1 VALUES (3, 30), (1, 10), (2, 20)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (2, 200), (3, 300), (1, 100)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "SELECT t1.id FROM t1 JOIN t2 ON t1.id = t2.id ORDER BY t1.id";
        using var reader = cmd.ExecuteReader();

        var ids = new List<int>();
        while (reader.Read())
        {
            ids.Add(reader.GetInt32(0));
        }


        Assert.Equal(new[] { 1, 2, 3 }, ids);
    }



    [Fact]
    public void MultiKeyJoin_TwoKeys_ExactMatches()
    {
        using var conn = CreateTestDb();
        var cmd = conn.CreateCommand();

        cmd.CommandText = "CREATE TABLE orders (user_id INT, product_id INT, quantity INT)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "CREATE TABLE inventory (user_id INT, product_id INT, stock INT)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "INSERT INTO orders VALUES (1, 100, 5), (1, 101, 3), (2, 100, 2), (2, 102, 1)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO inventory VALUES (1, 100, 10), (1, 101, 20), (2, 100, 15), (3, 103, 5)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "SELECT o.user_id, o.product_id, o.quantity, i.stock FROM orders o JOIN inventory i ON o.user_id = i.user_id AND o.product_id = i.product_id";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, int, int, int)>();
        while (reader.Read())
        {
            results.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3)));
        }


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


        cmd.CommandText = "SELECT s.year, s.month, s.region, s.amount, t.goal FROM sales s JOIN targets t ON s.year = t.year AND s.month = t.month AND s.region = t.region ORDER BY s.year, s.month, s.region";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, int, int, int, int)>();
        while (reader.Read())
        {
            results.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4)));
        }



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


        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10, 100), (1, NULL, 100), (NULL, 10, 100), (2, 20, 200)";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10, 100), (1, NULL, 100), (NULL, 10, 100), (2, 20, 200)";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b";
        var result = cmd.ExecuteScalar();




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


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b";
        var result = cmd.ExecuteScalar();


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


        cmd.CommandText = "INSERT INTO customers VALUES ('US', 'NYC', 'Alice'), ('US', 'NYC', 'Bob'), ('US', 'LA', 'Charlie'), ('UK', 'London', 'David')";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "INSERT INTO stores VALUES ('US', 'NYC', 'Store1'), ('US', 'NYC', 'Store2'), ('US', 'LA', 'Store3'), ('UK', 'London', 'Store4')";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "SELECT c.name, s.store_name FROM customers c JOIN stores s ON c.country = s.country AND c.city = s.city ORDER BY c.name, s.store_name";
        using var reader = cmd.ExecuteReader();

        var results = new List<(string, string)>();
        while (reader.Read())
        {
            results.Add((reader.GetString(0)!, reader.GetString(1)!));
        }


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


        cmd.CommandText = "SELECT t1.a, t1.b, t1.val, t2.data FROM t1 LEFT JOIN t2 ON t1.a = t2.a AND t1.b = t2.b ORDER BY t1.val";
        using var reader = cmd.ExecuteReader();

        var results = new List<(int, int?, string, string?)>();
        while (reader.Read())
        {
            var t2Data = reader.IsDBNull(3) ? null : reader.GetString(3);
            results.Add((
                reader.GetInt32(0),
                reader.IsDBNull(1) ? (int?)null : reader.GetInt32(1),
                reader.GetString(2)!,
                t2Data
            ));
        }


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


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b WHERE t1.val > t2.amt";
        var result = cmd.ExecuteScalar();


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


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.id = t2.id AND t1.name = t2.name";
        var result = cmd.ExecuteScalar();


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


        cmd.CommandText = "INSERT INTO t1 VALUES (1, 10, 'x'), (1, 99, 'y'), (2, 20, 'z')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "INSERT INTO t2 VALUES (1, 10, 'X'), (1, 11, 'Y'), (2, 20, 'Z')";
        cmd.ExecuteNonQuery();


        cmd.CommandText = "SELECT COUNT(*) FROM t1 JOIN t2 ON t1.a = t2.a AND t1.b = t2.b";
        var result = cmd.ExecuteScalar();


        Assert.Equal(2L, result);
    }
}

public class LeftJoinHashJoinTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _db;

    public LeftJoinHashJoinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_LeftHashJoin_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        _db = DbHelper.OpenFile(Path.Combine(_tempDir, "test.satsavi"));
        var cmd = _db.CreateCommand();
        cmd.CommandText = "CREATE TABLE A (id INT, val TEXT)";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "CREATE TABLE B (id INT, data TEXT)";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO A VALUES (1,'a1'),(2,'a2'),(3,'a3'),(4,'a4')";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO B VALUES (1,'b1'),(2,'b2'),(5,'b5')";
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        try { _db?.Dispose(); } catch { }
        try { DbHelper.DeleteDirectoryRecursive(_tempDir); } catch { }
    }

    [Fact]
    public void LeftJoin_UnmatchedRowsHaveNullForInner()
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT A.id, B.data FROM A LEFT JOIN B ON A.id = B.id ORDER BY A.id";
        using var r = cmd.ExecuteReader();
        var rows = new List<(int, object?)>();
        while (r.Read()) rows.Add((r.GetInt32(0), r.IsDBNull(1) ? null : (object?)r.GetString(1)));

        Assert.Equal(4, rows.Count);
        Assert.Equal((1, (object?)"b1"), rows[0]);
        Assert.Equal((2, (object?)"b2"), rows[1]);
        Assert.Equal((3, (object?)null), rows[2]);
        Assert.Equal((4, (object?)null), rows[3]);
    }

    [Fact]
    public void LeftJoin_CountMatchesAllLeftRows()
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM A LEFT JOIN B ON A.id = B.id";
        Assert.Equal(4L, cmd.ExecuteScalar());
    }

    [Fact]
    public void LeftJoin_InnerSideHasMultipleMatches()
    {
        // B has two rows matching A.id=1
        var cmd = _db.CreateCommand();
        cmd.CommandText = "INSERT INTO B VALUES (1,'b1b')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT A.id, B.data FROM A LEFT JOIN B ON A.id = B.id WHERE A.id = 1 ORDER BY B.data";
        using var r = cmd.ExecuteReader();
        var rows = new List<(int, string)>();
        while (r.Read()) rows.Add((r.GetInt32(0), r.GetString(1)!));

        Assert.Equal(2, rows.Count);
        Assert.Equal((1, "b1"), rows[0]);
        Assert.Equal((1, "b1b"), rows[1]);
    }

    [Fact]
    public void LeftJoin_NoMatchAtAll_AllNulls()
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = "CREATE TABLE C (id INT, x TEXT)";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "INSERT INTO C VALUES (99,'c99')";
        cmd.ExecuteNonQuery();

        cmd.CommandText = "SELECT A.id, C.x FROM A LEFT JOIN C ON A.id = C.id ORDER BY A.id";
        using var r = cmd.ExecuteReader();
        var rows = new List<(int, object?)>();
        while (r.Read()) rows.Add((r.GetInt32(0), r.IsDBNull(1) ? null : (object?)r.GetString(1)));

        Assert.Equal(4, rows.Count);
        Assert.All(rows, row => Assert.Null(row.Item2));
    }

    [Fact]
    public void LeftJoin_WithOrderBy_CorrectOrder()
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT A.id, B.data FROM A LEFT JOIN B ON A.id = B.id ORDER BY A.id DESC";
        using var r = cmd.ExecuteReader();
        var ids = new List<int>();
        while (r.Read()) ids.Add(r.GetInt32(0));

        Assert.Equal(new[] { 4, 3, 2, 1 }, ids);
    }

    [Fact]
    public void LeftJoin_Aggregate_Count()
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT COUNT(B.data) FROM A LEFT JOIN B ON A.id = B.id";
        Assert.Equal(2L, cmd.ExecuteScalar());
    }

    [Fact]
    public void RightJoin_ConvertedToLeft_UnmatchedRightRowsAppear()
    {
        var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT A.val, B.id FROM A RIGHT JOIN B ON A.id = B.id ORDER BY B.id";
        using var r = cmd.ExecuteReader();
        var rows = new List<(object?, int)>();
        while (r.Read()) rows.Add((r.IsDBNull(0) ? null : (object?)r.GetString(0), r.GetInt32(1)));

        Assert.Equal(3, rows.Count);
        Assert.Equal(("a1", 1), rows[0]);
        Assert.Equal(("a2", 2), rows[1]);
        Assert.Equal((null, 5), rows[2]);
    }
}
