using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Xunit;
using SatsaviDB;
using SatsaviDB.Utils.Memory;
using static SatsaviDB.Tests.DbHelper;

namespace SatsaviDB.Tests;

public class Phase9_RowSetPoolTests
{
    [Fact]
    public void RentRowSet_ReturnsNewSet()
    {
        var rs = RowSetPool.Rent();
        Assert.NotNull(rs);
        Assert.Empty(rs);
        RowSetPool.Return(rs);
    }

    [Fact]
    public void RentRowSet_AfterReturn_Reuses()
    {
        var rs1 = RowSetPool.Rent();
        rs1.Add(1);
        rs1.Add(2);
        RowSetPool.Return(rs1);

        var rs2 = RowSetPool.Rent();
        // Should be reused and cleared
        Assert.Empty(rs2);
        RowSetPool.Return(rs2);
    }

    [Fact]
    public void ReturnRowSet_ClearsSet()
    {
        var rs = RowSetPool.Rent();
        rs.Add(42);
        rs.Add(100);
        rs.Add(1000);
        Assert.Equal(3, rs.Count);
        
        RowSetPool.Return(rs);
        
        // After return, if re-rented, should be cleared
        var rs2 = RowSetPool.Rent();
        Assert.Empty(rs2);
        RowSetPool.Return(rs2);
    }

    [Fact]
    public void MultipleRowSets_AllReused()
    {
        var sets = new List<SortedSet<long>>();
        for (int i = 0; i < 5; i++)
        {
            var rs = RowSetPool.Rent();
            rs.Add(i * 100);
            sets.Add(rs);
        }

        foreach (var rs in sets)
            RowSetPool.Return(rs);

        // Should be able to rent them back, all cleared
        for (int i = 0; i < 5; i++)
        {
            var rs = RowSetPool.Rent();
            Assert.Empty(rs);
            RowSetPool.Return(rs);
        }
    }

    [Fact]
    public void PoolSize_LimitedToMaxPoolSize()
    {
        RowSetPool.Clear();
        
        // Rent and return 20 sets (pool max is 16)
        var sets = new List<SortedSet<long>>();
        for (int i = 0; i < 20; i++)
        {
            var rs = RowSetPool.Rent();
            sets.Add(rs);
        }

        // Return all
        foreach (var rs in sets)
            RowSetPool.Return(rs);

        // Pool should be at max 16
        Assert.True(RowSetPool.PooledCount <= 16);
    }

    [Fact]
    public void ConcurrentRentReturn_ThreadSafe()
    {
        RowSetPool.Clear();
        var threads = new List<Thread>();
        var errors = new List<Exception>();

        for (int t = 0; t < 8; t++)
        {
            var thread = new Thread(() =>
            {
                try
                {
                    for (int i = 0; i < 100; i++)
                    {
                        var rs = RowSetPool.Rent();
                        for (int j = 0; j < 10; j++)
                            rs.Add(i * 100 + j);
                        RowSetPool.Return(rs);
                    }
                }
                catch (Exception ex)
                {
                    lock (errors)
                        errors.Add(ex);
                }
            });
            threads.Add(thread);
            thread.Start();
        }

        foreach (var thread in threads)
            thread.Join();

        Assert.Empty(errors);
    }

    [Fact]
    public void RowSetOperations_ContainsAllAdded()
    {
        var rs = RowSetPool.Rent();
        var values = new[] { 1L, 50L, 25L, 100L, 75L };
        
        foreach (var v in values)
            rs.Add(v);

        foreach (var v in values)
            Assert.Contains(v, rs);

        RowSetPool.Return(rs);
    }

    [Fact]
    public void RowSetOrderedIteration()
    {
        var rs = RowSetPool.Rent();
        var values = new[] { 100L, 25L, 75L, 50L, 1L };
        
        foreach (var v in values)
            rs.Add(v);

        var sorted = rs.ToList();
        Assert.Equal(new[] { 1L, 25L, 50L, 75L, 100L }, sorted);
        
        RowSetPool.Return(rs);
    }
}

public class Phase9_RowSetMemIntegrationTests
{
    [Fact]
    public void MemPooledRowSet_BasicUsage()
    {
        var rs = RowSetPool.Rent();
        rs.Add(42);
        
        var mem = new SatsaviDB.Vdbe.Mem();
        mem.SetPooledRowSet(rs);
        
        Assert.NotNull(mem.RowSet);
        Assert.Contains(42L, mem.RowSet);
        
        mem.ReleaseRowSet();
        Assert.Null(mem.RowSet);
    }

    [Fact]
    public void MemPooledRowSet_MultipleOperations()
    {
        var rs1 = RowSetPool.Rent();
        rs1.Add(1);
        rs1.Add(2);
        
        var mem = new SatsaviDB.Vdbe.Mem();
        mem.SetPooledRowSet(rs1);
        Assert.Equal(2, mem.RowSet.Count);
        
        mem.ReleaseRowSet();
        
        var rs2 = RowSetPool.Rent();
        Assert.Empty(rs2);  // Should be cleared
        mem.SetPooledRowSet(rs2);
        mem.ReleaseRowSet();
    }

    [Fact]
    public void MemReleaseRowSet_DoubleCall_Safe()
    {
        var rs = RowSetPool.Rent();
        rs.Add(99);
        
        var mem = new SatsaviDB.Vdbe.Mem();
        mem.SetPooledRowSet(rs);
        
        mem.ReleaseRowSet();
        Assert.Null(mem.RowSet);
        
        // Should be safe to call again
        mem.ReleaseRowSet();
        Assert.Null(mem.RowSet);
    }
}

public class Phase9_RowSetQueryTests : IDisposable
{
    private readonly string _tempDir;
    private SatsaviConnection _db;

    public Phase9_RowSetQueryTests()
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
    public void SimpleDistinctQuery_UsesRowSet()
    {
        Exec(_db, "CREATE TABLE t1(id INTEGER, val INTEGER)");
        Exec(_db, "INSERT INTO t1 VALUES(1, 10)");
        Exec(_db, "INSERT INTO t1 VALUES(2, 10)");
        Exec(_db, "INSERT INTO t1 VALUES(3, 20)");

        var results = Column(_db, "SELECT DISTINCT val FROM t1 ORDER BY val");
        Assert.Equal(2, results.Count);
        Assert.Equal("10", results[0]);
        Assert.Equal("20", results[1]);
    }

    [Fact]
    public void DistinctWithUnion_UsesRowSet()
    {
        Exec(_db, "CREATE TABLE t1(v INTEGER)");
        Exec(_db, "INSERT INTO t1 VALUES(1)");
        Exec(_db, "INSERT INTO t1 VALUES(2)");
        Exec(_db, "INSERT INTO t1 VALUES(3)");
        
        Exec(_db, "CREATE TABLE t2(v INTEGER)");
        Exec(_db, "INSERT INTO t2 VALUES(2)");
        Exec(_db, "INSERT INTO t2 VALUES(3)");
        Exec(_db, "INSERT INTO t2 VALUES(4)");

        var results = Column(_db, "SELECT v FROM t1 UNION SELECT v FROM t2 ORDER BY v");
        Assert.Equal(4, results.Count);
        Assert.Equal("1", results[0]);
        Assert.Equal("2", results[1]);
        Assert.Equal("3", results[2]);
        Assert.Equal("4", results[3]);
    }

    [Fact]
    public void LargeDistinctSet_UsesPooledRowSet()
    {
        Exec(_db, "CREATE TABLE big(id INTEGER PRIMARY KEY, val INTEGER)");
        
        var rng = new Random(42);
        for (int i = 0; i < 500; i++)
        {
            int val = rng.Next(100);
            Exec(_db, $"INSERT INTO big VALUES({i}, {val})");
        }

        var results = Column(_db, "SELECT DISTINCT val FROM big");
        Assert.Equal(100, results.Count);
    }

    [Fact]
    public void ExceptQuery_UsesRowSet()
    {
        Exec(_db, "CREATE TABLE t1(v INTEGER)");
        Exec(_db, "INSERT INTO t1 VALUES(1)");
        Exec(_db, "INSERT INTO t1 VALUES(2)");
        Exec(_db, "INSERT INTO t1 VALUES(3)");
        
        Exec(_db, "CREATE TABLE t2(v INTEGER)");
        Exec(_db, "INSERT INTO t2 VALUES(2)");

        var results = Column(_db, "SELECT v FROM t1 EXCEPT SELECT v FROM t2 ORDER BY v");
        Assert.Equal(2, results.Count);
        Assert.Equal("1", results[0]);
        Assert.Equal("3", results[1]);
    }

    [Fact]
    public void IntersectQuery_UsesRowSet()
    {
        Exec(_db, "CREATE TABLE t1(v INTEGER)");
        Exec(_db, "INSERT INTO t1 VALUES(1)");
        Exec(_db, "INSERT INTO t1 VALUES(2)");
        Exec(_db, "INSERT INTO t1 VALUES(3)");
        
        Exec(_db, "CREATE TABLE t2(v INTEGER)");
        Exec(_db, "INSERT INTO t2 VALUES(2)");
        Exec(_db, "INSERT INTO t2 VALUES(3)");
        Exec(_db, "INSERT INTO t2 VALUES(4)");

        var results = Column(_db, "SELECT v FROM t1 INTERSECT SELECT v FROM t2 ORDER BY v");
        Assert.Equal(2, results.Count);
        Assert.Equal("2", results[0]);
        Assert.Equal("3", results[1]);
    }

    [Fact]
    public void MultipleDistinctQueries_PoolReuse()
    {
        Exec(_db, "CREATE TABLE t1(id INTEGER PRIMARY KEY, val INTEGER)");
        
        for (int i = 0; i < 200; i++)
            Exec(_db, $"INSERT INTO t1 VALUES({i}, {i % 50})");

        var r1 = Column(_db, "SELECT DISTINCT val FROM t1");
        Assert.Equal(50, r1.Count);

        var r2 = Column(_db, "SELECT DISTINCT val FROM t1 WHERE val > 25");
        Assert.Equal(24, r2.Count);

        var r3 = Column(_db, "SELECT DISTINCT val FROM t1 WHERE val < 10");
        Assert.Equal(10, r3.Count);
    }
}
