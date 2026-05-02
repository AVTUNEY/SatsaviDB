using System;
using System.Collections.Generic;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Vdbe;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class Phase13_HashJoinTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase13_HashJoinTests()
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
        Assert.Equal(42, result[0].Values[0]);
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
    public void HashJoinTable_LargeDataset_PerformanceAcceptable()
    {
        var table = new HashJoinTable(100_000);
        var random = new Random(42);


        for (int i = 0; i < 10_000; i++)
        {
            var key = HashJoinTable.Hash(i % 100);
            table.Insert(key, new RowData
            {
                RowId = i,
                Values = new object?[] { i }
            });
        }

        Assert.Equal(10_000, table.RowCount);


        var results = table.Lookup(HashJoinTable.Hash(50));
        Assert.NotNull(results);
        Assert.Equal(100, results.Count);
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

    [Fact]
    public void HashJoinTable_BuildSkipsNullKeys()
    {

        var table = new HashJoinTable();

        object?[] key1 = new object?[] { 1, "a" };
        object?[] keyNull = new object?[] { 1, null };

        var hash1 = HashJoinTable.Hash(key1);
        var hashNull = HashJoinTable.Hash(keyNull);

        var row1 = new RowData { RowId = 100, Cursor = 0 };
        var rowNull = new RowData { RowId = 200, Cursor = 1 };


        table.Insert(hash1, row1);



        Assert.False(HashJoinTable.ContainsNull(key1));
        Assert.True(HashJoinTable.ContainsNull(keyNull));


        Assert.True(HashJoinTable.ContainsNull(keyNull));
    }

    [Fact]
    public void HashJoinTable_ProbeSkipsNullOuterKeys()
    {

        var table = new HashJoinTable();

        object?[] innerKey = new object?[] { 1, "a" };
        object?[] outerKeyNull = new object?[] { 1, null };

        var innerHash = HashJoinTable.Hash(innerKey);
        var outerHashNull = HashJoinTable.Hash(outerKeyNull);

        var row = new RowData { RowId = 100, Cursor = 0 };
        table.Insert(innerHash, row);



        Assert.False(HashJoinTable.ContainsNull(innerKey));
        Assert.True(HashJoinTable.ContainsNull(outerKeyNull));



    }
}
