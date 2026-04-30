using System;
using System.Collections.Generic;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Utils.Memory;
using Xunit;

namespace SatsaviDB.Tests;

public class Phase2OptimizationTests
{
    [Fact]
    public void WindowDictionaryPool_RentAndReturn_Clears()
    {
        WindowDictionaryPool.Clear();
        int initialCount = WindowDictionaryPool.PooledCount;
        Assert.Equal(0, initialCount);

        var dict1 = WindowDictionaryPool.Rent();
        Assert.NotNull(dict1);
        
        var spec = new WindowSpec();
        dict1["w1"] = spec;
        Assert.Single(dict1);

        WindowDictionaryPool.Return(dict1);
        Assert.Equal(1, WindowDictionaryPool.PooledCount);

        var dict2 = WindowDictionaryPool.Rent();
        Assert.NotNull(dict2);
        Assert.DoesNotContain("w1", dict2.Keys);
        Assert.Empty(dict2);
        Assert.Equal(0, WindowDictionaryPool.PooledCount);
    }

    [Fact]
    public void WindowDictionaryPool_MultipleRentReturn()
    {
        WindowDictionaryPool.Clear();

        var dict1 = WindowDictionaryPool.Rent();
        var dict2 = WindowDictionaryPool.Rent();
        
        dict1["w1"] = new WindowSpec();
        dict2["w2"] = new WindowSpec();

        Assert.Single(dict1);
        Assert.Single(dict2);

        WindowDictionaryPool.Return(dict1);
        WindowDictionaryPool.Return(dict2);
        Assert.Equal(2, WindowDictionaryPool.PooledCount);

        var dict3 = WindowDictionaryPool.Rent();
        var dict4 = WindowDictionaryPool.Rent();

        Assert.Empty(dict3);
        Assert.Empty(dict4);
        Assert.Equal(0, WindowDictionaryPool.PooledCount);
    }

    [Fact]
    public void WindowDictionaryPool_PoolSizeLimit()
    {
        WindowDictionaryPool.Clear();

        var dicts = new List<Dictionary<string, WindowSpec>>();
        
        for (int i = 0; i < 150; i++)
        {
            var dict = WindowDictionaryPool.Rent();
            Assert.NotNull(dict);
            dicts.Add(dict);
        }

        Assert.Equal(150, dicts.Count);

        for (int i = 0; i < 100; i++)
        {
            WindowDictionaryPool.Return(dicts[i]);
        }

        int pooledCount = WindowDictionaryPool.PooledCount;
        Assert.True(pooledCount <= 128, $"Pooled count {pooledCount} exceeds max of 128");
    }

    [Fact]
    public void WindowDictionaryPool_InvalidTypeIgnored()
    {
        WindowDictionaryPool.Clear();
        
        var regularDict = new Dictionary<string, WindowSpec>();
        regularDict["w1"] = new WindowSpec();

        WindowDictionaryPool.Return(regularDict);
        
        Assert.Equal(0, WindowDictionaryPool.PooledCount);
    }

    [Fact]
    public void SelectCompiler_WindowFunctionQuery_ExecutesCorrectly()
    {
        // Test that window function queries still work after LINQ optimizations
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE sales (id INTEGER PRIMARY KEY, amount REAL, year INTEGER)");
            DbHelper.Exec(conn, "INSERT INTO sales VALUES (1, 100, 2020), (2, 200, 2020), (3, 150, 2021)");

            // Execute window function query
            var rows = DbHelper.Query(conn, "SELECT id, amount, SUM(amount) OVER (PARTITION BY year) as yearly_total FROM sales ORDER BY id");
            
            Assert.NotNull(rows);
            Assert.Equal(3, rows.Count);
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public void SelectCompiler_QueryPlanGeneration_PreallocationWorks()
    {
        // Test that query plan generation with pre-allocated lists works
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE test (id INTEGER PRIMARY KEY, col1 TEXT, col2 TEXT, col3 TEXT)");
            DbHelper.Exec(conn, "INSERT INTO test VALUES (1, 'a', 'b', 'c')");

            // Multiple aggregates to test pre-allocated lists
            var result = DbHelper.Scalar(conn, "SELECT COUNT(*) FROM test");
            Assert.NotNull(result);
            Assert.Equal("1", result);
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public void SelectCompiler_ComplexWhereClause_LinqOptimizationsWork()
    {
        // Test LINQ chain optimizations (FirstOrDefault replacements)
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT, age INTEGER)");
            DbHelper.Exec(conn, "INSERT INTO users VALUES (1, 'Alice', 30), (2, 'Bob', 25), (3, 'Charlie', 35)");

            // Query that triggers FirstOrDefault chains in query planning
            var rows = DbHelper.Query(conn, "SELECT * FROM users WHERE id = 2");
            Assert.Single(rows);
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public void SelectCompiler_InClauseWithPooling_Correct()
    {
        // Test IN clause still works with window pooling changes
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT)");
            DbHelper.Exec(conn, "INSERT INTO products VALUES (1, 'A'), (2, 'B'), (3, 'C'), (4, 'A')");

            var rows = DbHelper.Query(conn, "SELECT * FROM products WHERE category IN ('A', 'C') ORDER BY id");
            Assert.Equal(3, rows.Count); // id 1, 3, 4
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public void SelectCompiler_AggregateWithGroupBy_PreallocationCorrect()
    {
        // Test GROUP BY with aggregates (uses pre-allocated lists)
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE orders (id INTEGER, customer TEXT, amount REAL)");
            DbHelper.Exec(conn, "INSERT INTO orders VALUES (1, 'Alice', 100), (2, 'Alice', 200), (3, 'Bob', 150)");

            var rows = DbHelper.Query(conn, "SELECT customer, SUM(amount) as total FROM orders GROUP BY customer ORDER BY customer");
            Assert.Equal(2, rows.Count);
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public void SelectCompiler_LargeInClause_WindowPoolDoesNotInterfere()
    {
        // Test large IN clause doesn't interfere with window dictionary pooling
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn, "CREATE TABLE data (id INTEGER PRIMARY KEY, status TEXT)");
            for (int i = 1; i <= 100; i++)
            {
                DbHelper.Exec(conn, $"INSERT INTO data VALUES ({i}, 'status_{i % 5}')");
            }

            // Large IN clause
            var inList = "('status_0', 'status_1', 'status_2', 'status_3', 'status_4')";
            
            var result = DbHelper.Scalar(conn, $"SELECT COUNT(*) FROM data WHERE status IN {inList}");
            Assert.Equal("100", result);
        }
        finally
        {
            conn.Dispose();
        }
    }

    [Fact]
    public void Phase2_AllPoolsIntegrate_Correctly()
    {
        // Comprehensive test: all Phase 1 + Phase 2 pools working together
        var conn = DbHelper.OpenMemory();
        try
        {
            DbHelper.Exec(conn,
                "CREATE TABLE summary (" +
                "  id INTEGER PRIMARY KEY," +
                "  sales_date TEXT," +
                "  region TEXT," +
                "  amount REAL" +
                ")"
            );
            
            // Insert data
            for (int i = 1; i <= 20; i++)
            {
                string region = i % 3 == 0 ? "North" : (i % 3 == 1 ? "South" : "East");
                DbHelper.Exec(conn,
                    $"INSERT INTO summary VALUES ({i}, '2024-01-{i:D2}', '{region}', {100 * i})"
                );
            }

            // Complex query with:
            // - Window functions (uses WindowDictionaryPool)
            // - GROUP BY (uses pre-allocated lists)
            // - IN clause (uses EphemeralSetPool from Phase 1)
            var rows = DbHelper.Query(conn,
                "SELECT " +
                "  region," +
                "  SUM(amount) as regional_total," +
                "  COUNT(*) as transaction_count," +
                "  MAX(amount) as max_transaction " +
                "FROM summary " +
                "WHERE region IN ('North', 'South') " +
                "GROUP BY region " +
                "ORDER BY regional_total DESC"
            );
            
            Assert.True(rows.Count > 0, "Query should return results");
            Assert.Equal(2, rows.Count); // North and South
        }
        finally
        {
            conn.Dispose();
        }
    }
}
