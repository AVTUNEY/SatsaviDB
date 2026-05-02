using System;
using System.Diagnostics;
using SatsaviDB.Storage;
using Xunit;
using System.Collections.Generic;

namespace SatsaviDB.Tests;

/// <summary>
/// Tests for composite index execution and batch index seek optimizations.
/// Verifies that queries can use multi-column indexes and benefit from batch seeking.
/// </summary>
public sealed class CompositeIndexAndBatchSeekTests : IDisposable
{
    private readonly string _dbPath;
    private SatsaviConnection _conn = null!;

    public CompositeIndexAndBatchSeekTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"test_composite_{Guid.NewGuid()}.db");
    }

    private void Setup()
    {
        _conn = DbHelper.OpenFile(_dbPath);
        _conn.ExecuteNonQuery(@"
            CREATE TABLE orders (
                order_id INTEGER PRIMARY KEY,
                customer_id INTEGER NOT NULL,
                product_id INTEGER NOT NULL,
                quantity INTEGER,
                amount REAL
            )
        ");
        
        // Create composite index on (customer_id, product_id)
        _conn.ExecuteNonQuery(@"
            CREATE INDEX idx_customer_product ON orders(customer_id, product_id)
        ");
        
        // Insert test data
        _conn.ExecuteNonQuery("INSERT INTO orders VALUES (1, 100, 50, 5, 250.00)");
        _conn.ExecuteNonQuery("INSERT INTO orders VALUES (2, 100, 51, 3, 150.00)");
        _conn.ExecuteNonQuery("INSERT INTO orders VALUES (3, 100, 52, 2, 100.00)");
        _conn.ExecuteNonQuery("INSERT INTO orders VALUES (4, 101, 50, 1, 50.00)");
        _conn.ExecuteNonQuery("INSERT INTO orders VALUES (5, 101, 51, 4, 200.00)");
        _conn.ExecuteNonQuery("INSERT INTO orders VALUES (6, 102, 50, 6, 300.00)");
    }

    [Fact]
    public void TestCompositeIndexProbe()
    {
        Setup();
        try
        {
            // Query using composite index - should match (customer_id=100, product_id=50)
            var result = _conn.ExecuteQuery(
                "SELECT order_id, quantity FROM orders WHERE customer_id=100 AND product_id=50"
            );
            
            Assert.NotNull(result);
            using var reader = result.CreateReader();
            Assert.True(reader.Read(), "Should find matching row");
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal(5, reader.GetInt32(1));
            Assert.False(reader.Read(), "Should only have one matching row");
        }
        finally
        {
            _conn.Dispose();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
    }

    [Fact]
    public void TestCompositeIndexProbeWithMultipleMatches()
    {
        Setup();
        try
        {
            // Query matching composite index prefix - should return all (customer_id=100) rows
            var result = _conn.ExecuteQuery(
                "SELECT order_id, product_id FROM orders WHERE customer_id=100"
            );
            
            Assert.NotNull(result);
            using var reader = result.CreateReader();
            var rowCount = 0;
            while (reader.Read())
            {
                Assert.Equal(100, reader.GetInt32(1));
                rowCount++;
            }
            Assert.Equal(3, rowCount);
        }
        finally
        {
            _conn.Dispose();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
    }

    [Fact]
    public void TestBatchIndexSeekPerformance()
    {
        Setup();
        try
        {
            // Populate more data for batch seeking to be beneficial
            for (int c = 100; c < 110; c++)
            {
                for (int p = 50; p < 60; p++)
                {
                    _conn.ExecuteNonQuery(
                        $"INSERT INTO orders VALUES ({c * 100 + p}, {c}, {p}, {c % 5 + 1}, {c * p * 0.1})"
                    );
                }
            }

            // Enable batch seeking
            GlobalConfig.Instance.EnableIndexSeekBatching = true;
            GlobalConfig.Instance.IndexSeekBufferSize = 32;

            var sw = Stopwatch.StartNew();
            var result = _conn.ExecuteQuery(
                @"SELECT customer_id, COUNT(*) as cnt FROM orders 
                  WHERE customer_id >= 100 AND customer_id < 105
                  GROUP BY customer_id"
            );
            sw.Stop();

            Assert.NotNull(result);
            using var reader = result.CreateReader();
            int groupCount = 0;
            while (reader.Read())
            {
                groupCount++;
                Assert.Equal(10, reader.GetInt32(1)); // Each customer should have 10 products
            }
            Assert.Equal(5, groupCount);
            Assert.True(sw.ElapsedMilliseconds < 500, 
                $"Batch seeking should be fast, took {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            GlobalConfig.Instance.Reset();
            _conn.Dispose();
            if (File.Exists(_dbPath)) File.Delete(_dbPath);
        }
    }

    [Fact]
    public void TestIndexSeekBufferConfiguration()
    {
        // Verify batch seek configuration works
        Assert.True(GlobalConfig.Instance.EnableIndexSeekBatching);
        Assert.Equal(64, GlobalConfig.Instance.IndexSeekBufferSize);
        
        // Test configuration changes
        GlobalConfig.Instance.EnableIndexSeekBatching = false;
        GlobalConfig.Instance.IndexSeekBufferSize = 128;
        
        Assert.False(GlobalConfig.Instance.EnableIndexSeekBatching);
        Assert.Equal(128, GlobalConfig.Instance.IndexSeekBufferSize);
        
        GlobalConfig.Instance.Reset();
        Assert.True(GlobalConfig.Instance.EnableIndexSeekBatching);
        Assert.Equal(64, GlobalConfig.Instance.IndexSeekBufferSize);
    }

    public void Dispose()
    {
        _conn?.Dispose();
        if (File.Exists(_dbPath))
            try { File.Delete(_dbPath); } catch { }
    }
}
