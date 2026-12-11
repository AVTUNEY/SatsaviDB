using System;
using System.IO;
using Xunit;
using SatsaviDB;
using SatsaviDB.Infrastructure.Caching;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class AggSlotArrayPoolTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public AggSlotArrayPoolTests()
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
    public void RentAndReturn_PoolCycling()
    {
        AggSlotArrayPool.Clear();

        var arr1 = AggSlotArrayPool.Rent(4);
        Assert.NotNull(arr1);
        Assert.Equal(4, arr1.Length);

        AggSlotArrayPool.Return(arr1);

        var arr2 = AggSlotArrayPool.Rent(4);
        Assert.Same(arr1, arr2);
    }

    [Fact]
    public void RentMultipleSizes_CorrectBuckets()
    {
        AggSlotArrayPool.Clear();

        var arr4 = AggSlotArrayPool.Rent(1);
        var arr8 = AggSlotArrayPool.Rent(5);
        var arr16 = AggSlotArrayPool.Rent(9);

        Assert.Equal(4, arr4.Length);
        Assert.Equal(8, arr8.Length);
        Assert.Equal(16, arr16.Length);

        AggSlotArrayPool.Return(arr4);
        AggSlotArrayPool.Return(arr8);
        AggSlotArrayPool.Return(arr16);
    }

    [Fact]
    public void Return_ClearsArray()
    {
        AggSlotArrayPool.Clear();

        var arr = AggSlotArrayPool.Rent(4);
        arr[0].Key = 123;
        arr[0].Val = null;

        AggSlotArrayPool.Return(arr);

        var arr2 = AggSlotArrayPool.Rent(4);
        Assert.Same(arr, arr2);
        Assert.Equal(0, arr2[0].Key);
    }

    [Fact]
    public void GetStats_ReturnsPoolInfo()
    {
        AggSlotArrayPool.Clear();

        var arr1 = AggSlotArrayPool.Rent(4);
        var arr2 = AggSlotArrayPool.Rent(8);

        AggSlotArrayPool.Return(arr1);
        AggSlotArrayPool.Return(arr2);

        var (count, bytes) = AggSlotArrayPool.GetStats();
        Assert.Equal(2, count);
        Assert.True(bytes > 0);
    }

    [Fact]
    public void Clear_EmptiesPool()
    {
        AggSlotArrayPool.Clear();
        var arr = AggSlotArrayPool.Rent(4);
        AggSlotArrayPool.Return(arr);

        var (before, _) = AggSlotArrayPool.GetStats();
        Assert.Equal(1, before);

        AggSlotArrayPool.Clear();

        var (after, _) = AggSlotArrayPool.GetStats();
        Assert.Equal(0, after);
    }

    [Fact]
    public async Task ThreadSafety_ConcurrentRentReturn()
    {
        AggSlotArrayPool.Clear();
        var errors = new List<Exception>();

        var tasks = Enumerable.Range(0, 10).Select(_ => Task.Run(() =>
        {
            try
            {
                for (int i = 0; i < 100; i++)
                {
                    var arr = AggSlotArrayPool.Rent(4 + (i % 3) * 4);
                    AggSlotArrayPool.Return(arr);
                }
            }
            catch (Exception ex)
            {
                lock (errors)
                    errors.Add(ex);
            }
        })).ToList();

        await Task.WhenAll(tasks);
        Assert.Empty(errors);
    }
}

public class AggregateExecutorTests
{
    [Fact]
    public void Integration_CountAggregateUsesPool()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        using (var db = OpenFile(dbPath))
        {
            try
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "CREATE TABLE t(id INT, val INT)";
                    cmd.ExecuteNonQuery();
                }

                for (int i = 0; i < 20; i++)
                {
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandText = $"INSERT INTO t VALUES ({i}, {i * 10})";
                        cmd.ExecuteNonQuery();
                    }
                }

                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "SELECT COUNT(*) FROM t";
                    var result = cmd.ExecuteScalar();
                    Assert.Equal(20L, (long)result!);
                }
            }
            finally
            {
                DeleteDirectoryRecursive(tempDir);
            }
        }
    }

    [Fact]
    public void Integration_SumAggregateUsesPool()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        using (var db = OpenFile(dbPath))
        {
            try
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "CREATE TABLE t(val INT)";
                    cmd.ExecuteNonQuery();
                }

                for (int i = 1; i <= 10; i++)
                {
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandText = $"INSERT INTO t VALUES ({i})";
                        cmd.ExecuteNonQuery();
                    }
                }

                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "SELECT SUM(val) FROM t";
                    var result = cmd.ExecuteScalar();
                    Assert.Equal(55L, (long)result!);
                }
            }
            finally
            {
                DeleteDirectoryRecursive(tempDir);
            }
        }
    }

    [Fact]
    public void Integration_GroupByWithMultipleAggregates()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        using (var db = OpenFile(dbPath))
        {
            try
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "CREATE TABLE t(category TEXT, amount INT)";
                    cmd.ExecuteNonQuery();
                }

                var data = new[]
                {
                    ("A", 100), ("A", 200), ("A", 150),
                    ("B", 50), ("B", 75),
                    ("C", 300)
                };

                foreach (var (cat, amt) in data)
                {
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandText = $"INSERT INTO t VALUES ('{cat}', {amt})";
                        cmd.ExecuteNonQuery();
                    }
                }

                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "SELECT category, COUNT(*) as cnt, SUM(amount) as total FROM t GROUP BY category ORDER BY category";
                    using (var reader = cmd.ExecuteReader())
                    {
                        int rows = 0;
                        while (reader.Read())
                        {
                            rows++;
                            var cat = reader.GetString(0);
                            var cnt = reader.GetInt64(1);
                            var total = reader.GetInt64(2);

                            if (cat == "A")
                            {
                                Assert.Equal(3, cnt);
                                Assert.Equal(450, total);
                            }
                            else if (cat == "B")
                            {
                                Assert.Equal(2, cnt);
                                Assert.Equal(125, total);
                            }
                            else if (cat == "C")
                            {
                                Assert.Equal(1, cnt);
                                Assert.Equal(300, total);
                            }
                        }
                        Assert.Equal(3, rows);
                    }
                }
            }
            finally
            {
                DeleteDirectoryRecursive(tempDir);
            }
        }
    }

    [Fact]
    public void Integration_GroupByWithManyGroupsPromotesAggIndex()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        using (var db = OpenFile(dbPath))
        {
            try
            {
                DbHelper.Exec(db, "CREATE TABLE t(category TEXT, amount INT)");
                DbHelper.Exec(db, "BEGIN");
                for (int i = 0; i < 96; i++)
                {
                    DbHelper.Exec(db, $"INSERT INTO t VALUES ('g{i:000}', {i})");
                    DbHelper.Exec(db, $"INSERT INTO t VALUES ('g{i:000}', {i + 1})");
                }
                DbHelper.Exec(db, "COMMIT");

                var rows = DbHelper.Query(db,
                    "SELECT category, COUNT(*) as cnt, SUM(amount) as total FROM t GROUP BY category ORDER BY category");

                Assert.Equal(96, rows.Count);
                Assert.Equal("g000", rows[0][0]?.ToString());
                Assert.Equal("2", rows[0][1]?.ToString());
                Assert.Equal("1", rows[0][2]?.ToString());
                Assert.Equal("g095", rows[^1][0]?.ToString());
                Assert.Equal("2", rows[^1][1]?.ToString());
                Assert.Equal("191", rows[^1][2]?.ToString());
            }
            finally
            {
                DeleteDirectoryRecursive(tempDir);
            }
        }
    }

    [Fact]
    public void Integration_AvgAggregate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        using (var db = OpenFile(dbPath))
        {
            try
            {
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "CREATE TABLE t(val REAL)";
                    cmd.ExecuteNonQuery();
                }

                for (int i = 0; i < 5; i++)
                {
                    using (var cmd = db.CreateCommand())
                    {
                        cmd.CommandText = $"INSERT INTO t VALUES ({i}.5)";
                        cmd.ExecuteNonQuery();
                    }
                }

                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "SELECT AVG(val) FROM t";
                    var result = cmd.ExecuteScalar();
                    double avg = result is double d ? d : double.Parse(result?.ToString() ?? "0");
                    Assert.True(avg > 2.0 && avg < 3.0);
                }
            }
            finally
            {
                DeleteDirectoryRecursive(tempDir);
            }
        }
    }
}
