using System;
using System.Diagnostics;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class LimitPushdownTests : IDisposable
{
    private readonly SatsaviConnection _conn;
    private readonly string _tempDir;

    public LimitPushdownTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        _conn?.Dispose();
        try { Directory.Delete(_tempDir, true); } catch { }
    }

    [Fact]
    public void LimitWithOrderBy_ProducesCorrectResults()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT, name TEXT)");
        for (int i = 1; i <= 100; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t1 VALUES ({i}, {100 - i}, 'row_{i}')");

        var results = new List<(int id, int val, string name)>();
        using (var cmd = _conn.CreateCommand("SELECT id, val, name FROM t1 ORDER BY val DESC LIMIT 10"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    results.Add((
                        reader.GetInt32(0),
                        reader.GetInt32(1),
                        reader.GetString(2)
                    ));
                }
            }
        }

        Assert.Equal(10, results.Count);
        for (int i = 0; i < 10; i++)
        {
            Assert.Equal(99 - i, results[i].val);
        }
    }

    [Fact]
    public void LimitWithOrderByAsc_ProducesCorrectResults()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT)");
        for (int i = 1; i <= 50; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t1 VALUES ({i}, {i * 10})");

        var results = new List<int>();
        using (var cmd = _conn.CreateCommand("SELECT val FROM t1 ORDER BY val ASC LIMIT 5"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    results.Add(reader.GetInt32(0));
            }
        }

        Assert.Equal(5, results.Count);
        Assert.Equal(new[] { 10, 20, 30, 40, 50 }, results);
    }

    [Fact]
    public void LimitZero_ReturnsNoRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT)");
        for (int i = 1; i <= 10; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t1 VALUES ({i}, {i})");

        var results = new List<int>();
        using (var cmd = _conn.CreateCommand("SELECT id FROM t1 ORDER BY id DESC LIMIT 0"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    results.Add(reader.GetInt32(0));
            }
        }

        Assert.Empty(results);
    }

    [Fact]
    public void LimitLargerThanResultSet_ReturnsAllRows()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT)");
        for (int i = 1; i <= 5; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t1 VALUES ({i}, {i * 2})");

        var results = new List<int>();
        using (var cmd = _conn.CreateCommand("SELECT id FROM t1 ORDER BY val DESC LIMIT 100"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    results.Add(reader.GetInt32(0));
            }
        }

        Assert.Equal(5, results.Count);
    }

    [Fact]
    public void LimitWithMultipleOrderByColumns()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(category TEXT, value INT, id INT PRIMARY KEY)");

        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES ('A', 100, 1)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES ('A', 200, 2)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES ('B', 150, 3)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES ('B', 250, 4)");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES ('A', 50, 5)");

        var results = new List<(string cat, int val)>();
        using (var cmd = _conn.CreateCommand("SELECT category, value FROM t1 ORDER BY category ASC, value DESC LIMIT 3"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    results.Add((reader.GetString(0), reader.GetInt32(1)));
            }
        }

        Assert.Equal(3, results.Count);
        Assert.Equal(("A", 200), results[0]);
        Assert.Equal(("A", 100), results[1]);
        Assert.Equal(("A", 50), results[2]);
    }

    [Fact]
    public void LimitPerformance_LargeDataset()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT)");
        const int rowCount = 10000;
        DbHelper.Exec(_conn, "BEGIN");
        using (var insert = _conn.CreateCommand("INSERT INTO t1 VALUES (?1, ?2)"))
        {
            var idParam = insert.Parameters.Add(new SatsaviParameter { ParameterIndex = 1 });
            var valParam = insert.Parameters.Add(new SatsaviParameter { ParameterIndex = 2 });
            insert.Prepare();
            for (int i = 1; i <= rowCount; i++)
            {
                idParam.SetInt64(i);
                valParam.SetInt64(rowCount - i);
                insert.ExecuteNonQuery();
            }
        }
        DbHelper.Exec(_conn, "COMMIT");

        var sw = Stopwatch.StartNew();
        int resultCount = 0;
        using (var cmd = _conn.CreateCommand("SELECT id FROM t1 ORDER BY val DESC LIMIT 100"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    resultCount++;
            }
        }
        sw.Stop();

        Assert.Equal(100, resultCount);

        Assert.True(sw.ElapsedMilliseconds < 1000, $"Query took {sw.ElapsedMilliseconds}ms, expected < 1000ms");
    }

    [Fact]
    public void LimitWithoutOrderBy_NoLimit()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT)");
        for (int i = 1; i <= 20; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t1 VALUES ({i}, {i})");

        var results = new List<int>();
        using (var cmd = _conn.CreateCommand("SELECT id FROM t1 LIMIT 5"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    results.Add(reader.GetInt32(0));
            }
        }

        Assert.Equal(5, results.Count);
    }

    [Fact]
    public void LimitWithDistinct_ProducesCorrectResults()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, category TEXT)");

        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (1, 'A')");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (2, 'B')");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (3, 'A')");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (4, 'C')");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (5, 'B')");
        DbHelper.Exec(_conn, "INSERT INTO t1 VALUES (6, 'A')");

        var results = new List<string>();
        using (var cmd = _conn.CreateCommand("SELECT DISTINCT category FROM t1 LIMIT 2"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    results.Add(reader.GetString(0));
            }
        }

        Assert.Equal(2, results.Count);
        Assert.All(results, cat => Assert.True(cat == "A" || cat == "B" || cat == "C"));
    }

    [Fact]
    public void SequentialLimitQueries_AllCorrect()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, val INT)");
        for (int i = 1; i <= 100; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t1 VALUES ({i}, {i})");

        for (int limit = 1; limit <= 10; limit++)
        {
            var results = new List<int>();
            using (var cmd = _conn.CreateCommand($"SELECT id FROM t1 ORDER BY id ASC LIMIT {limit}"))
            {
                using (var reader = cmd.ExecuteReader())
                {
                    while (reader.Read())
                        results.Add(reader.GetInt32(0));
                }
            }

            Assert.Equal(limit, results.Count);
            for (int i = 0; i < limit; i++)
                Assert.Equal(i + 1, results[i]);
        }
    }

    [Fact]
    public void LimitWithOrderByDesc_LargeDataset()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t1(id INT PRIMARY KEY, score INT)");

        for (int i = 1; i <= 1000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t1 VALUES ({i}, {i})");

        var results = new List<int>();
        using (var cmd = _conn.CreateCommand("SELECT score FROM t1 ORDER BY score DESC LIMIT 20"))
        {
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                    results.Add(reader.GetInt32(0));
            }
        }

        Assert.Equal(20, results.Count);
        for (int i = 0; i < 20; i++)
            Assert.Equal(1000 - i, results[i]);
    }

    [Fact]
    public void DistinctLimitNoIndex_ReturnsCorrectCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT)");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 2000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO products VALUES ({i}, 'Cat_{i % 50}')");
        DbHelper.Exec(_conn, "COMMIT");

        int count = 0;
        using (var cmd = _conn.CreateCommand("SELECT DISTINCT category FROM products LIMIT 50"))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) count++;

        Assert.Equal(50, count);
    }

    [Fact]
    public void DistinctLimitWithIndex_ReturnsCorrectCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_cat ON products(category)");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 2000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO products VALUES ({i}, 'Cat_{i % 50}')");
        DbHelper.Exec(_conn, "COMMIT");

        int count = 0;
        using (var cmd = _conn.CreateCommand("SELECT DISTINCT category FROM products LIMIT 50"))
        using (var reader = cmd.ExecuteReader())
            while (reader.Read()) count++;

        Assert.Equal(50, count);
    }

    [Fact]
    public void CartesianDistinctSubqueries_ReturnsCorrectCount()
    {
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_cat ON products(category)");
        DbHelper.Exec(_conn, "CREATE TABLE customers (id INTEGER PRIMARY KEY, region TEXT)");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 2000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO products VALUES ({i}, 'Cat_{i % 50}')");
        for (int i = 1; i <= 1000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO customers VALUES ({i}, 'Region_{i % 10}')");
        DbHelper.Exec(_conn, "COMMIT");

        int count = 0;
        using (var cmd = _conn.CreateCommand(@"
            SELECT COUNT(*) FROM
            (SELECT p.category, c.region
             FROM (SELECT DISTINCT category FROM products LIMIT 50) p
             CROSS JOIN (SELECT DISTINCT region FROM customers LIMIT 10) c)"))
        using (var reader = cmd.ExecuteReader())
            if (reader.Read()) count = reader.GetInt32(0);

        Assert.Equal(500, count);
    }
}
