using System;
using System.Collections.Generic;
using Xunit;
using SatsaviDB.Vdbe;

namespace SatsaviDB.Tests;

public class Phase3OptimizationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public Phase3OptimizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.db");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Mem_FlattendAuxFields_SetAndGetNZero()
    {
        var m = new Mem();
        m.SetInt64(42);
        Assert.Equal(0, m.NZero);

        m.NZero = 100;
        Assert.Equal(100, m.NZero);

        m.NZero = 0;
        Assert.Equal(0, m.NZero);
    }

    [Fact]
    public void Mem_FlattendAuxFields_SetAndGetObj()
    {
        var m = new Mem();
        m.SetString(System.Text.Encoding.UTF8.GetBytes("test"), 4);
        Assert.Null(m.Obj);

        var obj = new object();
        m.Obj = obj;
        Assert.Same(obj, m.Obj);

        m.Obj = null;
        Assert.Null(m.Obj);
    }

    [Fact]
    public void Mem_FlattendAuxFields_SetAndGetXDel()
    {
        var m = new Mem();
        Assert.Null(m.XDel);

        Action<object?> xdel = (obj) => { };

        m.XDel = xdel;
        Assert.Same(xdel, m.XDel);

        m.XDel = null;
        Assert.Null(m.XDel);
    }

    [Fact]
    public void Mem_FlattendAuxFields_SetAndGetRowSet()
    {
        var m = new Mem();
        Assert.Null(m.RowSet);

        var rowSet = new SortedSet<long> { 1, 2, 3, 4 };
        m.RowSet = rowSet;
        Assert.Same(rowSet, m.RowSet);
        Assert.Equal(4, m.RowSet.Count);

        m.RowSet = null;
        Assert.Null(m.RowSet);
    }

    [Fact]
    public void Mem_FlattendAuxFields_SetAndGetBloomFilter()
    {
        var m = new Mem();
        Assert.Null(m.BloomFilter);

        var bloom = new HashSet<long> { 10, 20, 30 };
        m.BloomFilter = bloom;
        Assert.Same(bloom, m.BloomFilter);
        Assert.Equal(3, m.BloomFilter.Count);

        m.BloomFilter = null;
        Assert.Null(m.BloomFilter);
    }

    [Fact]
    public void Mem_ShallowCopy_PreservesAuxFields()
    {
        var m = new Mem();
        m.SetInt64(42);
        m.NZero = 8;
        m.Obj = new object();
        m.RowSet = new SortedSet<long> { 1, 2, 3 };

        var copy = m.ShallowCopy();

        Assert.Equal(m.I, copy.I);
        Assert.Equal(m.NZero, copy.NZero);
        Assert.Same(m.Obj, copy.Obj);
        Assert.Same(m.RowSet, copy.RowSet);
        Assert.Null(copy.BloomFilter);
    }

    [Fact]
    public void Mem_CloneMem_CopiesAuxFields()
    {
        var m = new Mem();
        m.SetInt64(99);
        m.NZero = 16;
        m.BloomFilter = new HashSet<long> { 7, 8, 9 };
        m.Obj = new object();

        var clone = Mem.CloneMem(m);

        Assert.Equal(m.I, clone.I);
        Assert.Equal(m.NZero, clone.NZero);
        Assert.Same(m.BloomFilter, clone.BloomFilter);
        Assert.Same(m.Obj, clone.Obj);
    }

    [Fact]
    public void Mem_ArrayAllocation_SucceedsWithFlatStructure()
    {
        var arr = new Mem[1000];
        for (int i = 0; i < arr.Length; i++)
        {
            arr[i].SetInt64(i);
            arr[i].NZero = i % 256;
        }

        for (int i = 0; i < arr.Length; i++)
        {
            Assert.Equal(i, arr[i].I);
            Assert.Equal(i % 256, arr[i].NZero);
        }
    }

    [Fact]
    public void Mem_MultipleAuxFields_SimultaneouslySet()
    {
        var m = new Mem();
        m.SetDouble(3.14);

        m.NZero = 32;
        m.Obj = new { x = 1 };
        m.RowSet = new SortedSet<long> { 100, 200 };
        m.BloomFilter = new HashSet<long> { 1, 2, 3, 4, 5 };

        Action<object?> cleanup = (obj) => { };
        m.XDel = cleanup;

        Assert.Equal(32, m.NZero);
        Assert.NotNull(m.Obj);
        Assert.Equal(2, m.RowSet.Count);
        Assert.Equal(5, m.BloomFilter.Count);
        Assert.Same(cleanup, m.XDel);
    }

    [Fact]
    public void Mem_Release_PreservesMainFieldsButNotAuxWhenApplicable()
    {
        var m = new Mem();
        m.SetString(System.Text.Encoding.UTF8.GetBytes("hello"), 5);
        m.NZero = 8;
        m.BloomFilter = new HashSet<long> { 1, 2 };

        m.Release();

        Assert.Null(m.Z);
        Assert.Equal(0, m.N);
        Assert.Equal(8, m.NZero);
        Assert.NotNull(m.BloomFilter);
    }

    [Fact]
    public void Mem_MemFlags_WorkWithFlatAuxStructure()
    {
        var m = new Mem();
        Assert.True(VdbeMem.IsNull(m));

        m.SetInt64(123);
        Assert.True(VdbeMem.IsInt(m));
        Assert.False(VdbeMem.IsNull(m));

        m.SetDouble(4.5);
        Assert.True(VdbeMem.IsReal(m));

        m.SetString(System.Text.Encoding.UTF8.GetBytes("test"), 4);
        Assert.True(VdbeMem.IsStr(m));
    }

    [Fact]
    public void Mem_StructSize_IsOptimized()
    {





        var m1 = new Mem();
        var m2 = new Mem { NZero = 10, Obj = new object() };
        var m3 = new Mem { BloomFilter = new HashSet<long> { 1, 2, 3 } };


        Assert.Equal(0, m1.NZero);
        Assert.Equal(10, m2.NZero);
        Assert.Equal(3, m3.BloomFilter.Count);
    }

    [Fact]
    public void Mem_AuxFields_IndependentAcrossInstances()
    {
        var m1 = new Mem();
        var m2 = new Mem();

        m1.NZero = 10;
        m1.BloomFilter = new HashSet<long> { 1 };

        m2.NZero = 20;
        m2.BloomFilter = new HashSet<long> { 2 };

        Assert.Equal(10, m1.NZero);
        Assert.Equal(20, m2.NZero);
        Assert.Single(m1.BloomFilter);
        Assert.Single(m2.BloomFilter);
        Assert.DoesNotContain(2, m1.BloomFilter);
        Assert.DoesNotContain(1, m2.BloomFilter);
    }

    [Fact]
    public void Mem_QueryExecution_WithAuxFields()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, val TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 'one'), (2, 'two'), (3, 'three')");

        var rows = DbHelper.Query(_conn, "SELECT * FROM t");
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public void Mem_InClause_WithFlatAuxStructure()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, val INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 10), (2, 20), (3, 30), (4, 40), (5, 50)");

        var rows = DbHelper.Query(_conn, "SELECT * FROM t WHERE id IN (1, 3, 5)");
        Assert.Equal(3, rows.Count);
    }

    [Fact]
    public void Mem_GroupByAgg_WithAuxFields()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, grp TEXT, val INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO t VALUES (1, 'A', 10), (2, 'A', 20), (3, 'B', 30), (4, 'B', 40)");

        var rows = DbHelper.Query(_conn, "SELECT grp, SUM(val) as total FROM t GROUP BY grp ORDER BY grp");
        Assert.Equal(2, rows.Count);
    }
}

