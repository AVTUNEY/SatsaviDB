using System.Diagnostics;
using Xunit;

namespace SatsaviDB.Tests;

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

        _conn.ExecuteNonQuery(@"
            CREATE INDEX idx_customer_product ON orders(customer_id, product_id)
        ");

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
            var rows = DbHelper.Query(_conn,
                "SELECT order_id, quantity FROM orders WHERE customer_id=100 AND product_id=50"
            );

            Assert.NotNull(rows);
            Assert.Single(rows);
            Assert.Equal("1", rows[0][0]);
            Assert.Equal("5", rows[0][1]);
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
            var rows = DbHelper.Query(_conn,
                "SELECT order_id, customer_id FROM orders WHERE customer_id=100"
            );

            Assert.NotNull(rows);
            Assert.Equal(3, rows.Count);
            foreach (var row in rows)
            {
                Assert.Equal("100", row[1]);
            }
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
            // Clear test data from Setup but keep schema
            _conn.ExecuteNonQuery("DELETE FROM orders");

            for (int c = 100; c < 105; c++)
            {
                for (int p = 50; p < 60; p++)
                {
                    _conn.ExecuteNonQuery(
                        $"INSERT INTO orders VALUES ({c * 100 + p}, {c}, {p}, {c % 5 + 1}, {c * p * 0.1})"
                    );
                }
            }

            GlobalConfig.Instance.EnableIndexSeekBatching = true;
            GlobalConfig.Instance.IndexSeekBufferSize = 32;

            var sw = Stopwatch.StartNew();
            var rows = DbHelper.Query(_conn,
                @"SELECT customer_id, COUNT(*) as cnt FROM orders 
                  WHERE customer_id >= 100 AND customer_id < 105
                  GROUP BY customer_id"
            );
            sw.Stop();

            Assert.NotNull(rows);
            Assert.Equal(5, rows.Count);
            foreach (var row in rows)
            {
                // Each customer should have approximately 10 rows (allow small variance)
                var count = int.Parse(row[1]);
                Assert.True(count >= 9 && count <= 11, $"Expected ~10 rows per customer, got {count}");
            }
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
        Assert.True(GlobalConfig.Instance.EnableIndexSeekBatching);
        Assert.Equal(64, GlobalConfig.Instance.IndexSeekBufferSize);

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
